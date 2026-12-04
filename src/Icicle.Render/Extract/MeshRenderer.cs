using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Render.Extract;

public readonly record struct MaterialOverridePairs(uint[] From, uint[] To);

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
    Func<int, OutlineReach?>? outlineReach = null)
{
    public GpuSession Session { get; } = session;
    public InstancePool Instances { get; } = instances;
    public IDeformerPlacer? Deformer { get; } = deformer;

    public ResolvedMesh? Resolve(uint mesh, uint material, MaterialOverridePairs? overrides = null) =>
        resolve(mesh, material, overrides);

    public OutlineReach? OutlineReach(int materialSlot) =>
        outlineReach?.Invoke(materialSlot);
}

/// <summary><c>icicle.MeshRenderer</c>, <c>icicle.MaterialOverrides</c>, <c>icicle.Deformed</c>, and <c>icicle.MeshExtract</c>.</summary>
public static class MeshRendererComponents
{
    public const int MaxOverrides = 8;

    public static ComponentDefinition MeshRenderer { get; } = ComponentDefinition.Define(
        "icicle.MeshRenderer",
        ComponentSchema.Create(
            ("mesh", FieldSchema.AssetRef("icicle.mesh")),
            ("material", FieldSchema.AssetRef("icicle.material"))),
        track: true,
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition MaterialOverrides { get; } = ComponentDefinition.Define(
        "icicle.MaterialOverrides",
        ComponentSchema.Create(
            ("from", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), MaxOverrides)),
            ("to", FieldSchema.Array(FieldSchema.AssetRef("icicle.material"), MaxOverrides))),
        track: true);

    public static ComponentDefinition Deformed { get; } = ComponentDefinition.DefineTag(
        "icicle.Deformed",
        track: true);

    public static ResourceDefinition MeshExtract { get; } =
        ResourceDefinition.DefineObject<MeshExtractTarget>("icicle.MeshExtract", state: false);
}

public static class MeshRendererPlugin
{
    private sealed class TargetTracker
    {
        public int? LastHiddenVersion;
        public bool Initialized;
        public readonly Dictionary<Entity, string> Refused = [];
    }

    private static readonly ConditionalWeakTable<MeshExtractTarget, TargetTracker> Trackers = new();

    private static readonly QueryTerm[] BaseTerms =
    [
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(MeshRendererComponents.MeshRenderer),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ];

    private static uint[] ToUIntArray(object? raw)
    {
        if (raw is uint[] ua) return ua;
        if (raw is object[] oa)
        {
            var res = new uint[oa.Length];
            for (var i = 0; i < oa.Length; i++) res[i] = Convert.ToUInt32(oa[i], System.Globalization.CultureInfo.InvariantCulture);
            return res;
        }
        return [];
    }

    private static bool IsDeforming(World world, Entity e) =>
        world.Get(e, MeshRendererComponents.Deformed) is not null ||
        world.Get(e, AnimationComponents.SkinnedMesh) is not null ||
        world.Get(e, AnimationComponents.MorphWeights) is not null;

    private static void PlaceEntity(
        MeshExtractTarget target,
        World world,
        Entity entity,
        float[] worldMatrix,
        uint mesh,
        uint material,
        bool shown,
        Dictionary<Entity, string> full)
    {
        var instances = target.Instances;
        var deformer = target.Deformer;

        MaterialOverridePairs? overrides = null;
        if (shown && world.Get(entity, MeshRendererComponents.MaterialOverrides) is { } ovRec)
            overrides = new MaterialOverridePairs(ToUIntArray(ovRec["from"]), ToUIntArray(ovRec["to"]));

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
        var deformed = resolved is not null && slots is not null && IsDeforming(world, entity);
        uint? region = deformed ? deformer?.Place(entity, resolved!.Mesh) : null;
        if (region is null) deformer?.Free(entity);
        if (resolved is null || slots is null) return;

        // If GlobalTransform has not been propagated yet (all zero), fall back to Transform.
        var mat = worldMatrix;
        var allZero = true;
        for (var i = 0; i < 12; i++)
        {
            if (mat[i] != 0f) { allZero = false; break; }
        }
        if (allZero) mat = VolumeMath.MatrixOf(world, entity);

        var gm = resolved.Mesh;
        for (var i = 0; i < gm.Sections.Count; i++)
        {
            var s = gm.Sections[i];
            instances.Write(slots.Value.First + i, new InstanceRecord
            {
                World = mat,
                Bounds = gm.Bounds,
                FirstCluster = (uint)s.FirstCluster,
                ClusterCount = (uint)s.ClusterCount,
                LeafClusterCount = (uint)s.LeafClusterCount,
                Material = i < resolved.Materials.Length ? resolved.Materials[i] : 0u,
                Flags = region is null ? 0u : InstancePool.FlagDeformed,
                DeformVertexBase = region ?? (uint)gm.VertexBase,
                StaticVertexBase = (uint)gm.StaticVertexBase,
                InstanceData = 0u,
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
            var loadedAny = ctx.MessagesReader("loaded").Read().Any();
            var reload = loadedAny || !tracker.Initialized || tracker.LastHiddenVersion != hidden?.Version;
            tracker.Initialized = true;
            tracker.LastHiddenVersion = hidden?.Version;

            var full = tracker.Refused;
            var previouslyWarned = new HashSet<Entity>(full.Keys);

            foreach (var msg in ctx.MessagesReader("removed").Read())
            {
                var e = (Entity)msg["entity"]!;
                target.Instances.Free(e.Raw);
                target.Deformer?.Free(e);
                full.Remove(e);
            }

            var all = ctx.Query("all");
            void PlaceOne(Entity e)
            {
                var row = all.Get(e);
                if (row is null) return;
                var mat = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                var mr = row.Read(MeshRendererComponents.MeshRenderer)!;
                var vis = row.GetField<string>(VisibilityComponents.InheritedVisibility, "state");
                PlaceEntity(target, world, e, mat, (uint)mr["mesh"]!, (uint)mr["material"]!,
                    VisibilityComponents.Drawn(vis, hidden, e), full);
            }

            foreach (var e in previouslyWarned)
            {
                PlaceOne(e);
                if (full.ContainsKey(e)) break;
            }
            foreach (var name in (string[])["added", "tagged", "untagged", "overridden", "restored"])
            {
                foreach (var msg in ctx.MessagesReader(name).Read())
                    PlaceOne((Entity)msg["entity"]!);
            }

            var done = new HashSet<Chunk>(ReferenceEqualityComparer.Instance);
            void PlaceChunk(Chunk chunk, int from, int to)
            {
                if (!done.Add(chunk) || to <= from) return;
                if (!chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gCol) ||
                    !chunk.TryGetColumn(MeshRendererComponents.MeshRenderer, out var mCol) ||
                    !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var vCol))
                {
                    return;
                }
                var gAt = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
                var meshAt = MeshRendererComponents.MeshRenderer.Schema.GetField("mesh").WordOffset;
                var matAt = MeshRendererComponents.MeshRenderer.Schema.GetField("material").WordOffset;
                var vAt = VisibilityComponents.InheritedVisibility.Schema.GetField("state").WordOffset;
                var ents = chunk.Entities;
                var gf = gCol.Floats;
                var mu = mCol.Words;
                var vu = vCol.Words;
                var matBuf = new float[12];
                for (var r = from; r < to; r++)
                {
                    var e = ents[r];
                    gf.Slice(r * gCol.StrideWords + gAt, 12).CopyTo(matBuf);
                    var mh = mu[r * mCol.StrideWords + meshAt];
                    var matH = mu[r * mCol.StrideWords + matAt];
                    var visWord = vu[r * vCol.StrideWords + vAt];
                    PlaceEntity(target, world, e, matBuf, mh, matH,
                        VisibilityComponents.Drawn(visWord, hidden, e), full);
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
                var gAt = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;
                var ents = chunk.Entities;
                var gf = gCol.Floats;
                for (var r = from; r < to; r++)
                {
                    var slots = target.Instances.SlotsOf(ents[r].Raw);
                    if (slots is { } s)
                        target.Instances.WriteWorld(s.First, s.Count, gf.Slice(r * gCol.StrideWords + gAt, 12));
                }
            });

            var newlyRefused = full.Keys.Where(e => !previouslyWarned.Contains(e)).ToArray();
            if (newlyRefused.Length > 0)
            {
                var reason = full[newlyRefused[0]];
                var who = newlyRefused.Length == 1 ? "1 MeshRenderer is" : $"{newlyRefused.Length} MeshRenderers are";
                ctx.Logger.Warn($"{who} not drawn: {reason}", new JsonObject
                {
                    ["entities"] = RenderJson.Ulongs(newlyRefused.Take(16).Select(e => e.Raw)),
                    ["reason"] = reason,
                });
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
        requires: [VrmPlugin.Instance, RenderAssetsPlugin.Plugin, RenderViewsPlugin.Plugin, VisibilityPlugin.Plugin],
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
