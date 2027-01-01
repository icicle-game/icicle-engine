using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Shaders;

namespace Icicle.Render.Pools;

/// <summary>
/// Whom an Instance belongs to: the Entity whose mesh it is, or an Entity that has it beside its mesh, such as a ground its grass.
/// What is no mesh of an Entity of its own gets its owner from <see cref="InstancePool.NewPartOf"/>.
/// </summary>
public readonly record struct InstanceOwner
{
    internal InstanceOwner(Entity entity, uint part) => (Entity, Part) = (entity, part);

    /// <summary>The Entity, which is what a pixel of the Instance answers with.</summary>
    public Entity Entity { get; }

    internal uint Part { get; }

    /// <summary>Whether it is something that the Entity has beside its own mesh.</summary>
    public bool IsPart => Part != 0u;

    public static implicit operator InstanceOwner(Entity entity) => new(entity, 0u);
}

/// <summary>How one Instance is drawn, apart from its mesh.</summary>
public readonly record struct InstanceLook
{
    /// <summary>The flags of <see cref="InstancePool"/>.</summary>
    public uint Flags { get; init; }
    /// <summary>What <see cref="MeshRenderer.Number"/> says; only its lower 16 bits are kept.</summary>
    public uint Number { get; init; }
    /// <summary>How many meters from the camera it is drawn no more; 0 is never. Its shadow stays.</summary>
    public float Vanish { get; init; }
    /// <summary>Whether it is left out of the distance field of the Scene, in which indirect light meets what is there.</summary>
    public bool WithoutSdf { get; init; }
    /// <summary>Where the vertices begin that a deformer writes for this Instance alone; null draws those of the mesh.</summary>
    public uint? DeformedVertices { get; init; }
}

/// <summary>
/// The lists of visible clusters in which one Render Path draws the Instances of a pool. They lie in one buffer, in which every list has room
/// for all clusters that may be in it.
/// </summary>
/// <param name="most">The most that <paramref name="of"/> answers.</param>
/// <param name="of">In how many lists the clusters of a Material are; 0 when the path does not draw it from them.</param>
internal sealed class ClusterLists(int most, Func<int, int> of)
{
    public int Most => most;
    public int Of(int material) => of(material);
    /// <summary>The picture, by the count of <see cref="InstancePool.BeginPicture"/>, in which the path last drew.</summary>
    public int DrawnIn { get; set; }

    /// <summary>How many entries a device lets the buffer have.</summary>
    public static long MostEntries(GpuSession session) =>
        (long)(Math.Min(session.Device.Limits.MaxStorageBufferBindingSize, session.Device.Limits.MaxBufferSize) / ClusterCuller.VisibleClusterBytes);

    public static string? Refusal(GpuSession session, long entries) =>
        GrowableBuffer.StorageRefusal(session, "The Visible Clusters buffer", [(ulong)entries * ClusterCuller.VisibleClusterBytes]);
}

/// <summary>The slots of one <see cref="InstanceOwner"/> in <see cref="InstancePool"/>, which are next to each other.</summary>
public readonly record struct InstanceSlots(int First, int Count);

/// <summary>
/// One Instance as a pass that picks on the CPU sees it: the clusters that draw it once (a streamed mesh all of them,
/// the vertex shader keeps the finest loaded ones; any other mesh its leaves), its Material, and where it may be.
/// </summary>
public readonly record struct InstancePick
{
    public int Slot { get; init; }
    public int Material { get; init; }
    public uint FirstCluster { get; init; }
    public uint ClusterCount { get; init; }
    /// <summary>World center of the bounding sphere; of the bind pose for a deformed Instance.</summary>
    public Vector3 Center { get; init; }
    internal float Radius { get; init; }
    internal float Scale { get; init; }
    /// <summary>How many meters the Material may move a vertex.</summary>
    internal float Reach { get; init; }
    internal bool Deformed { get; init; }
    internal bool PastFar { get; init; }
    internal Func<InstancePick, (Vector3 Center, float Radius)>? PosedSphere { get; init; }

    // Nobody knows where vertices are that no deformer posed, and a mesh without a radius says nothing about its size.
    internal (Vector3 Center, float Radius) Sphere
    {
        get
        {
            var (center, radius) = Deformed ? PosedSphere?.Invoke(this) ?? (Center, 0f) : (Center, Radius);
            return (center, radius > 0f ? radius + Reach : float.PositiveInfinity);
        }
    }

    /// <summary>Whether the Instance may have a part inside six inward planes.</summary>
    public bool MayTouch(ReadOnlySpan<float> planes)
    {
        var (center, radius) = Sphere;
        for (var p = 0; p < 24; p += 4)
        {
            if (PastFar && p == ViewMath.FarPlane) continue;
            if (planes[p] * center.X + planes[p + 1] * center.Y + planes[p + 2] * center.Z + planes[p + 3] < -radius)
                return false;
        }
        return true;
    }

    /// <summary>Whether the Instance may have a part inside a sphere.</summary>
    public bool MayTouch(Vector3 center, float radius)
    {
        var (own, ownRadius) = Sphere;
        var reach = radius + ownRadius;
        return !(Vector3.DistanceSquared(own, center) > reach * reach);
    }
}

/// <summary>
/// GPU storage buffer of every renderable mesh section instance (128 B = 32 words per slot),
/// paired with a 1:1 <c>prevWorlds</c> buffer (48 B = 12 floats per slot) and incremental dirty uploads.
/// </summary>
public sealed class InstancePool : IDisposable
{
    // Vertex streams rewritten by a deformer.
    private const uint FlagDeformed = 1u;
    /// <summary>Instance flag bit 1: Decals leave it out.</summary>
    public const uint FlagWithoutDecals = 2u;
    /// <summary>Instance flag bit 2: drawn beyond the far end of a View as well. Only a Material whose Shading Model has the function <c>through</c> can.</summary>
    public const uint FlagPastFar = 4u;
    /// <summary>Instance flag bit 3: it casts no shadow.</summary>
    public const uint FlagWithoutShadow = 8u;
    internal const int RecordWords = 32;
    internal const int RecordBytes = RecordWords * 4;
    internal const int PrevWorldWords = 12;
    internal const int PrevWorldBytes = PrevWorldWords * 4;

    /// <summary>WESL library <c>icicle_instance_pool</c> declaring the 128-byte <c>Instance</c> struct.</summary>
    public static readonly ShaderLibrary Library = new(
        "icicle_instance_pool",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
const instance_deformed = 1u;
const instance_without_decals = 2u;
const instance_past_far = 4u;
const instance_without_shadow = 8u;

// The number that the object has for its Shading Model, in the upper half of its flags.
fn number_of(flags: u32) -> u32 { return flags >> 16u; }

struct Instance {
  world: mat3x4f,
  bounds: vec4f,
  first_cluster: u32,
  cluster_count: u32,
  material: u32,
  flags: u32,
  deform_vertex_base: u32,
  static_vertex_base: u32,
  // How many meters from the camera it is drawn no more, 0 for one that always is.
  vanish: f32,
  leaf_cluster_count: u32,
  sdf_id: u32,
  page_base: u32,
  lightmap_texture: u32,
  lightmap_params: u32,
  lightmap_st: vec4f,
}
""",
        });

    private const uint DenseEntityCap = 2_097_152u;

    private readonly List<InstanceOwner?> _owners = [];
    private InstanceSlots[] _denseSlots = [];
    private ulong[] _denseEntities = [];
    private readonly Dictionary<InstanceOwner, InstanceSlots> _slots = [];
    private long _clusters;
    private readonly List<ClusterLists> _lists = [];
    private int _picture;
    private int _ownerCount;
    private uint _parts;
    private readonly Dictionary<InstanceOwner, string> _refused = [];
    private HashSet<Entity> _told = [];
    private readonly RangeAllocator _space = new();
    private readonly GpuSession? _session;
    private int _capacity;
    private uint[] _words = [];
    private float[] _prevWorlds = [];
    private float[] _drawnWorlds = [];
    private readonly DirtyBitset _dirty = new();
    private readonly DirtyBitset _prevDirty = new();
    private readonly HashSet<int> _freshSlots = [];
    private readonly DirtyBitset _writtenSlots = new();
    private readonly DirtyBitset _drawnSlots = new();
    private readonly HashSet<int> _freedSlots = [];
    private readonly Dictionary<int, int> _clustersByMaterial = [];
    private readonly HashSet<int> _deformedSlots = [];
    private readonly Dictionary<InstanceOwner, string> _onlyIn = [];
    private int _clustersVersion;
    private GrowableBuffer? _records;
    private GrowableBuffer? _prevRecords;

    /// <summary>Whether a material slot draws in the transparent pass; set by the OpaqueGeometry drawing this pool so the Deformer skips such draws.</summary>
    internal Func<int, bool>? IsTransparentMaterial { get; set; }

    /// <summary>How many meters a material may move a vertex; set by the OpaqueGeometry drawing this pool if one of its Shading Models can.</summary>
    internal Func<int, float>? DeformReachOf { get; set; }

    /// <summary>The world sphere around a deformed Instance as it is posed; set by the Deformer that poses this pool.</summary>
    internal Func<InstancePick, (Vector3 Center, float Radius)>? PosedSphere { get; set; }

    /// <summary>Those who are told where Instances change.</summary>
    internal List<ChangedPlaces> Watching { get; } = [];

    public InstancePool(GpuSession? session = null)
    {
        _session = session;
    }

    /// <summary>High-water slot count handed out so far (including freed slots).</summary>
    public int Length => _space.End;

    /// <summary>How many owners have slots.</summary>
    public int Owners => _ownerCount;

    /// <summary>Those who got no room, and why.</summary>
    public IReadOnlyDictionary<InstanceOwner, string> Refused => _refused;

    /// <summary>Monotonic counter incremented whenever the uploaded instance records may have changed.</summary>
    public int Revision { get; private set; }

    /// <summary>Records that a GPU pass rewrote part of the uploaded instance records this frame.</summary>
    public void MarkGpuWrite() => Revision++;

    /// <summary>Monotonic counter incremented whenever any material's total cluster count changes.</summary>
    public int ClustersVersion => _clustersVersion;

    /// <summary>Raw CPU backing words (32 u32 words per slot), for tests; other modules ask <see cref="TryPick"/>.</summary>
    internal ReadOnlySpan<uint> Words => _words.AsSpan(0, Length * RecordWords);

    /// <summary>Raw CPU backing previous-frame world matrices (12 f32 per slot).</summary>
    internal ReadOnlySpan<float> PrevWorlds => _prevWorlds.AsSpan(0, Length * PrevWorldWords);

    private void EnsureCapacity(int slots)
    {
        ReadOnlySpan<int> cap = [_capacity];
        ReadOnlySpan<int> need = [slots];
        var grown = GrowableBuffer.GrownCapacity(cap, need, c =>
        {
            if (_session is null) return null;
            Span<ulong> sizes = [(ulong)c[0] * RecordBytes];
            return GrowableBuffer.StorageRefusal(_session, "The Instance Pool", sizes);
        });
        if (grown is null) return;
        _capacity = grown[0];
        Array.Resize(ref _words, _capacity * RecordWords);
        Array.Resize(ref _prevWorlds, _capacity * PrevWorldWords);
        Array.Resize(ref _drawnWorlds, _capacity * PrevWorldWords);
    }

    private void AdjustClusters(int material, int delta)
    {
        if (delta == 0) return;
        _clusters += delta;
        var next = _clustersByMaterial.GetValueOrDefault(material) + delta;
        if (next > 0) _clustersByMaterial[material] = next;
        else _clustersByMaterial.Remove(material);
        _clustersVersion++;
    }

    public void ForEachMaterialClusters(Action<int, int> visit)
    {
        foreach (var (material, clusters) in _clustersByMaterial)
            visit(material, clusters);
    }

    /// <summary>What <paramref name="slot"/> draws; false when it draws nothing.</summary>
    public bool TryPick(int slot, out InstancePick pick)
    {
        var at = slot * RecordWords;
        var clusters = _words[at + 17];
        if (clusters == 0u)
        {
            pick = default;
            return false;
        }
        var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan(at, RecordWords));
        var center = new Vector3(f32[12], f32[13], f32[14]);
        var (r0, r1, r2) = (new Vector3(f32[0], f32[1], f32[2]), new Vector3(f32[4], f32[5], f32[6]), new Vector3(f32[8], f32[9], f32[10]));
        var squares = r0 * r0 + r1 * r1 + r2 * r2;
        var deformed = (_words[at + 19] & FlagDeformed) != 0u;
        var streamed = !deformed && _words[at + 25] != GeometryPool.NoStreamingPageBase;
        var leaves = _words[at + 23];
        var scale = MathF.Sqrt(MathF.Max(squares.X, MathF.Max(squares.Y, squares.Z)));
        var material = (int)_words[at + 18];
        pick = new InstancePick
        {
            Slot = slot,
            Material = material,
            FirstCluster = _words[at + 16],
            ClusterCount = streamed || leaves == 0u ? clusters : leaves,
            Center = new Vector3(Vector3.Dot(r0, center) + f32[3], Vector3.Dot(r1, center) + f32[7], Vector3.Dot(r2, center) + f32[11]),
            Radius = f32[15] * scale,
            Reach = DeformReachOf?.Invoke(material) ?? 0f,
            Scale = scale,
            Deformed = deformed,
            PastFar = (_words[at + 19] & FlagPastFar) != 0u,
            PosedSphere = PosedSphere,
        };
        return true;
    }

    /// <summary>Whether what is in the slot casts shadows, without a look at the rest of it: a meadow has many that do not.</summary>
    internal bool CastsShadow(int slot) => (_words[slot * RecordWords + 19] & FlagWithoutShadow) == 0u;

    private void NoteChange(int slot)
    {
        // Those who watch keep shadows.
        if (Watching.Count == 0 || !CastsShadow(slot) || !TryPick(slot, out var pick) || pick.Deformed || IsTransparentMaterial?.Invoke(pick.Material) == true) return;
        var (center, radius) = pick.Sphere;
        foreach (var changed in Watching) changed.Add(new(center, radius));
    }

    /// <summary>Adds the world spheres around the Instances of the sections of meshes that begin at <paramref name="clusters"/>.</summary>
    internal void AddSpheresOf(IReadOnlySet<uint> clusters, List<Vector4> into)
    {
        for (var s = 0; s < Length; s++)
        {
            if (clusters.Contains(_words[s * RecordWords + 16]) && TryPick(s, out var pick)) into.Add(new(pick.Sphere.Center, pick.Sphere.Radius));
        }
    }

    /// <summary>The world spheres around all deformed Instances as they are posed now.</summary>
    internal List<Vector4> PosedSpheres()
    {
        var all = new List<Vector4>(_deformedSlots.Count);
        foreach (var slot in _deformedSlots)
        {
            if (TryPick(slot, out var pick)) all.Add(new(pick.Sphere.Center, pick.Sphere.Radius));
        }
        return all;
    }

    /// <summary>The slots of <paramref name="materials"/> the GPU culler may draw inside <paramref name="planes"/>.</summary>
    public HashSet<int> MaterialsInside(ReadOnlySpan<float> planes, IReadOnlySet<int> materials)
    {
        var found = new HashSet<int>();
        for (var s = 0; s < Length; s++)
        {
            var material = (int)_words[s * RecordWords + 18];
            if (!materials.Contains(material) || found.Contains(material)) continue;
            if (TryPick(s, out var pick) && pick.MayTouch(planes)) found.Add(material);
        }
        return found;
    }

    private bool TryGetSlots(InstanceOwner owner, out InstanceSlots slots)
    {
        var idx = owner.Entity.Index;
        if (!owner.IsPart && idx < (uint)_denseSlots.Length)
        {
            var stored = _denseSlots[idx];
            if (stored.First != 0 && _denseEntities[idx] == owner.Entity.Raw)
            {
                slots = stored with { First = stored.First - 1 };
                return true;
            }
            if (_slots.Count == 0)
            {
                slots = default;
                return false;
            }
        }
        else if (!owner.IsPart && idx < DenseEntityCap)
        {
            slots = default;
            return false;
        }
        return _slots.TryGetValue(owner, out slots);
    }

    private void SetSlots(InstanceOwner owner, InstanceSlots value)
    {
        var idx = owner.Entity.Index;
        if (!owner.IsPart && idx < DenseEntityCap)
        {
            if (idx >= (uint)_denseSlots.Length)
            {
                var nextLen = (int)Math.Min(DenseEntityCap, Math.Max(idx + 1u, Math.Max(64u, (uint)_denseSlots.Length * 2u)));
                Array.Resize(ref _denseSlots, nextLen);
                Array.Resize(ref _denseEntities, nextLen);
            }
            var existing = _denseSlots[idx];
            if (existing.First == 0)
            {
                if (_slots.Count > 0 && _slots.Remove(owner))
                    _ownerCount--;
                _denseSlots[idx] = value with { First = value.First + 1 };
                _denseEntities[idx] = owner.Entity.Raw;
                _ownerCount++;
                return;
            }
            if (_denseEntities[idx] == owner.Entity.Raw)
            {
                _denseSlots[idx] = value with { First = value.First + 1 };
                return;
            }
        }
        if (!_slots.ContainsKey(owner)) _ownerCount++;
        _slots[owner] = value;
    }

    private bool RemoveSlots(InstanceOwner owner, out InstanceSlots slots)
    {
        var idx = owner.Entity.Index;
        if (!owner.IsPart && idx < (uint)_denseSlots.Length)
        {
            var existing = _denseSlots[idx];
            if (existing.First != 0 && _denseEntities[idx] == owner.Entity.Raw)
            {
                slots = existing with { First = existing.First - 1 };
                _denseSlots[idx] = default;
                _denseEntities[idx] = 0UL;
                _ownerCount--;
                return true;
            }
        }
        if (_slots.Count > 0 && _slots.Remove(owner, out slots))
        {
            _ownerCount--;
            return true;
        }
        slots = default;
        return false;
    }

    /// <summary>An owner for something that belongs to an Entity and is no Entity itself, such as a patch of grass or a surface of water.</summary>
    public InstanceOwner NewPartOf(Entity entity) => new(entity, ++_parts);

    /// <summary>Adds a Render Path that draws this pool. It takes room from the start, as if it had drawn.</summary>
    internal ClusterLists AddLists(int most, Func<int, int> of)
    {
        var lists = new ClusterLists(most, of) { DrawnIn = _picture };
        _lists.Add(lists);
        return lists;
    }

    /// <summary>To be called before what is in a picture is placed. A Render Path that drew nothing in the last one takes no room in this.</summary>
    internal void BeginPicture() => _picture++;

    /// <summary>To be called by a Render Path that draws.</summary>
    internal void DrawnBy(ClusterLists lists) => lists.DrawnIn = _picture;

    /// <summary>Takes out those that came last, until that many entries of the lists are free, and refuses them. False when nothing takes any.</summary>
    internal bool TakeOut(ClusterLists lists, long entries, string reason)
    {
        var any = false;
        for (var slot = Length - 1; slot >= 0 && entries > 0; slot--)
        {
            if (_owners[slot] is not { } owner || !TryGetSlots(owner, out var own)) continue;
            slot = own.First;
            var freed = EntriesOf(own, lists);
            if (freed == 0) continue;
            Free(owner);
            _refused[owner] = reason;
            entries -= freed;
            any = true;
        }
        return any;
    }

    /// <summary>What the slots take of the lists.</summary>
    private long EntriesOf(InstanceSlots slots, ClusterLists lists)
    {
        var entries = 0L;
        for (var at = slots.First * RecordWords; at < (slots.First + slots.Count) * RecordWords; at += RecordWords)
            entries += (long)_words[at + 17] * lists.Of((int)_words[at + 18]);
        return entries;
    }

    /// <summary>Why the lists of a Render Path have no room for the mesh in the place of what the owner has; null when they all have.</summary>
    private string? ListsRefusal(InstanceSlots own, ResolvedMesh mesh, int count)
    {
        if (_session is null) return null;
        var (sections, clusters) = (mesh.Mesh.Sections, _clusters);
        for (var i = 0; i < sections.Count; i++) clusters += (long)count * sections[i].ClusterCount;
        foreach (var lists in _lists)
        {
            // Nearly always there is room even if all were in every list.
            if (lists.DrawnIn < _picture - 1 || clusters * lists.Most <= ClusterLists.MostEntries(_session)) continue;
            var more = -EntriesOf(own, lists);
            for (var i = 0; i < sections.Count; i++) more += (long)count * sections[i].ClusterCount * lists.Of((int)mesh.MaterialOf(i));
            if (more <= 0) continue;
            foreach (var (material, there) in _clustersByMaterial) more += (long)there * lists.Of(material);
            if (ClusterLists.Refusal(_session, more) is { } full) return full;
        }
        return null;
    }

    /// <summary>
    /// Makes room to draw the mesh <paramref name="count"/> times, all of which are to be placed. An owner that has as much keeps its slots. False
    /// when the GPU has none: the owner then has no slots and is in <see cref="Refused"/> until it is given room or freed.
    /// </summary>
    public bool Reserve(InstanceOwner owner, ResolvedMesh mesh, int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var slots = count * mesh.Mesh.Sections.Count;
        _refused.Remove(owner);
        TryGetSlots(owner, out var own);
        if (ListsRefusal(own, mesh, count) is { } tooMany)
        {
            Free(owner);
            _refused[owner] = tooMany;
            return false;
        }
        if (own.Count == slots) return true;
        Free(owner);
        if (slots == 0) return true;
        try
        {
            if (_space.Fit(slots) is null) EnsureCapacity(_space.End + slots);
        }
        catch (ArgumentOutOfRangeException full)
        {
            _refused[owner] = full.Message;
            return false;
        }
        var first = _space.Allocate(slots);
        while (_owners.Count < first + slots) _owners.Add(null);
        for (var s = first; s < first + slots; s++)
        {
            _owners[s] = owner;
            _freshSlots.Add(s);
        }
        SetSlots(owner, new InstanceSlots(first, slots));
        return true;
    }

    /// <summary>Tells of every Entity once that something of it is not drawn, until there is room for all of it again.</summary>
    public void TellRefused(SystemLogger log)
    {
        if (_refused.Count == 0 && _told.Count == 0) return;
        var without = _refused.Keys.Select(static owner => owner.Entity).ToHashSet();
        var untold = without.Where(entity => !_told.Contains(entity)).ToArray();
        _told = without;
        if (untold.Length == 0) return;
        var reason = _refused.First(one => one.Key.Entity == untold[0]).Value;
        log.Warn($"{(untold.Length == 1 ? "1 Entity is" : $"{untold.Length} Entities are")} not drawn in full: {reason}", new JsonObject
        {
            ["entities"] = new JsonArray([.. untold.Take(16).Select(ValueCodec.EncodeEntityId)]),
            ["reason"] = reason,
        });
    }

    /// <summary>
    /// Leaves the Instances of <paramref name="owner"/>, which are of blended Materials, out of all Views but <paramref name="view"/>, until it is freed.
    /// </summary>
    public void ShowOnlyIn(InstanceOwner owner, string view) => _onlyIn[owner] = view;

    /// <summary>Whether the View draws what is in the slot, if that is blended.</summary>
    internal bool IsShownIn(int slot, string view) =>
        _onlyIn.Count == 0 || _owners[slot] is not { } owner || !_onlyIn.TryGetValue(owner, out var only) || only == view;

    public void Free(InstanceOwner owner)
    {
        _refused.Remove(owner);
        if (!RemoveSlots(owner, out var slots)) return;
        _onlyIn.Remove(owner);
        for (var s = slots.First; s < slots.First + slots.Count; s++)
            _owners[s] = null;
        _space.Free(slots.First, slots.Count);
        var trackFreed = _writtenSlots.HasDirty || _drawnSlots.HasDirty;
        for (var s = slots.First; s < slots.First + slots.Count; s++)
        {
            var at = s * RecordWords;
            var oldClusters = (int)_words[at + 17];
            if (oldClusters > 0) AdjustClusters((int)_words[at + 18], -oldClusters);
            NoteChange(s);
            _deformedSlots.Remove(s);
            Array.Clear(_words, at, RecordWords);
            Array.Clear(_prevWorlds, s * PrevWorldWords, PrevWorldWords);
            if (_freshSlots.Count > 0) _freshSlots.Remove(s);
            if (trackFreed) _freedSlots.Add(s);
            _dirty.MarkDirty(s);
            _prevDirty.MarkDirty(s);
        }
    }

    public InstanceSlots? SlotsOf(InstanceOwner owner) =>
        TryGetSlots(owner, out var s) ? s : null;

    public InstanceOwner? OwnerOf(int slot) =>
        (uint)slot < (uint)_owners.Count ? _owners[slot] : null;

    /// <summary>Where the origin of the mesh in the slot is, which for a plant is its root.</summary>
    internal Vector3 OriginOf(int slot)
    {
        var world = MemoryMarshal.Cast<uint, float>(_words.AsSpan(slot * RecordWords, PrevWorldWords));
        return new(world[3], world[7], world[11]);
    }

    public void AdvancePrevWorlds()
    {
        var hasFreed = _freedSlots.Count > 0;
        if (_drawnSlots.HasDirty)
        {
            var hasFresh = _freshSlots.Count > 0;
            foreach (var (start, end) in _drawnSlots.DrainRuns(_capacity))
            {
                for (var slot = start; slot < end; slot++)
                {
                    if (_owners[slot] is null ||
                        (hasFresh && _freshSlots.Contains(slot)) ||
                        (hasFreed && _freedSlots.Contains(slot)))
                    {
                        continue;
                    }
                    var at = slot * PrevWorldWords;
                    if (CopyWorld(_drawnWorlds, at, _prevWorlds, at))
                        _prevDirty.MarkDirty(slot);
                }
            }
        }
        if (_writtenSlots.HasDirty)
        {
            var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan());
            var hasFresh = _freshSlots.Count > 0;
            foreach (var (start, end) in _writtenSlots.DrainRuns(_capacity))
            {
                for (var slot = start; slot < end; slot++)
                {
                    if (_owners[slot] is null || (hasFreed && _freedSlots.Contains(slot)))
                        continue;
                    if (hasFresh && _freshSlots.Remove(slot))
                        hasFresh = _freshSlots.Count > 0;
                    CopyWorld(f32, slot * RecordWords, _drawnWorlds, slot * PrevWorldWords);
                    _drawnSlots.MarkDirty(slot);
                }
            }
        }
        if (hasFreed) _freedSlots.Clear();
    }

    /// <summary>Draws a mesh for an owner that has room for it.</summary>
    /// <param name="index">Which of the meshes that <see cref="Reserve"/> made room for.</param>
    /// <param name="world">Row-major 3x4 world matrix.</param>
    public void Place(InstanceOwner owner, int index, ResolvedMesh mesh, ReadOnlySpan<float> world, in InstanceLook look = default)
    {
        var (gm, sections) = (mesh.Mesh, mesh.Mesh.Sections);
        if (sections.Count == 0) return;
        var slots = SlotsOf(owner) is { } own && (uint)index < (uint)(own.Count / sections.Count) ? own : throw new InvalidOperationException($"There is no room for mesh {index} of {owner.Entity}.");
        Span<uint> words = stackalloc uint[RecordWords];
        words.Clear();
        var f32 = MemoryMarshal.Cast<uint, float>(words);
        world[..12].CopyTo(f32);
        gm.Bounds.CopyTo(f32[12..]);
        words[19] = look.Flags | look.Number << 16 | (look.DeformedVertices is null ? 0u : FlagDeformed);
        words[20] = look.DeformedVertices ?? (uint)gm.VertexBase;
        words[21] = (uint)gm.StaticVertexBase;
        f32[22] = look.Vanish;
        // A deformer writes the vertices of all pages in one go.
        words[25] = look.DeformedVertices is null && gm.PageBase is { } page ? (uint)page : GeometryPool.NoStreamingPageBase;
        for (var i = 0; i < sections.Count; i++)
        {
            words[16] = (uint)sections[i].FirstCluster;
            words[17] = (uint)sections[i].ClusterCount;
            words[18] = mesh.MaterialOf(i);
            words[23] = (uint)sections[i].LeafClusterCount;
            words[24] = !look.WithoutSdf && mesh.SdfIds is { } sdfs && i < sdfs.Length ? sdfs[i] : 0u;
            Write(slots.First + index * sections.Count + i, words);
        }
    }

    private void Write(int slot, ReadOnlySpan<uint> words)
    {
        var at = slot * RecordWords;
        var (oldClusters, oldMaterial) = ((int)_words[at + 17], (int)_words[at + 18]);
        var (newClusters, newMaterial) = ((int)words[17], (int)words[18]);
        if (oldClusters != newClusters || oldMaterial != newMaterial)
        {
            if (oldClusters > 0) AdjustClusters(oldMaterial, -oldClusters);
            if (newClusters > 0) AdjustClusters(newMaterial, newClusters);
        }

        // An Asset that changes writes all Instances again, most of them as they were; what lies past here is no part of their shape.
        var changes = !words[..26].SequenceEqual(_words.AsSpan(at, 26));
        if (changes) NoteChange(slot);
        words.CopyTo(_words.AsSpan(at));
        if (changes) NoteChange(slot);

        if (_freshSlots.Count > 0 && _freshSlots.Contains(slot))
        {
            MemoryMarshal.Cast<uint, float>(words)[..PrevWorldWords].CopyTo(_prevWorlds.AsSpan(slot * PrevWorldWords));
            _prevDirty.MarkDirty(slot);
        }
        if (_freedSlots.Count > 0) _freedSlots.Remove(slot);
        _writtenSlots.MarkDirty(slot);
        _dirty.MarkDirty(slot);
        if ((words[19] & FlagDeformed) != 0u) _deformedSlots.Add(slot);
        else _deformedSlots.Remove(slot);
    }

    public bool WriteLightmap(
        int first,
        int count,
        uint texture,
        uint @params,
        float st0,
        float st1,
        float st2,
        float st3)
    {
        var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan());
        var changed = false;
        for (var i = 0; i < count; i++)
        {
            var slot = first + i;
            var at = slot * RecordWords;
            if (_words[at + 26] == texture &&
                _words[at + 27] == @params &&
                f32[at + 28] == st0 &&
                f32[at + 29] == st1 &&
                f32[at + 30] == st2 &&
                f32[at + 31] == st3)
            {
                continue;
            }
            _words[at + 26] = texture;
            _words[at + 27] = @params;
            f32[at + 28] = st0;
            f32[at + 29] = st1;
            f32[at + 30] = st2;
            f32[at + 31] = st3;
            _dirty.MarkDirty(slot);
            changed = true;
        }
        return changed;
    }

    public void WriteWorld(int first, int count, ReadOnlySpan<float> world)
    {
        var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan());
        var src = world.Slice(0, PrevWorldWords);
        var hasFresh = _freshSlots.Count > 0;
        var hasFreed = _freedSlots.Count > 0;
        for (var i = 0; i < count; i++)
        {
            var slot = first + i;
            var at = slot * RecordWords;
            var moves = Watching.Count > 0 && !src.SequenceEqual(f32.Slice(at, PrevWorldWords));
            if (moves) NoteChange(slot);
            src.CopyTo(f32.Slice(at, PrevWorldWords));
            if (moves) NoteChange(slot);
            if (hasFresh && _freshSlots.Contains(slot))
            {
                src.CopyTo(_prevWorlds.AsSpan(slot * PrevWorldWords, PrevWorldWords));
                _prevDirty.MarkDirty(slot);
            }
            if (hasFreed && _freedSlots.Remove(slot))
                hasFreed = _freedSlots.Count > 0;
            _writtenSlots.MarkDirty(slot);
            _dirty.MarkDirty(slot);
        }
    }

    /// <summary>Uploads dirty instance runs (or the whole buffer on growth) and returns the GPU buffer.</summary>
    public IGpuBuffer Upload(GpuSession session)
    {
        _records ??= new GrowableBuffer(session, PublishedResources.InstancePool, GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc);
        if (_dirty.HasDirty) Revision++;
        return UploadRows(session, _records, MemoryMarshal.AsBytes(_words.AsSpan()), RecordBytes, _capacity, _dirty);
    }

    /// <summary>Uploads dirty previous-frame world matrices (aligned 1:1 with slots) and returns the GPU buffer.</summary>
    public IGpuBuffer UploadPrevWorlds(GpuSession session)
    {
        _prevRecords ??= new GrowableBuffer(session, PublishedResources.PrevWorlds, GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc);
        return UploadRows(session, _prevRecords, MemoryMarshal.AsBytes(_prevWorlds.AsSpan()), PrevWorldBytes, _capacity, _prevDirty);
    }

    private static IGpuBuffer UploadRows(
        GpuSession session,
        GrowableBuffer storage,
        ReadOnlySpan<byte> bytes,
        int strideBytes,
        int maxSlot,
        DirtyBitset dirty)
    {
        var required = Math.Max((ulong)strideBytes, (ulong)bytes.Length);
        if (storage.Size < required)
        {
            var buf = storage.Grow(required);
            if (bytes.Length > 0)
                session.Device.Queue.WriteBuffer(buf, 0, bytes);
            dirty.Clear();
        }
        else if (dirty.HasDirty)
        {
            var buf = storage.Buffer;
            var queue = session.Device.Queue;
            foreach (var (s, e) in dirty.DrainRuns(maxSlot))
            {
                var off = s * strideBytes;
                var len = (e - s) * strideBytes;
                queue.WriteBuffer(buf, (ulong)off, bytes.Slice(off, len));
            }
        }
        return storage.Buffer;
    }

    private static bool CopyWorld(ReadOnlySpan<float> from, int fromAt, Span<float> to, int toAt)
    {
        var changed = false;
        for (var i = 0; i < PrevWorldWords; i++)
        {
            var v = from[fromAt + i];
            if (to[toAt + i] == v) continue;
            to[toAt + i] = v;
            changed = true;
        }
        return changed;
    }

    public void Dispose()
    {
        _records?.Dispose();
        _prevRecords?.Dispose();
    }
}
