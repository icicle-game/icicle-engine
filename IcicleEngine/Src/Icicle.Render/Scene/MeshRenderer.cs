using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Render;

public readonly record struct MaterialOverridePairs(uint[] From, uint[] To)
{
    /// <summary>The Materials in the <c>from</c> or <c>to</c> value of a Material Overrides Component.</summary>
    public static uint[] Materials(object? raw)
    {
        if (raw is uint[] ua) return ua;
        if (raw is object[] oa)
        {
            var r = new uint[oa.Length];
            for (var i = 0; i < oa.Length; i++) r[i] = Convert.ToUInt32(oa[i], CultureInfo.InvariantCulture);
            return r;
        }
        return [];
    }

    /// <summary>
    /// The Material a mesh section shows: the MeshRenderer's, or else the section's own, swapped by the first pair that names it.
    /// A pair whose target <paramref name="usable"/> refuses changes nothing. 0 when the section has no Material.
    /// </summary>
    public static uint Shown(uint renderer, uint section, MaterialOverridePairs? overrides, Func<uint, bool> usable)
    {
        var shown = renderer != 0u ? renderer : section;
        if (shown == 0u || overrides is not { } pairs) return shown;
        for (var k = 0; k < Math.Min(pairs.From.Length, pairs.To.Length); k++)
        {
            var to = pairs.To[k];
            if (pairs.From[k] == shown && to != 0u && usable(to)) return to;
        }
        return shown;
    }
}

public sealed record ResolvedMesh(
    GeometryMesh Mesh,
    uint[] Materials,
    uint[]? SdfIds = null);

/// <summary>Minimal hook allowing <see cref="MeshRendererPlugin"/> to allocate/free exclusive deform vertex regions.</summary>
public interface IDeformerPlacer
{
    uint? Place(Entity entity, GeometryMesh mesh);
    void Free(Entity entity);
}

/// <summary>Target populated by <c>icicle.meshRenderer.extract</c>.</summary>
public sealed class MeshExtractTarget(
    GpuSession session,
    InstancePool instances,
    Func<uint, uint, MaterialOverridePairs?, ResolvedMesh?> resolve,
    IDeformerPlacer? deformer = null,
    Func<int, OutlineReach?>? outlineReach = null,
    Func<uint, int?>? decalMaterial = null)
{
    public GpuSession Session { get; } = session;
    public InstancePool Instances { get; } = instances;
    public IDeformerPlacer? Deformer { get; } = deformer;

    public ResolvedMesh? Resolve(uint mesh, uint material, MaterialOverridePairs? overrides = null) =>
        resolve(mesh, material, overrides);

    /// <summary>The slot of a Material that Decals can lay over surfaces; null for one that is not loaded or of another Shading Model than <c>icicle.pbr</c>.</summary>
    public uint? DecalMaterial(uint material) => (uint?)decalMaterial?.Invoke(material);

    public OutlineReach? OutlineReach(int materialSlot) =>
        outlineReach?.Invoke(materialSlot);
}

/// <summary>Draws a mesh where its Entity is.</summary>
[IcicleComponent("icicle.MeshRenderer", Icon = "mesh", IconRank = 10, Track = true, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct MeshRenderer
{
    /// <summary>The mesh to draw; empty draws nothing.</summary>
    [IcicleField(AssetKind = "icicle.mesh")]
    public AssetHandle Mesh;

    /// <summary>Material of the whole mesh; empty takes those that the sections of the mesh name. The mesh does not show while a section has none that is loaded.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle Material;

    /// <summary>Whether Decals show on the mesh.</summary>
    [IcicleField(AsNumber = true)]
    public bool ReceivesDecals = true;

    /// <summary>A number of your own, by which a Shading Model of the game tells objects with the same Material apart, such as several screens.</summary>
    [IcicleField(Min = 0, Max = ushort.MaxValue)]
    public uint Number;
}

[InlineArray(MeshRendererComponents.MaxOverrides)]
public struct MaterialOverrideSlots
{
    private AssetHandle _first;
}

/// <summary>Swaps Materials on the mesh of this Entity only, up to 8 pairs.</summary>
[IcicleComponent("icicle.MaterialOverrides", Icon = "material", Track = true)]
public partial struct MaterialOverrides
{
    /// <summary>The Materials to replace, as the mesh shows them without this Component.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public MaterialOverrideSlots From;

    /// <summary>The Material to show instead of the one at the same place in <see cref="From"/>. An empty one, or one that is not loaded, changes nothing.</summary>
    [IcicleField(AssetKind = "icicle.material")]
    public MaterialOverrideSlots To;
}

/// <summary>Gives the mesh of this Entity vertices of its own on the GPU, which are posed each frame. Skinned meshes and meshes with morph weights have them without it.</summary>
[IcicleComponent("icicle.Deformed", Icon = "mesh", Track = true)]
public partial struct Deformed;

/// <summary><c>icicle.MeshRenderer</c>, <c>icicle.MaterialOverrides</c>, <c>icicle.Deformed</c>, and <c>icicle.MeshExtract</c>.</summary>
public static class MeshRendererComponents
{
    public const int MaxOverrides = 8;

    public static ComponentDefinition<MeshRenderer> MeshRenderer => global::Icicle.Render.MeshRenderer.Definition;

    public static ComponentDefinition<MaterialOverrides> MaterialOverrides => global::Icicle.Render.MaterialOverrides.Definition;

    public static ComponentDefinition<Deformed> Deformed => global::Icicle.Render.Deformed.Definition;

    public static ResourceDefinition MeshExtract { get; } =
        ResourceDefinition.DefineObject<MeshExtractTarget>("icicle.MeshExtract", state: false);
}

public static class MeshRendererPlugin
{
    private sealed class TargetTracker
    {
        public int? LastHiddenVersion;
        public int Replacements;
        public bool Initialized;
        public readonly Dictionary<Entity, string> Refused = [];
        public readonly HashSet<Entity> PreviouslyWarned = [];
        public readonly HashSet<Chunk> Done = new(ReferenceEqualityComparer.Instance);
        public readonly float[] MatScratch = new float[12];
        public readonly uint[] OvFromScratch = new uint[MeshRendererComponents.MaxOverrides];
        public readonly uint[] OvToScratch = new uint[MeshRendererComponents.MaxOverrides];
    }

    private static readonly ConditionalWeakTable<MeshExtractTarget, TargetTracker> Trackers = new();
    private static readonly string[] LifecycleChannels = ["added", "tagged", "untagged", "overridden", "restored"];
    private static readonly int GlobalMatrixAt = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");
    private static readonly ColumnField<uint> MeshField = MeshRendererComponents.MeshRenderer.Schema.Column<uint>("mesh");
    private static readonly ColumnField<uint> MaterialField = MeshRendererComponents.MeshRenderer.Schema.Column<uint>("material");
    private static readonly ColumnField<uint> ReceivesDecalsField = MeshRendererComponents.MeshRenderer.Schema.Column<uint>("receivesDecals");
    private static readonly ColumnField<uint> NumberField = MeshRendererComponents.MeshRenderer.Schema.Column<uint>("number");
    private static readonly int OverrideFromAt = MeshRendererComponents.MaterialOverrides.Schema.UnmaskedOffset("from");
    private static readonly int OverrideToAt = MeshRendererComponents.MaterialOverrides.Schema.UnmaskedOffset("to");

    private static readonly QueryTerm[] BaseTerms =
    [
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(MeshRendererComponents.MeshRenderer),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ];

    private static bool IsDeformingArchetype(Archetype arch) =>
        arch.Has(MeshRendererComponents.Deformed) ||
        arch.Has(RigComponents.SkinnedMesh) ||
        arch.Has(RigComponents.MorphWeights);

    private static MaterialOverridePairs? ReadOverrides(Chunk chunk, int row, TargetTracker tracker)
    {
        if (!chunk.TryGetColumn(MeshRendererComponents.MaterialOverrides, out var ovCol))
            return null;
        var w = ovCol.Words;
        var baseAt = row * ovCol.StrideWords;
        w.Slice(baseAt + OverrideFromAt, MeshRendererComponents.MaxOverrides).CopyTo(tracker.OvFromScratch);
        w.Slice(baseAt + OverrideToAt, MeshRendererComponents.MaxOverrides).CopyTo(tracker.OvToScratch);
        return new MaterialOverridePairs(tracker.OvFromScratch, tracker.OvToScratch);
    }

    private static void PlaceEntity(
        MeshExtractTarget target,
        World world,
        Entity entity,
        float[] worldMatrix,
        uint mesh,
        uint material,
        bool receivesDecals,
        uint number,
        bool shown,
        bool isDeforming,
        MaterialOverridePairs? overrides,
        Dictionary<Entity, string> full)
    {
        var instances = target.Instances;
        var deformer = target.Deformer;

        var resolved = shown ? target.Resolve(mesh, material, overrides) : null;
        var count = resolved?.Mesh.Sections.Count ?? 0;
        full.Remove(entity);

        if (instances.SlotsOf(entity.Raw)?.Count != count)
        {
            instances.Free(entity.Raw);
            try
            {
                if (count > 0) instances.Allocate(entity.Raw, count);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                full[entity] = ex.Message;
            }
        }

        var slots = instances.SlotsOf(entity.Raw);
        var deformed = resolved is not null && slots is not null && isDeforming;
        uint? region = deformed ? deformer?.Place(entity, resolved!.Mesh) : null;
        if (region is null) deformer?.Free(entity);
        if (resolved is null || slots is null) return;

        var gm = resolved.Mesh;
        for (var i = 0; i < gm.Sections.Count; i++)
        {
            var s = gm.Sections[i];
            instances.Write(slots.Value.First + i, new InstanceRecord
            {
                World = worldMatrix,
                Bounds = gm.Bounds,
                FirstCluster = (uint)s.FirstCluster,
                ClusterCount = (uint)s.ClusterCount,
                LeafClusterCount = (uint)s.LeafClusterCount,
                Material = i < resolved.Materials.Length ? resolved.Materials[i] : 0u,
                Flags = (region is null ? 0u : InstancePool.FlagDeformed) | (receivesDecals ? 0u : InstancePool.FlagWithoutDecals),
                Number = number,
                DeformVertexBase = region ?? (uint)gm.VertexBase,
                StaticVertexBase = (uint)gm.StaticVertexBase,
                SdfId = resolved.SdfIds is not null && i < resolved.SdfIds.Length ? resolved.SdfIds[i] : 0u,
                PageBase = region is null && gm.PageBase is int pb ? (uint)pb : GeometryPool.NoStreamingPageBase,
            });
        }
    }

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.meshRenderer.extract",
        on: CoreSchedules.Extract,
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["log"] = SystemParam.Log(),
            ["loaded"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
            ["added"] = SystemParam.ReadMessages(LifecycleMessage.Added(MeshRendererComponents.MeshRenderer)),
            ["removed"] = SystemParam.ReadMessages(LifecycleMessage.Removed(MeshRendererComponents.MeshRenderer)),
            ["tagged"] = SystemParam.ReadMessages(LifecycleMessage.Added(MeshRendererComponents.Deformed)),
            ["untagged"] = SystemParam.ReadMessages(LifecycleMessage.Removed(MeshRendererComponents.Deformed)),
            ["overridden"] = SystemParam.ReadMessages(LifecycleMessage.Added(MeshRendererComponents.MaterialOverrides)),
            ["restored"] = SystemParam.ReadMessages(LifecycleMessage.Removed(MeshRendererComponents.MaterialOverrides)),
            ["all"] = SystemParam.Query(BaseTerms),
            ["moved"] = SystemParam.Query(BaseTerms, new QueryFilter(Changed: [CoreComponents.GlobalTransform])),
            ["edited"] = SystemParam.Query(BaseTerms, new QueryFilter(Changed: [MeshRendererComponents.MeshRenderer])),
            ["swapped"] = SystemParam.Query(BaseTerms, new QueryFilter(Changed: [MeshRendererComponents.MaterialOverrides])),
            ["toggled"] = SystemParam.Query(BaseTerms, new QueryFilter(Changed: [VisibilityComponents.InheritedVisibility])),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            var target = world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);
            if (target is null) return;

            var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
            var tracker = Trackers.GetOrCreateValue(target);
            var loadedAny = ctx.MessagesReader("loaded").DrainCount() > 0;
            var replaced = tracker.Replacements != world.Replacements;
            var reload = loadedAny || !tracker.Initialized || tracker.LastHiddenVersion != hidden?.Version || replaced;
            tracker.Initialized = true;
            tracker.LastHiddenVersion = hidden?.Version;
            tracker.Replacements = world.Replacements;

            var full = tracker.Refused;
            var previouslyWarned = tracker.PreviouslyWarned;
            previouslyWarned.Clear();
            foreach (var k in full.Keys) previouslyWarned.Add(k);
            if (replaced)
            {
                // Slots of their own again, so nothing seems to have moved here from where it was in the other content.
                for (var s = 0; s < target.Instances.Length; s++)
                {
                    // Not what is no Entity of the World, such as grass: who drew it keeps it.
                    if (target.Instances.EntityOf(s) is not { } owner || owner >> 63 != 0) continue;
                    target.Instances.Free(owner);
                    target.Deformer?.Free(new Entity(owner));
                }
                full.Clear();
            }

            foreach (var e in ctx.MessagesReader("removed").ReadEntities())
            {
                target.Instances.Free(e.Raw);
                target.Deformer?.Free(e);
                full.Remove(e);
            }

            var all = ctx.Query("all");
            var loc = default(RowLocation);
            void PlaceOne(Entity e)
            {
                if (!all.Locate(e, ref loc)) return;
                var chunk = loc.Chunk!;
                var r = loc.Row;
                if (!chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                    !chunk.TryGetColumn(MeshRendererComponents.MeshRenderer, out var mCol) ||
                    !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
                {
                    return;
                }
                TransformMath.CurrentGlobalMatrix(world, e, gCol.Floats.Slice(r * gCol.StrideWords + GlobalMatrixAt, 12)).CopyTo(tracker.MatScratch);
                var shown = VisibilityComponents.Drawn(vCol, r, hidden, e);
                var overrides = shown ? ReadOverrides(chunk, r, tracker) : null;
                PlaceEntity(target, world, e, tracker.MatScratch, mCol.Get(MeshField, r),
                    mCol.Get(MaterialField, r), mCol.Get(ReceivesDecalsField, r) != 0u, mCol.Get(NumberField, r), shown, IsDeformingArchetype(chunk.Archetype), overrides, full);
            }

            foreach (var e in previouslyWarned)
            {
                PlaceOne(e);
                if (full.ContainsKey(e)) break;
            }
            for (var c = 0; c < LifecycleChannels.Length; c++)
            {
                foreach (var e in ctx.MessagesReader(LifecycleChannels[c]).ReadEntities())
                    PlaceOne(e);
            }

            var done = tracker.Done;
            done.Clear();
            void PlaceChunk(Chunk chunk, int from, int to)
            {
                if (!done.Add(chunk) || to <= from) return;
                if (!chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                    !chunk.TryGetColumn(MeshRendererComponents.MeshRenderer, out var mCol) ||
                    !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
                {
                    return;
                }
                var isDeforming = IsDeformingArchetype(chunk.Archetype);
                var ents = chunk.Entities;
                var gf = gCol.Floats;
                var gStride = gCol.StrideWords;
                var matBuf = tracker.MatScratch;
                for (var r = from; r < to; r++)
                {
                    var e = ents[r];
                    TransformMath.CurrentGlobalMatrix(world, e, gf.Slice(r * gStride + GlobalMatrixAt, 12)).CopyTo(matBuf);
                    var shown = VisibilityComponents.Drawn(vCol, r, hidden, e);
                    var overrides = shown ? ReadOverrides(chunk, r, tracker) : null;
                    PlaceEntity(target, world, e, matBuf, mCol.Get(MeshField, r), mCol.Get(MaterialField, r),
                        mCol.Get(ReceivesDecalsField, r) != 0u, mCol.Get(NumberField, r), shown, isDeforming, overrides, full);
                }
            }

            if (reload)
            {
                all.ForEachChunk(PlaceChunk);
            }
            else
            {
                ctx.Query("edited").ForEachChunk(PlaceChunk);
                ctx.Query("swapped").ForEachChunk(PlaceChunk);
                ctx.Query("toggled").ForEachChunk(PlaceChunk);
            }

            ctx.Query("moved").ForEachChunk((chunk, from, to) =>
            {
                if (!done.Add(chunk)) return;
                if (!chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol)) return;
                var ents = chunk.Entities;
                var gf = gCol.Floats;
                var gStride = gCol.StrideWords;
                for (var r = from; r < to; r++)
                {
                    var slots = target.Instances.SlotsOf(ents[r].Raw);
                    if (slots is { } s)
                        target.Instances.WriteWorld(s.First, s.Count, TransformMath.CurrentGlobalMatrix(world, ents[r], gf.Slice(r * gStride + GlobalMatrixAt, 12)));
                }
            });
            done.Clear();

            if (full.Count > 0)
            {
                var newlyRefused = full.Keys.Where(e => !previouslyWarned.Contains(e)).ToArray();
                if (newlyRefused.Length > 0)
                {
                    var reason = full[newlyRefused[0]];
                    var who = newlyRefused.Length == 1 ? "1 MeshRenderer is" : $"{newlyRefused.Length} MeshRenderers are";
                    ctx.Logger.Warn($"{who} not drawn: {reason}", new JsonObject
                    {
                        ["entities"] = new JsonArray(newlyRefused.Take(16).Select(ValueCodec.EncodeEntityId).ToArray()),
                        ["reason"] = reason,
                    });
                }
            }

            var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (views is null || (views.Enabled && !views.Redraws(world)))
                target.Instances.AdvancePrevWorlds();
            target.Instances.Upload(target.Session);
        });

    public static PerfCounter InstancesCounter { get; } = new(
        "icicle.render.instances",
        static world => world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)?.Instances.Entities ?? 0);

    public static PluginDefinition Plugin { get; } = new(
        "icicle.meshRenderer",
        requires: [TransformPlugin.Instance, RigPlugin.Instance, RenderAssetsPlugin.Plugin, RenderViewsPlugin.Plugin, VisibilityPlugin.Plugin],
        register:
        [
            MeshRendererComponents.MeshRenderer,
            MeshRendererComponents.Deformed,
            MeshRendererComponents.MaterialOverrides,
            MeshRendererComponents.MeshExtract,
            InstancesCounter,
            ExtractSystem,
        ]);
}
