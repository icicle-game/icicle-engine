using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Pools;

/// <summary>One renderable instance record (128 B = 32 u32 words) in <see cref="InstancePool"/>.</summary>
public readonly record struct InstanceRecord
{
    /// <summary>Row-major 3x4 world matrix (12 floats).</summary>
    public required float[] World { get; init; }
    /// <summary>Local bounding sphere: center xyz, radius (4 floats).</summary>
    public required float[] Bounds { get; init; }
    public required uint FirstCluster { get; init; }
    public required uint ClusterCount { get; init; }
    public required uint Material { get; init; }
    public uint Flags { get; init; }
    public uint DeformVertexBase { get; init; }
    public uint StaticVertexBase { get; init; }
    public uint InstanceData { get; init; }
    public uint? LeafClusterCount { get; init; }
    public uint SdfId { get; init; }
    public uint PageBase { get; init; }
    public uint LightmapTexture { get; init; }
    public uint LightmapParams { get; init; }
    public float[]? LightmapSt { get; init; }

    public InstanceRecord()
    {
        PageBase = GeometryPool.NoStreamingPageBase;
    }
}

/// <summary>Contiguous slot span owned by one entity in <see cref="InstancePool"/>.</summary>
public readonly record struct InstanceSlots(int First, int Count);

/// <summary>
/// GPU storage buffer of every renderable mesh section instance (128 B = 32 words per slot),
/// paired with a 1:1 <c>prevWorlds</c> buffer (48 B = 12 floats per slot) and incremental dirty uploads.
/// </summary>
public sealed class InstancePool : IDisposable
{
    /// <summary>Instance flag bit 0: vertex streams rewritten by a deformer.</summary>
    public const uint FlagDeformed = 1u;
    public const int RecordWords = 32;
    public const int RecordBytes = RecordWords * 4;
    public const int PrevWorldWords = 12;
    public const int PrevWorldBytes = PrevWorldWords * 4;

    /// <summary>WESL library <c>icicle_instance_pool</c> declaring the 128-byte <c>Instance</c> struct.</summary>
    public static readonly ShaderLibrary Library = new(
        "icicle_instance_pool",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
const instance_deformed = 1u;

struct Instance {
  world: mat3x4f,
  bounds: vec4f,
  first_cluster: u32,
  cluster_count: u32,
  material: u32,
  flags: u32,
  deform_vertex_base: u32,
  static_vertex_base: u32,
  instance_data: u32,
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
    private const ulong TemporaryEntityBit = 1UL << 63;

    private readonly List<ulong?> _entities = [];
    private InstanceSlots[] _denseSlots = [];
    private ulong[] _denseEntities = [];
    private readonly Dictionary<ulong, InstanceSlots> _slots = [];
    private int _entityCount;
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
    private int _clustersVersion;
    private GrowableBuffer? _records;
    private GrowableBuffer? _prevRecords;

    /// <summary>Whether a material slot draws in the transparent pass; set by the OpaqueGeometry drawing this pool so the Deformer skips such draws.</summary>
    internal Func<int, bool>? IsTransparentMaterial { get; set; }

    public InstancePool(GpuSession? session = null)
    {
        _session = session;
    }

    /// <summary>High-water slot count handed out so far (including freed slots).</summary>
    public int Length => _space.End;

    /// <summary>Number of live entities currently owning slots.</summary>
    public int Entities => _entityCount;

    /// <summary>Monotonic counter incremented whenever the uploaded instance records may have changed.</summary>
    public int Revision { get; private set; }

    /// <summary>Records that a GPU pass rewrote part of the uploaded instance records this frame.</summary>
    public void MarkGpuWrite() => Revision++;

    /// <summary>Monotonic counter incremented whenever any material's total cluster count changes.</summary>
    public int ClustersVersion => _clustersVersion;

    /// <summary>Raw CPU backing words (32 u32 words per slot) for inspection/tests.</summary>
    public ReadOnlySpan<uint> Words => _words.AsSpan(0, Length * RecordWords);

    /// <summary>Raw CPU backing previous-frame world matrices (12 f32 per slot).</summary>
    public ReadOnlySpan<float> PrevWorlds => _prevWorlds.AsSpan(0, Length * PrevWorldWords);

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

    /// <summary>Returns material slots from <paramref name="materials"/> whose world bounding spheres are not outside <paramref name="planes"/>.</summary>
    public HashSet<int> MaterialsInside(ReadOnlySpan<float> planes, IReadOnlySet<int> materials)
    {
        var found = new HashSet<int>();
        var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan());
        for (var s = 0; s < Length; s++)
        {
            var at = s * RecordWords;
            var material = (int)_words[at + 18];
            if (_words[at + 17] == 0 || found.Contains(material) || !materials.Contains(material)) continue;

            var sx2 = f32[at] * f32[at] + f32[at + 4] * f32[at + 4] + f32[at + 8] * f32[at + 8];
            var sy2 = f32[at + 1] * f32[at + 1] + f32[at + 5] * f32[at + 5] + f32[at + 9] * f32[at + 9];
            var sz2 = f32[at + 2] * f32[at + 2] + f32[at + 6] * f32[at + 6] + f32[at + 10] * f32[at + 10];
            var scale = MathF.Sqrt(MathF.Max(sx2, MathF.Max(sy2, sz2)));

            var bx = f32[at + 12];
            var by = f32[at + 13];
            var bz = f32[at + 14];
            var x = f32[at] * bx + f32[at + 1] * by + f32[at + 2] * bz + f32[at + 3];
            var y = f32[at + 4] * bx + f32[at + 5] * by + f32[at + 6] * bz + f32[at + 7];
            var z = f32[at + 8] * bx + f32[at + 9] * by + f32[at + 10] * bz + f32[at + 11];
            var radius = f32[at + 15] * scale;

            var inside = true;
            for (var k = 0; k < 6; k++)
            {
                var p = 4 * k;
                if (planes[p] * x + planes[p + 1] * y + planes[p + 2] * z + planes[p + 3] < -radius)
                {
                    inside = false;
                    break;
                }
            }
            if (inside) found.Add(material);
        }
        return found;
    }

    private bool TryGetSlots(ulong entity, out InstanceSlots slots)
    {
        var idx = (uint)entity;
        if ((entity & TemporaryEntityBit) == 0UL && idx < (uint)_denseSlots.Length)
        {
            var stored = _denseSlots[idx];
            if (stored.First != 0 && _denseEntities[idx] == entity)
            {
                slots = new InstanceSlots(stored.First - 1, stored.Count);
                return true;
            }
            if (_slots.Count == 0)
            {
                slots = default;
                return false;
            }
        }
        else if ((entity & TemporaryEntityBit) == 0UL && idx < DenseEntityCap)
        {
            slots = default;
            return false;
        }
        return _slots.TryGetValue(entity, out slots);
    }

    private void SetSlots(ulong entity, InstanceSlots value)
    {
        var idx = (uint)entity;
        if ((entity & TemporaryEntityBit) == 0UL && idx < DenseEntityCap)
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
                if (_slots.Count > 0 && _slots.Remove(entity))
                    _entityCount--;
                _denseSlots[idx] = new InstanceSlots(value.First + 1, value.Count);
                _denseEntities[idx] = entity;
                _entityCount++;
                return;
            }
            if (_denseEntities[idx] == entity)
            {
                _denseSlots[idx] = new InstanceSlots(value.First + 1, value.Count);
                return;
            }
        }
        if (!_slots.ContainsKey(entity)) _entityCount++;
        _slots[entity] = value;
    }

    private bool RemoveSlots(ulong entity, out InstanceSlots slots)
    {
        var idx = (uint)entity;
        if ((entity & TemporaryEntityBit) == 0UL && idx < (uint)_denseSlots.Length)
        {
            var existing = _denseSlots[idx];
            if (existing.First != 0 && _denseEntities[idx] == entity)
            {
                slots = new InstanceSlots(existing.First - 1, existing.Count);
                _denseSlots[idx] = default;
                _denseEntities[idx] = 0UL;
                _entityCount--;
                return true;
            }
        }
        if (_slots.Count > 0 && _slots.Remove(entity, out slots))
        {
            _entityCount--;
            return true;
        }
        slots = default;
        return false;
    }

    public int Allocate(ulong entity, int count)
    {
        if (_space.Fit(count) is null) EnsureCapacity(_space.End + count);
        var first = _space.Allocate(count);
        while (_entities.Count < first + count) _entities.Add(null);
        for (var s = first; s < first + count; s++)
        {
            _entities[s] = entity;
            _freshSlots.Add(s);
        }
        SetSlots(entity, new InstanceSlots(first, count));
        return first;
    }

    public void Free(ulong entity)
    {
        if (!RemoveSlots(entity, out var slots)) return;
        for (var s = slots.First; s < slots.First + slots.Count; s++)
            _entities[s] = null;
        _space.Free(slots.First, slots.Count);
        var trackFreed = _writtenSlots.HasDirty || _drawnSlots.HasDirty;
        for (var s = slots.First; s < slots.First + slots.Count; s++)
        {
            var at = s * RecordWords;
            var oldClusters = (int)_words[at + 17];
            if (oldClusters > 0) AdjustClusters((int)_words[at + 18], -oldClusters);
            Array.Clear(_words, at, RecordWords);
            Array.Clear(_prevWorlds, s * PrevWorldWords, PrevWorldWords);
            if (_freshSlots.Count > 0) _freshSlots.Remove(s);
            if (trackFreed) _freedSlots.Add(s);
            _dirty.MarkDirty(s);
            _prevDirty.MarkDirty(s);
        }
    }

    public InstanceSlots? SlotsOf(ulong entity) =>
        TryGetSlots(entity, out var s) ? s : null;

    public ulong? EntityOf(int slot) =>
        (uint)slot < (uint)_entities.Count ? _entities[slot] : null;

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
                    if (_entities[slot] is null ||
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
                    if (_entities[slot] is null || (hasFreed && _freedSlots.Contains(slot)))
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

    public void Write(int slot, in InstanceRecord record)
    {
        var at = slot * RecordWords;
        var f32 = MemoryMarshal.Cast<uint, float>(_words.AsSpan());
        var oldClusters = (int)_words[at + 17];
        var oldMaterial = (int)_words[at + 18];
        var newClusters = (int)record.ClusterCount;
        var newMaterial = (int)record.Material;
        if (oldClusters != newClusters || oldMaterial != newMaterial)
        {
            if (oldClusters > 0) AdjustClusters(oldMaterial, -oldClusters);
            if (newClusters > 0) AdjustClusters(newMaterial, newClusters);
        }

        record.World.AsSpan(0, 12).CopyTo(f32.Slice(at, 12));
        record.Bounds.AsSpan(0, 4).CopyTo(f32.Slice(at + 12, 4));
        _words[at + 16] = record.FirstCluster;
        _words[at + 17] = record.ClusterCount;
        _words[at + 18] = record.Material;
        _words[at + 19] = record.Flags;
        _words[at + 20] = record.DeformVertexBase;
        _words[at + 21] = record.StaticVertexBase;
        _words[at + 22] = record.InstanceData;
        _words[at + 23] = record.LeafClusterCount ?? record.ClusterCount;
        _words[at + 24] = record.SdfId;
        _words[at + 25] = record.PageBase;
        _words[at + 26] = record.LightmapTexture;
        _words[at + 27] = record.LightmapParams;
        if (record.LightmapSt is float[] st)
        {
            f32[at + 28] = st.Length > 0 ? st[0] : 0f;
            f32[at + 29] = st.Length > 1 ? st[1] : 0f;
            f32[at + 30] = st.Length > 2 ? st[2] : 0f;
            f32[at + 31] = st.Length > 3 ? st[3] : 0f;
        }
        else
        {
            f32[at + 28] = 0f;
            f32[at + 29] = 0f;
            f32[at + 30] = 0f;
            f32[at + 31] = 0f;
        }

        if (_freshSlots.Count > 0 && _freshSlots.Contains(slot))
        {
            record.World.AsSpan(0, 12).CopyTo(_prevWorlds.AsSpan(slot * PrevWorldWords, 12));
            _prevDirty.MarkDirty(slot);
        }
        if (_freedSlots.Count > 0) _freedSlots.Remove(slot);
        _writtenSlots.MarkDirty(slot);
        _dirty.MarkDirty(slot);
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
            src.CopyTo(f32.Slice(at, PrevWorldWords));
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

    /// <summary>Drains dirty slot runs without touching a GPU buffer (for unit testing).</summary>
    internal List<(int Start, int End)> DrainDirtyRunsForTest()
    {
        var runs = new List<(int, int)>();
        _dirty.DrainRuns(_capacity, (s, e) => runs.Add((s, e)));
        return runs;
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
