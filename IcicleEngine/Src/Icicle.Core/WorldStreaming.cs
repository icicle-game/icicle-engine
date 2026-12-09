using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Components for asynchronous distance/hysteresis-driven Sub-Scene World Streaming.</summary>
public static class WorldStreamingComponents
{
    public static ComponentDefinition SubScene { get; } = ComponentDefinition.Define(
        "icicle.SubScene",
        ComponentSchema.Create(
            ("scene", FieldSchema.LazyAssetRef("icicle.scene", 256)),
            ("loadRadius", FieldSchema.F32.Default(50f).Unit("m").Bounds(min: 0)),
            ("unloadRadius", FieldSchema.F32.Default(65f).Unit("m").Bounds(min: 0)),
            ("priority", FieldSchema.I32.Default(0)),
            ("pin", FieldSchema.Bool.Default(false)),
            ("cascadeRelease", FieldSchema.Bool.Default(true))),
        requires: [VolumeComponents.Volume],
        track: true,
        sceneInstance: true);

    public static ComponentDefinition SubSceneState { get; } = ComponentDefinition.Define(
        "icicle.SubSceneState",
        ComponentSchema.Create(
            ("state", FieldSchema.EnumOf("unloaded", "loading", "spawning", "loaded", "unloading", "failed")),
            ("sceneHandle", FieldSchema.U32),
            ("spawnedEntities", FieldSchema.U32),
            ("totalEntities", FieldSchema.U32),
            ("distance", FieldSchema.F32)),
        derived: true);

    public static ComponentDefinition StreamingSource { get; } = ComponentDefinition.Define(
        "icicle.StreamingSource",
        ComponentSchema.Create(
            ("enabled", FieldSchema.Bool.Default(true)),
            ("weight", FieldSchema.F32.Default(1f).Bounds(min: 0)),
            ("radiusScale", FieldSchema.F32.Default(1f).Bounds(min: 0.01)),
            ("channelMask", FieldSchema.U32.Default(0xFFFF_FFFFu))),
        requires: [CoreComponents.Transform]);
}

/// <summary>State configuration and transient runtime resources for World Streaming.</summary>
public static class WorldStreamingResources
{
    public static ResourceDefinition Config { get; } = ResourceDefinition.Define(
        "icicle.WorldStreamingConfig",
        ComponentSchema.Create(
            ("enabled", FieldSchema.Bool.Default(true)),
            ("maxConcurrentLoads", FieldSchema.U32.Default(4u).Bounds(min: 1)),
            ("maxSpawnEntitiesPerStep", FieldSchema.U32.Default(64u).Bounds(min: 1)),
            ("maxDespawnEntitiesPerStep", FieldSchema.U32.Default(128u).Bounds(min: 1)),
            ("editModeStream", FieldSchema.Bool.Default(false))),
        state: true);

    public static ResourceDefinition Runtime { get; } =
        ResourceDefinition.DefineObject<WorldStreamingRuntime>("icicle.WorldStreamingRuntime", state: false);
}

internal sealed class StagedSpawnJob(
    PreparedScenePlan plan,
    Entity rootOwner,
    string relPrefix)
{
    public PreparedScenePlan Plan { get; } = plan;
    public Entity[] Spawned { get; } = new Entity[plan.Count];
    public int NextTopoIndex { get; set; }
    public Entity RootOwner { get; } = rootOwner;
    public string RelPrefix { get; } = relPrefix;
}

internal sealed class StagedDespawnJob(List<Entity> leafFirstEntities, uint releaseHandle, bool cascadeRelease)
{
    /// <summary>Entities collected in BFS order; popped from the tail so deepest leaves despawn first.</summary>
    public List<Entity> BfsEntities { get; } = leafFirstEntities;
    public int RemainingIndex { get; set; } = leafFirstEntities.Count - 1;
    public uint ReleaseHandle { get; } = releaseHandle;
    public bool CascadeRelease { get; set; } = cascadeRelease;
}

internal sealed class TrackedSubScene
{
    public string State { get; set; } = "unloaded";
    public string CanonicalSceneRef { get; set; } = string.Empty;
    public uint SceneHandle { get; set; }
    public bool CascadeRelease { get; set; } = true;
    public bool PendingReload { get; set; }
    public IReadOnlySet<uint>? VariantChainHandles { get; set; }
    public StagedSpawnJob? SpawnJob { get; set; }
    public StagedDespawnJob? DespawnJob { get; set; }
    public uint SpawnedEntities { get; set; }
    public uint TotalEntities { get; set; }
    public double LastDistance { get; set; } = double.PositiveInfinity;
    public string? Error { get; set; }

    public bool HasSyncedState { get; set; }
    public string SyncedState { get; set; } = string.Empty;
    public uint SyncedHandle { get; set; }
    public uint SyncedSpawned { get; set; }
    public uint SyncedTotal { get; set; }
    public float SyncedDistance { get; set; } = float.NaN;
}

/// <summary>Non-state runtime state and reusable scratch buffers for <see cref="WorldStreamingPlugin"/>.</summary>
public sealed class WorldStreamingRuntime
{
    internal readonly record struct SourceSnapshot(
        Entity Entity,
        Vector3 Position,
        float Weight,
        float RadiusScale,
        uint ChannelMask,
        bool FallbackCamera);

    internal readonly record struct SubSceneCandidate(
        Entity Entity,
        string CanonicalSceneRef,
        float LoadRadius,
        float UnloadRadius,
        int Priority,
        bool Pin,
        bool CascadeRelease,
        bool VolumeEnabled,
        double MinDistance,
        bool WantsLoad,
        bool WantsUnload,
        TrackedSubScene Tracked);

    internal Dictionary<Entity, TrackedSubScene> Tracked { get; } = [];
    internal List<SourceSnapshot> SourcesScratch { get; } = [];
    internal List<SubSceneCandidate> CandidatesScratch { get; } = [];
    internal List<Entity> StaleKeysScratch { get; } = [];
    internal List<uint> PendingReleasesScratch { get; } = [];
    internal List<ComponentInit> InitsScratch { get; } = [];
}

/// <summary>Registers Sub-Scene streaming components, config/runtime resources, budgeted streaming system, and <c>scene.streaming_*</c> RPCs.</summary>
public static class WorldStreamingPlugin
{
    public const string UpdateSystemId = "icicle.streaming.update";

    private static readonly FieldSchema SubSceneSceneField = WorldStreamingComponents.SubScene.Schema.GetField("scene").Field;
    private static readonly int SubSceneSceneOff = WorldStreamingComponents.SubScene.Schema.GetField("scene").WordOffset;
    private static readonly int SubSceneLoadOff = WorldStreamingComponents.SubScene.Schema.GetField("loadRadius").WordOffset;
    private static readonly uint SubSceneLoadMask = WorldStreamingComponents.SubScene.Schema.GetField("loadRadius").Field.Mask![0];
    private static readonly int SubSceneUnloadOff = WorldStreamingComponents.SubScene.Schema.GetField("unloadRadius").WordOffset;
    private static readonly uint SubSceneUnloadMask = WorldStreamingComponents.SubScene.Schema.GetField("unloadRadius").Field.Mask![0];
    private static readonly int SubScenePrioOff = WorldStreamingComponents.SubScene.Schema.GetField("priority").WordOffset;
    private static readonly int SubScenePinOff = WorldStreamingComponents.SubScene.Schema.GetField("pin").WordOffset;
    private static readonly int SubSceneCascadeOff = WorldStreamingComponents.SubScene.Schema.GetField("cascadeRelease").WordOffset;
    private static readonly uint SubSceneCascadeMask = WorldStreamingComponents.SubScene.Schema.GetField("cascadeRelease").Field.Mask![0];

    private static readonly int SourceEnabledOff = WorldStreamingComponents.StreamingSource.Schema.GetField("enabled").WordOffset;
    private static readonly uint SourceEnabledMask = WorldStreamingComponents.StreamingSource.Schema.GetField("enabled").Field.Mask![0];
    private static readonly int SourceWeightOff = WorldStreamingComponents.StreamingSource.Schema.GetField("weight").WordOffset;
    private static readonly uint SourceWeightMask = WorldStreamingComponents.StreamingSource.Schema.GetField("weight").Field.Mask![0];
    private static readonly int SourceRadiusScaleOff = WorldStreamingComponents.StreamingSource.Schema.GetField("radiusScale").WordOffset;
    private static readonly uint SourceRadiusScaleMask = WorldStreamingComponents.StreamingSource.Schema.GetField("radiusScale").Field.Mask![0];
    private static readonly int SourceMaskOff = WorldStreamingComponents.StreamingSource.Schema.GetField("channelMask").WordOffset;
    private static readonly uint SourceMaskDefault = WorldStreamingComponents.StreamingSource.Schema.GetField("channelMask").Field.Mask![0];

    private static readonly int CfgEnabledOff = WorldStreamingResources.Config.Schema.GetField("enabled").WordOffset;
    private static readonly uint CfgEnabledMask = WorldStreamingResources.Config.Schema.GetField("enabled").Field.Mask![0];
    private static readonly int CfgMaxLoadsOff = WorldStreamingResources.Config.Schema.GetField("maxConcurrentLoads").WordOffset;
    private static readonly uint CfgMaxLoadsMask = WorldStreamingResources.Config.Schema.GetField("maxConcurrentLoads").Field.Mask![0];
    private static readonly int CfgMaxSpawnOff = WorldStreamingResources.Config.Schema.GetField("maxSpawnEntitiesPerStep").WordOffset;
    private static readonly uint CfgMaxSpawnMask = WorldStreamingResources.Config.Schema.GetField("maxSpawnEntitiesPerStep").Field.Mask![0];
    private static readonly int CfgMaxDespawnOff = WorldStreamingResources.Config.Schema.GetField("maxDespawnEntitiesPerStep").WordOffset;
    private static readonly uint CfgMaxDespawnMask = WorldStreamingResources.Config.Schema.GetField("maxDespawnEntitiesPerStep").Field.Mask![0];
    private static readonly int CfgEditModeOff = WorldStreamingResources.Config.Schema.GetField("editModeStream").WordOffset;

    private static float ReadMaskedF32(ReadOnlySpan<uint> words, int off, uint mask) =>
        BitConverter.UInt32BitsToSingle(words[off] ^ mask);

    private static void ReadColumnMatrixInto(
        bool hasGt,
        in ColumnView gtCol,
        bool hasTf,
        in ColumnView tfCol,
        int row,
        ReadOnlySpan<float> zeroGt,
        Span<float> dst)
    {
        if (hasGt)
        {
            var gtFloats = gtCol.Floats;
            var gtBase = row * gtCol.StrideWords;
            var nonZero = false;
            for (var i = 0; i < 12; i++)
            {
                var v = gtFloats[gtBase + i];
                dst[i] = v;
                if (v != 0f) nonZero = true;
            }
            if (nonZero) return;
        }
        if (hasTf)
        {
            VolumePlugin.ReadMatrixInto(
                zeroGt, 0,
                tfCol.Words, tfCol.Floats, row * tfCol.StrideWords,
                dst);
            return;
        }
        dst.Clear();
        dst[0] = 1f;
        dst[5] = 1f;
        dst[10] = 1f;
    }

    internal static void ReadEntityMatrixInto(World world, Entity entity, Span<float> dst)
    {
        if (world.TryLocate(entity, out var arch, out var chunk, out var row))
        {
            var hasGt = arch.GlobalTransformSlot >= 0;
            var hasTf = arch.TransformSlot >= 0;
            if (hasGt || hasTf)
            {
                var gtCol = hasGt ? chunk.GetColumn(arch.GlobalTransformSlot) : default;
                var tfCol = hasTf ? chunk.GetColumn(arch.TransformSlot) : default;
                Span<float> zeroGt = stackalloc float[12];
                ReadColumnMatrixInto(hasGt, in gtCol, hasTf, in tfCol, row, zeroGt, dst);
                return;
            }
        }
        dst.Clear();
        dst[0] = 1f;
        dst[5] = 1f;
        dst[10] = 1f;
    }

    private static (bool Enabled, uint MaxLoads, uint MaxSpawn, uint MaxDespawn, bool EditModeStream) ReadConfig(World world)
    {
        var w = world.GetResourceWords(WorldStreamingResources.Config);
        return (
            (w[CfgEnabledOff] ^ CfgEnabledMask) != 0u,
            Math.Max(1u, w[CfgMaxLoadsOff] ^ CfgMaxLoadsMask),
            Math.Max(1u, w[CfgMaxSpawnOff] ^ CfgMaxSpawnMask),
            Math.Max(1u, w[CfgMaxDespawnOff] ^ CfgMaxDespawnMask),
            w[CfgEditModeOff] != 0u);
    }

    private static string CanonicalizeRef(AssetStore assets, string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        try { return assets.CanonicalRef(raw); }
        catch (ArgumentOutOfRangeException) { return raw; }
    }

    private static void GatherSources(World world, List<WorldStreamingRuntime.SourceSnapshot> dst)
    {
        dst.Clear();
        Span<float> mat = stackalloc float[12];
        Span<float> zeroGt = stackalloc float[12];
        foreach (var arch in world.Archetypes)
        {
            if (!arch.TryGetSlot(WorldStreamingComponents.StreamingSource, out var ssSlot)) continue;
            var gtSlot = arch.GlobalTransformSlot;
            var tfSlot = arch.TransformSlot;
            foreach (var chunk in arch.Chunks)
            {
                var ssCol = chunk.GetColumn(ssSlot);
                var words = ssCol.Words;
                var stride = ssCol.StrideWords;
                var entities = chunk.Entities;
                var hasGt = gtSlot >= 0;
                var hasTf = tfSlot >= 0;
                var gtCol = hasGt ? chunk.GetColumn(gtSlot) : default;
                var tfCol = hasTf ? chunk.GetColumn(tfSlot) : default;
                for (var row = 0; row < chunk.Length; row++)
                {
                    var b = row * stride;
                    if ((words[b + SourceEnabledOff] ^ SourceEnabledMask) == 0u) continue;
                    var e = entities[row];
                    ReadColumnMatrixInto(hasGt, in gtCol, hasTf, in tfCol, row, zeroGt, mat);
                    var weight = MathF.Max(0f, ReadMaskedF32(words, b + SourceWeightOff, SourceWeightMask));
                    var radiusScale = MathF.Max(0.01f, ReadMaskedF32(words, b + SourceRadiusScaleOff, SourceRadiusScaleMask));
                    var mask = words[b + SourceMaskOff] ^ SourceMaskDefault;
                    dst.Add(new WorldStreamingRuntime.SourceSnapshot(e, new Vector3(mat[3], mat[7], mat[11]), weight, radiusScale, mask, false));
                }
            }
        }
        if (dst.Count > 1)
            dst.Sort(static (a, b) => a.Entity.Raw.CompareTo(b.Entity.Raw));

        if (dst.Count > 0) return;

        // Fallback to primary window Camera via dynamic Registry lookup so Icicle.Core stays 0-dependency.
        var camEntry = world.Registry.GetEntry(ComponentDefinition.Kind, "icicle.Camera");
        if (camEntry is not { Enabled: true }) return;
        var camComp = camEntry.Value;
        var hasBest = false;
        Entity bestEntity = default;
        var bestOrder = int.MaxValue;
        foreach (var arch in world.Archetypes)
        {
            if (!arch.Has(camComp)) continue;
            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities)
                {
                    var rec = world.Get(e, camComp);
                    if (rec is null) continue;
                    if (!string.Equals(rec.GetValueOrDefault("target") as string, "window", StringComparison.Ordinal))
                        continue;
                    var order = rec.TryGetValue("order", out var ordObj) && ordObj is int oi ? oi : 0;
                    if (!hasBest || order < bestOrder || (order == bestOrder && e.Raw < bestEntity.Raw))
                    {
                        hasBest = true;
                        bestEntity = e;
                        bestOrder = order;
                    }
                }
            }
        }
        if (hasBest)
        {
            ReadEntityMatrixInto(world, bestEntity, mat);
            dst.Add(new WorldStreamingRuntime.SourceSnapshot(bestEntity, new Vector3(mat[3], mat[7], mat[11]), 1f, 1f, 0xFFFF_FFFFu, true));
        }
    }

    private static double EvaluateMinDistance(
        ReadOnlySpan<float> mat,
        in VolumeData vol,
        List<WorldStreamingRuntime.SourceSnapshot> sources)
    {
        if (!vol.IsEnabled) return double.PositiveInfinity;
        if (vol.IsUnbound)
        {
            for (var i = 0; i < sources.Count; i++)
            {
                if ((vol.Channel & sources[i].ChannelMask) != 0u) return 0.0;
            }
            return double.PositiveInfinity;
        }
        if (sources.Count == 0) return double.PositiveInfinity;
        var minDist = double.PositiveInfinity;
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if ((vol.Channel & s.ChannelMask) == 0u) continue;
            var raw = VolumeMath.EvaluateVolumeSdf(s.Position, mat, vol);
            var scaled = raw > 0.0 ? raw / Math.Max(0.01, s.RadiusScale) : raw;
            if (scaled < minDist) minDist = scaled;
        }
        return minDist;
    }

    private static List<Entity> CollectSubtreeBfs(World world, Entity subSceneEntity)
    {
        var list = new List<Entity>();
        var direct = world.Children(subSceneEntity);
        for (var i = 0; i < direct.Count; i++) list.Add(direct[i]);
        for (var i = 0; i < list.Count; i++)
        {
            var cur = list[i];
            if (!world.Alive(cur)) continue;
            var kids = world.Children(cur);
            for (var j = 0; j < kids.Count; j++) list.Add(kids[j]);
        }
        return list;
    }

    private static void DespawnSubtreeLeafFirstImmediate(World world, Entity subSceneEntity)
    {
        var bfs = CollectSubtreeBfs(world, subSceneEntity);
        for (var i = bfs.Count - 1; i >= 0; i--)
        {
            var e = bfs[i];
            if (!world.Alive(e)) continue;
            world.Despawn(e);
        }
    }

    private static bool IsAncestorCycle(World world, WorldStreamingRuntime runtime, Entity subSceneEntity, uint candidateHandle) =>
        SceneCodec.IsInsideSameScene(world, subSceneEntity, candidateHandle, runtime);

    private static void TrySafeCascadeReleaseBatch(
        World world,
        AssetStore assets,
        WorldStreamingRuntime runtime,
        List<uint> handles)
    {
        if (handles.Count == 0) return;

        List<uint>? candidates = null;
        HashSet<uint>? seen = null;
        for (var i = 0; i < handles.Count; i++)
        {
            var handle = handles[i];
            if (handle == 0u) continue;
            if (!(seen ??= []).Add(handle)) continue;
            var info = assets.GetInfo(handle);
            if (info is null || info.State == AssetState.Released) continue;

            var heldByTracked = false;
            foreach (var (otherEnt, other) in runtime.Tracked)
            {
                if (!world.Alive(otherEnt)) continue;
                if (other.State is not ("loading" or "spawning" or "loaded" or "unloading")) continue;
                if (other.SceneHandle == handle ||
                    other.DespawnJob?.ReleaseHandle == handle ||
                    (other.VariantChainHandles is { } chain && chain.Contains(handle)))
                {
                    heldByTracked = true;
                    break;
                }
            }
            if (!heldByTracked)
                (candidates ??= []).Add(handle);
        }
        if (candidates is not { Count: > 0 }) return;

        var references = AssetReferrers.GetReferences(world);
        List<uint>? safeRoots = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var handle = candidates[i];
            if (!references.TryGetValue(handle, out var refs) || refs.Count == 0)
                (safeRoots ??= []).Add(handle);
        }
        if (safeRoots is { Count: > 0 })
            _ = AssetReferrers.CascadeReleaseHandles(world, assets, safeRoots, references);
    }

    private static float FiniteDistanceForPod(double d) =>
        double.IsFinite(d) ? (float)d : (d < 0.0 ? 0f : float.MaxValue);

    private static void SyncSubSceneState(World world, Entity e, TrackedSubScene tracked)
    {
        var podDist = FiniteDistanceForPod(tracked.LastDistance);
        var hasComp = world.TryLocate(e, out var arch, out _, out _) && arch.Has(WorldStreamingComponents.SubSceneState);
        if (hasComp && tracked.HasSyncedState &&
            string.Equals(tracked.SyncedState, tracked.State, StringComparison.Ordinal) &&
            tracked.SyncedHandle == tracked.SceneHandle &&
            tracked.SyncedSpawned == tracked.SpawnedEntities &&
            tracked.SyncedTotal == tracked.TotalEntities &&
            tracked.SyncedDistance == podDist)
        {
            return;
        }
        world.Insert(e, WorldStreamingComponents.SubSceneState.Init(
            ("state", tracked.State),
            ("sceneHandle", tracked.SceneHandle),
            ("spawnedEntities", tracked.SpawnedEntities),
            ("totalEntities", tracked.TotalEntities),
            ("distance", podDist)));
        tracked.HasSyncedState = true;
        tracked.SyncedState = tracked.State;
        tracked.SyncedHandle = tracked.SceneHandle;
        tracked.SyncedSpawned = tracked.SpawnedEntities;
        tracked.SyncedTotal = tracked.TotalEntities;
        tracked.SyncedDistance = podDist;
    }

    private static int CompareCandidates(WorldStreamingRuntime.SubSceneCandidate a, WorldStreamingRuntime.SubSceneCandidate b)
    {
        var cmp = b.Pin.CompareTo(a.Pin);
        if (cmp != 0) return cmp;
        cmp = b.Priority.CompareTo(a.Priority);
        if (cmp != 0) return cmp;
        cmp = a.MinDistance.CompareTo(b.MinDistance);
        if (cmp != 0) return cmp;
        cmp = string.CompareOrdinal(a.CanonicalSceneRef, b.CanonicalSceneRef);
        if (cmp != 0) return cmp;
        return a.Entity.Raw.CompareTo(b.Entity.Raw);
    }

    public static SystemDefinition UpdateSystem { get; } = SystemDefinition.Define(
        UpdateSystemId,
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.TransformSetId],
        edit: EditPolicy.Run,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["log"] = SystemParam.Log(),
            ["nodes"] = SystemParam.Query([QueryTerm.Read(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]),
            ["events"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            var assets = AssetStore.Of(world);
            var runtime = world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime);
            if (assets is null || runtime is null) return;

            HashSet<uint>? renewed = null;
            foreach (var ev in ctx.MessagesReader("events").Read())
            {
                var kind = ev["event"] as string;
                if (kind is "loaded" or "reloaded")
                {
                    var handle = (uint)ev["asset"]!;
                    if (string.Equals(assets.GetKind(handle), SceneComponents.SceneAssetKind.Id, StringComparison.Ordinal))
                        (renewed ??= []).Add(handle);
                }
            }
            if (renewed is not null)
                assets.ExpandSceneDependents(renewed);

            var ledger = SceneInstanceLedger.For(world);

            // 1. Clean up jobs & tracked records for despawned or component-removed SubScene entities.
            if (runtime.Tracked.Count > 0)
            {
                var stale = runtime.StaleKeysScratch;
                var releases = runtime.PendingReleasesScratch;
                stale.Clear();
                releases.Clear();

                foreach (var (e, tracked) in runtime.Tracked)
                {
                    if (!world.Alive(e))
                    {
                        stale.Add(e);
                        var relHandle = tracked.DespawnJob?.ReleaseHandle ?? tracked.SceneHandle;
                        var relCascade = tracked.DespawnJob?.CascadeRelease ?? tracked.CascadeRelease;
                        if (relHandle != 0u && relCascade) releases.Add(relHandle);
                    }
                    else if (!(world.TryLocate(e, out var arch, out _, out _) && arch.Has(WorldStreamingComponents.SubScene)))
                    {
                        stale.Add(e);
                        DespawnSubtreeLeafFirstImmediate(world, e);
                        if (world.TryLocate(e, out var a2, out _, out _) && a2.Has(WorldStreamingComponents.SubSceneState))
                            world.Remove(e, WorldStreamingComponents.SubSceneState);
                        var relHandle = tracked.DespawnJob?.ReleaseHandle ?? tracked.SceneHandle;
                        var relCascade = tracked.DespawnJob?.CascadeRelease ?? tracked.CascadeRelease;
                        if (relHandle != 0u && relCascade) releases.Add(relHandle);
                    }
                }

                for (var i = 0; i < stale.Count; i++)
                    runtime.Tracked.Remove(stale[i]);
                TrySafeCascadeReleaseBatch(world, assets, runtime, releases);
            }

            // 2. Skip streaming work if globally disabled or no SubScene entities exist.
            var (cfgEnabled, maxConcurrentLoads, maxSpawnPerStep, maxDespawnPerStep, editModeStream) = ReadConfig(world);
            if (!cfgEnabled) return;

            var anySubScenes = false;
            foreach (var arch in world.Archetypes)
            {
                if (arch.Chunks.Count > 0 && arch.Has(WorldStreamingComponents.SubScene) && arch.Has(VolumeComponents.Volume))
                {
                    anySubScenes = true;
                    break;
                }
            }
            if (!anySubScenes) return;

            // 3. Collect sources (or primary Camera fallback), evaluate every SubScene with hysteresis, and sort deterministically.
            var sources = runtime.SourcesScratch;
            GatherSources(world, sources);

            var candidates = runtime.CandidatesScratch;
            candidates.Clear();
            var editGate = ctx.IsEditMode && !editModeStream;

            Span<float> volMat = stackalloc float[12];
            Span<float> zeroGt = stackalloc float[12];
            foreach (var arch in world.Archetypes)
            {
                if (!arch.TryGetSlot(WorldStreamingComponents.SubScene, out var subSlot) ||
                    !arch.TryGetSlot(VolumeComponents.Volume, out var volSlot))
                {
                    continue;
                }
                var gtSlot = arch.GlobalTransformSlot;
                var tfSlot = arch.TransformSlot;
                var hasGt = gtSlot >= 0;
                var hasTf = tfSlot >= 0;
                foreach (var chunk in arch.Chunks)
                {
                    var subCol = chunk.GetColumn(subSlot);
                    var volCol = chunk.GetColumn(volSlot);
                    var gtCol = hasGt ? chunk.GetColumn(gtSlot) : default;
                    var tfCol = hasTf ? chunk.GetColumn(tfSlot) : default;
                    var sWords = subCol.Words;
                    var sStride = subCol.StrideWords;
                    var vWords = volCol.Words;
                    var vFloats = volCol.Floats;
                    var vStride = volCol.StrideWords;
                    var entities = chunk.Entities;

                    for (var row = 0; row < chunk.Length; row++)
                    {
                        var e = entities[row];
                        var sb = row * sStride;
                        var rawSceneRef = (string)SubSceneSceneField.Read(sWords, sb + SubSceneSceneOff);
                        var canonRef = CanonicalizeRef(assets, rawSceneRef);
                        var loadRadius = MathF.Max(0f, ReadMaskedF32(sWords, sb + SubSceneLoadOff, SubSceneLoadMask));
                        var unloadRadius = MathF.Max(0f, ReadMaskedF32(sWords, sb + SubSceneUnloadOff, SubSceneUnloadMask));
                        var priority = unchecked((int)sWords[sb + SubScenePrioOff]);
                        var pin = sWords[sb + SubScenePinOff] != 0u;
                        var cascadeRelease = (sWords[sb + SubSceneCascadeOff] ^ SubSceneCascadeMask) != 0u;

                        var vol = VolumePlugin.ReadVolumeData(vWords, vFloats, row * vStride);
                        ReadColumnMatrixInto(hasGt, in gtCol, hasTf, in tfCol, row, zeroGt, volMat);
                        var minDist = EvaluateMinDistance(volMat, in vol, sources);
                        var effUnload = Math.Max((double)loadRadius, (double)unloadRadius);

                        bool wantsLoad;
                        bool wantsUnload;
                        if (string.IsNullOrEmpty(canonRef))
                        {
                            wantsLoad = false;
                            wantsUnload = true;
                        }
                        else if (editGate)
                        {
                            wantsLoad = pin;
                            wantsUnload = !pin;
                        }
                        else
                        {
                            wantsLoad = pin || (vol.IsEnabled && minDist <= loadRadius);
                            wantsUnload = !pin && (!vol.IsEnabled || minDist > effUnload);
                        }

                        if (!runtime.Tracked.TryGetValue(e, out var tracked))
                        {
                            tracked = new TrackedSubScene();
                            runtime.Tracked[e] = tracked;
                        }
                        tracked.LastDistance = minDist;

                        candidates.Add(new WorldStreamingRuntime.SubSceneCandidate(
                            e, canonRef, loadRadius, unloadRadius, priority, pin, cascadeRelease,
                            vol.IsEnabled, minDist, wantsLoad, wantsUnload, tracked));
                    }
                }
            }

            if (candidates.Count == 0) return;
            if (candidates.Count > 1) candidates.Sort(CompareCandidates);

            // Propagate ancestor SubScene unloads downward so nested SubScenes never spawn/stay active under an unloading parent.
            HashSet<Entity>? unloadingOwners = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                var t = c.Tracked;
                var sc = !string.IsNullOrEmpty(t.CanonicalSceneRef) &&
                    !string.Equals(t.CanonicalSceneRef, c.CanonicalSceneRef, StringComparison.Ordinal);
                var sr = t.State is "loaded" or "spawning" && t.SceneHandle != 0u && renewed is not null && renewed.Contains(t.SceneHandle);
                if (t.State == "unloading" ||
                    ((t.State is "loaded" or "spawning" or "loading") && (c.WantsUnload || sc)) ||
                    sr)
                {
                    (unloadingOwners ??= []).Add(c.Entity);
                }
            }
            if (unloadingOwners is { Count: > 0 })
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    var cur = ValueCodec.TryGetParent(world, c.Entity);
                    while (cur.HasValue && world.Alive(cur.Value))
                    {
                        if (unloadingOwners.Contains(cur.Value))
                        {
                            candidates[i] = c with { WantsLoad = false, WantsUnload = true };
                            c.Tracked.SpawnJob = null;
                            break;
                        }
                        cur = ValueCodec.TryGetParent(world, cur.Value);
                    }
                }
            }

            // 4. Budgeted Unload (leaf-first reverse BFS) + mid-unload re-entry cancel + sceneRef change / hot-reload handling.
            var phase4Releases = runtime.PendingReleasesScratch;
            phase4Releases.Clear();
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                var sceneChanged = !string.IsNullOrEmpty(t.CanonicalSceneRef) &&
                    !string.Equals(t.CanonicalSceneRef, c.CanonicalSceneRef, StringComparison.Ordinal);
                var sceneReloaded = t.SceneHandle != 0u && renewed is not null && renewed.Contains(t.SceneHandle);

                if (t.PendingReload && (c.WantsUnload || sceneChanged || string.IsNullOrEmpty(c.CanonicalSceneRef)))
                {
                    t.PendingReload = false;
                    if (t.DespawnJob is not null && t.CascadeRelease)
                        t.DespawnJob.CascadeRelease = true;
                }

                // Cancel unload smoothly if source re-entered <= loadRadius for the same scene (not during a budgeted hot-reload unload).
                if (t.State == "unloading" && c.WantsLoad && !sceneChanged && !t.PendingReload)
                {
                    var keepHandle = t.DespawnJob?.ReleaseHandle ?? t.SceneHandle;
                    t.DespawnJob = null;
                    DespawnSubtreeLeafFirstImmediate(world, c.Entity);
                    t.SpawnedEntities = 0u;
                    t.TotalEntities = 0u;
                    if (keepHandle != 0u && assets.GetState(new AssetHandle(keepHandle)) == AssetState.Ready)
                    {
                        t.SceneHandle = keepHandle;
                        t.State = "loading"; // Phase B immediately prepares & starts spawning without releasing assets!
                    }
                    else
                    {
                        t.SceneHandle = 0u;
                        t.CanonicalSceneRef = string.Empty;
                        t.VariantChainHandles = null;
                        t.State = "unloaded";
                    }
                    continue;
                }

                // Clear failed state when moving out of range, changing scene ref, or hot-reloading the failed scene so retry is clean.
                if (t.State == "failed" && (c.WantsUnload || sceneChanged || sceneReloaded || string.IsNullOrEmpty(c.CanonicalSceneRef)))
                {
                    var oldHandle = t.SceneHandle;
                    var oldCascade = (c.WantsUnload || sceneChanged || string.IsNullOrEmpty(c.CanonicalSceneRef)) && t.CascadeRelease;
                    t.State = "unloaded";
                    t.SceneHandle = 0u;
                    t.CanonicalSceneRef = string.Empty;
                    t.VariantChainHandles = null;
                    t.Error = null;
                    t.SpawnedEntities = 0u;
                    t.TotalEntities = 0u;
                    t.PendingReload = sceneReloaded && !c.WantsUnload && !sceneChanged && !string.IsNullOrEmpty(c.CanonicalSceneRef);
                    if (oldHandle != 0u && oldCascade) phase4Releases.Add(oldHandle);
                    continue;
                }

                var triggerUnload =
                    ((t.State is "loaded" or "spawning" or "loading") && (c.WantsUnload || sceneChanged)) ||
                    ((t.State is "loaded" or "spawning") && sceneReloaded);
                if (triggerUnload)
                {
                    t.SpawnJob = null;
                    t.PendingReload = sceneReloaded && !c.WantsUnload && !sceneChanged && !string.IsNullOrEmpty(c.CanonicalSceneRef);
                    var oldHandle = t.SceneHandle;
                    var oldCascade = (c.WantsUnload || sceneChanged) && t.CascadeRelease;
                    var bfs = CollectSubtreeBfs(world, c.Entity);
                    if (bfs.Count > 0)
                    {
                        t.DespawnJob = new StagedDespawnJob(bfs, oldHandle, oldCascade);
                        t.State = "unloading";
                        t.SpawnedEntities = (uint)bfs.Count;
                    }
                    else
                    {
                        t.State = "unloaded";
                        t.SceneHandle = 0u;
                        t.CanonicalSceneRef = string.Empty;
                        t.VariantChainHandles = null;
                        t.SpawnedEntities = 0u;
                        t.TotalEntities = 0u;
                        t.Error = null;
                        if (oldHandle != 0u && oldCascade) phase4Releases.Add(oldHandle);
                    }
                }
            }

            var despawnBudget = (int)maxDespawnPerStep;
            for (var i = 0; i < candidates.Count && despawnBudget > 0; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.State != "unloading" || t.DespawnJob is not { } job) continue;

                while (despawnBudget > 0 && job.RemainingIndex >= 0)
                {
                    var doomed = job.BfsEntities[job.RemainingIndex--];
                    if (!world.Alive(doomed)) continue;
                    world.Despawn(doomed);
                    despawnBudget--;
                }

                // Re-check in case external gameplay spawned extra children during unload.
                if (job.RemainingIndex < 0)
                {
                    var leftover = CollectSubtreeBfs(world, c.Entity);
                    if (leftover.Count > 0)
                    {
                        t.DespawnJob = new StagedDespawnJob(leftover, job.ReleaseHandle, job.CascadeRelease);
                        t.SpawnedEntities = (uint)leftover.Count;
                    }
                    else
                    {
                        var relHandle = job.ReleaseHandle;
                        var relCascade = job.CascadeRelease;
                        t.DespawnJob = null;
                        t.State = "unloaded";
                        t.SceneHandle = 0u;
                        t.CanonicalSceneRef = string.Empty;
                        t.VariantChainHandles = null;
                        t.SpawnedEntities = 0u;
                        t.TotalEntities = 0u;
                        t.Error = null;
                        if (relHandle != 0u && relCascade) phase4Releases.Add(relHandle);
                    }
                }
                else
                {
                    t.SpawnedEntities = (uint)(job.RemainingIndex + 1);
                }
            }

            // Reclaim tracked records & assets for any nested SubScenes despawned by an unloading ancestor in Phase 4.
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (!runtime.Tracked.Remove(c.Entity)) continue;
                var relHandle = t.DespawnJob?.ReleaseHandle ?? t.SceneHandle;
                var relCascade = t.DespawnJob?.CascadeRelease ?? t.CascadeRelease;
                if (relHandle != 0u && relCascade)
                    phase4Releases.Add(relHandle);
            }

            TrySafeCascadeReleaseBatch(world, assets, runtime, phase4Releases);

            // 5. Promote ready loads (loading -> spawning) so freed load slots are immediately available for Phase 6.
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.State != "loading") continue;
                var handle = t.SceneHandle;
                var info = handle != 0u ? assets.GetInfo(handle) : null;
                if (info is null)
                {
                    t.State = "failed";
                    t.Error = $"Scene handle {handle} is unknown.";
                    continue;
                }
                if (info.State == AssetState.Failed)
                {
                    t.State = "failed";
                    t.Error = $"Scene {info.Ref} failed: {info.Error}";
                    ctx.Logger.Error($"Sub-Scene {c.Entity} failed to load {info.Ref}: {info.Error}");
                    continue;
                }
                if (info.State == AssetState.Released)
                {
                    t.State = "unloaded";
                    t.SceneHandle = 0u;
                    t.CanonicalSceneRef = string.Empty;
                    t.VariantChainHandles = null;
                    continue;
                }
                if (info.State != AssetState.Ready) continue;

                try
                {
                    var sceneData = assets.GetData(handle);
                    var raw = sceneData as JsonObject
                        ?? (sceneData as SceneDocument)?.ToJson()
                        ?? throw new SceneError("format", "decoded scene asset is invalid");
                    var resolved = SceneCodec.ResolveSceneDocument(world, raw, selfHandle: handle);
                    if (resolved.Status == SceneResolveStatus.NotReady) continue;

                    t.VariantChainHandles = resolved.VariantChainHandles;
                    if (IsAncestorCycle(world, runtime, c.Entity, handle))
                        throw new SceneError("scene", $"Sub-Scene {c.Entity} cannot spawn {info.Ref}: it is inside an ancestor of the same Scene");
                    if (SceneCodec.HasVariantAncestorCycle(world, c.Entity, handle, resolved.VariantChainHandles, runtime))
                        throw new SceneError("base", $"Sub-Scene {c.Entity} cannot spawn {info.Ref}: its Variant chain contains an ancestor Scene");

                    var plan = SceneCodec.PrepareScenePlan(world, resolved.Document!, SceneLoadMode.Additive, under: c.Entity);
                    var rootOwner = c.Entity;
                    var relPrefix = string.Empty;
                    if (SceneInstanceLedger.TryGet(world, c.Entity, out var ownerRec))
                    {
                        rootOwner = ownerRec.RootOwner;
                        relPrefix = ownerRec.RelativePath + "/";
                    }
                    t.SpawnJob = new StagedSpawnJob(plan, rootOwner, relPrefix);
                    t.State = "spawning";
                    t.SpawnedEntities = 0u;
                    t.TotalEntities = (uint)plan.Count;
                    t.Error = null;
                }
                catch (Exception ex)
                {
                    t.SpawnJob = null;
                    t.State = "failed";
                    t.Error = ex.Message;
                    ctx.Logger.Error($"Sub-Scene {c.Entity} cannot spawn {info.Ref}: {ex.Message}");
                }
            }

            // 6. Start concurrent async loads (unloaded -> loading) up to maxConcurrentLoads in deterministic priority order.
            var inFlightLoads = 0u;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (world.Alive(candidates[i].Entity) && candidates[i].Tracked.State == "loading") inFlightLoads++;
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                var shouldLoad = c.WantsLoad || (t.PendingReload && !c.WantsUnload);
                if (t.State != "unloaded" || !shouldLoad || string.IsNullOrEmpty(c.CanonicalSceneRef))
                    continue;
                if (inFlightLoads >= maxConcurrentLoads) break;

                t.PendingReload = false;
                try
                {
                    var existingHandle = assets.Lookup(c.CanonicalSceneRef);
                    if (existingHandle.HasValue && IsAncestorCycle(world, runtime, c.Entity, existingHandle.Value))
                    {
                        t.State = "failed";
                        t.SceneHandle = existingHandle.Value;
                        t.CanonicalSceneRef = c.CanonicalSceneRef;
                        t.CascadeRelease = c.CascadeRelease;
                        t.Error = $"Sub-Scene {c.Entity} cannot load {c.CanonicalSceneRef}: it is inside an ancestor of the same Scene.";
                        ctx.Logger.Error(t.Error);
                        continue;
                    }

                    var handle = assets.Load(c.CanonicalSceneRef);
                    if (IsAncestorCycle(world, runtime, c.Entity, handle))
                    {
                        t.State = "failed";
                        t.SceneHandle = handle;
                        t.CanonicalSceneRef = c.CanonicalSceneRef;
                        t.CascadeRelease = c.CascadeRelease;
                        t.Error = $"Sub-Scene {c.Entity} cannot load {c.CanonicalSceneRef}: it is inside an ancestor of the same Scene.";
                        ctx.Logger.Error(t.Error);
                        continue;
                    }

                    t.CanonicalSceneRef = c.CanonicalSceneRef;
                    t.SceneHandle = handle;
                    t.CascadeRelease = c.CascadeRelease;
                    t.VariantChainHandles = null;
                    t.Error = null;
                    t.SpawnedEntities = 0u;
                    t.TotalEntities = 0u;
                    t.State = "loading";
                    inFlightLoads++;
                }
                catch (Exception ex)
                {
                    t.State = "failed";
                    t.CanonicalSceneRef = c.CanonicalSceneRef;
                    t.CascadeRelease = c.CascadeRelease;
                    t.Error = ex.Message;
                    ctx.Logger.Error($"Sub-Scene {c.Entity} failed to request {c.CanonicalSceneRef}: {ex.Message}");
                }
            }

            // 7. Budgeted Staged Spawn (parent-before-child + immediate ChildOf + PlaceSubtree + cross-entity EntityRefs at completion).
            var spawnBudget = (int)maxSpawnPerStep;
            var nodesQuery = ctx.Query("nodes");
            var inits = runtime.InitsScratch;
            var anyTransformPlaced = false;
            var needRedraw = false;
            Span<float> subMat = stackalloc float[12];

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.State != "spawning" || t.SpawnJob is not { } job) continue;

                var plan = job.Plan;
                var hasSubMat = false;

                try
                {
                    while (job.NextTopoIndex < plan.Count && spawnBudget > 0)
                    {
                        var origIdx = plan.TopologicalOrder[job.NextTopoIndex++];
                        var ep = plan.Entities[origIdx];

                        inits.Clear();
                        for (var j = 0; j < ep.Now.Count; j++)
                        {
                            var item = ep.Now[j];
                            var comp = item.Component;
                            if (comp.IsObject) inits.Add(comp.Init(item.ObjectValue));
                            else if (comp.IsTag) inits.Add(comp.Init());
                            else inits.Add(comp.Init(SceneCodec.MaterializeRecord(world, comp.Schema, item.Decoded!, $"entities[{origIdx}].components.{comp.Id}", null)));
                        }

                        var entity = world.Spawn(inits.Count == 0 ? [] : [.. inits]);
                        job.Spawned[origIdx] = entity;

                        var parentEntity = ep.ParentIndex < 0 ? c.Entity : job.Spawned[ep.ParentIndex];
                        world.Insert(entity, CoreComponents.ChildOf.Init(("parent", parentEntity)));
                        ledger.Set(entity, new SceneMemberRecord(c.Entity, job.RootOwner, job.RelPrefix + ep.LocalId, ep.LocalId));

                        // Parent is already placed in topological order and entity has no children yet -> O(1) GlobalTransform update.
                        if (world.TryLocate(entity, out var entArch, out _, out _) &&
                            entArch.TransformSlot >= 0 && entArch.GlobalTransformSlot >= 0)
                        {
                            if (ep.ParentIndex < 0)
                            {
                                if (!hasSubMat)
                                {
                                    ReadEntityMatrixInto(world, c.Entity, subMat);
                                    hasSubMat = true;
                                }
                                TransformMath.PlaceSubtree(entity, nodesQuery, world, subMat);
                            }
                            else
                            {
                                var pLoc = new RowLocation();
                                var parentMat = nodesQuery.Locate(parentEntity, ref pLoc) &&
                                    pLoc.Chunk is not null &&
                                    pLoc.Chunk.Archetype.GlobalTransformSlot >= 0
                                    ? pLoc.Chunk.GetColumn(pLoc.Chunk.Archetype.GlobalTransformSlot).Floats.Slice(pLoc.Row * 12, 12)
                                    : ReadOnlySpan<float>.Empty;
                                TransformMath.PlaceSubtree(entity, nodesQuery, world, parentMat);
                            }
                            anyTransformPlaced = true;
                        }

                        spawnBudget--;
                    }

                    t.SpawnedEntities = (uint)job.NextTopoIndex;

                    if (job.NextTopoIndex >= plan.Count)
                    {
                        // Apply all non-ChildOf cross-entity Later components now that every entity in the plan exists.
                        for (var origIdx = 0; origIdx < plan.Count; origIdx++)
                        {
                            var ep = plan.Entities[origIdx];
                            for (var j = 0; j < ep.Later.Count; j++)
                            {
                                var item = ep.Later[j];
                                if (ReferenceEquals(item.Component, CoreComponents.ChildOf)) continue;
                                var mat = SceneCodec.MaterializeRecord(world, item.Component.Schema, item.Decoded, $"entities[{origIdx}].components.{item.Component.Id}", job.Spawned);
                                world.Insert(job.Spawned[origIdx], item.Component, mat);
                            }
                        }

                        for (var origIdx = 0; origIdx < plan.Count; origIdx++)
                        {
                            if (world.TryLocate(job.Spawned[origIdx], out var sArch, out _, out _) &&
                                (sArch.Has(SceneComponents.SceneInstance) || sArch.Has(WorldStreamingComponents.SubScene)))
                            {
                                needRedraw = true;
                                break;
                            }
                        }

                        t.SpawnJob = null;
                        t.State = "loaded";
                    }
                }
                catch (Exception ex)
                {
                    t.SpawnJob = null;
                    if (world.Alive(c.Entity)) DespawnSubtreeLeafFirstImmediate(world, c.Entity);
                    t.SpawnedEntities = 0u;
                    t.State = "failed";
                    t.Error = ex.Message;
                    ctx.Logger.Error($"Sub-Scene {c.Entity} failed during staged spawn: {ex.Message}");
                }
            }

            if (anyTransformPlaced)
                world.BumpStamp(CoreComponents.GlobalTransform);

            // 8. Sync derived SubSceneState & request redraw while active staged jobs exist.
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.State is "spawning" or "unloading" ||
                    (t.State == "loading" && t.SceneHandle != 0u && assets.GetState(new AssetHandle(t.SceneHandle)) == AssetState.Ready))
                {
                    needRedraw = true;
                }
                SyncSubSceneState(world, c.Entity, t);
            }

            if (needRedraw)
                world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
        });

    private static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    private static JsonArray Vec3Json(Vector3 v) => new()
    {
        (JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(v.X)),
        (JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(v.Y)),
        (JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(v.Z)),
    };

    public static InspectionMethodDefinition StreamingStatusMethod { get; } = InspectionMethodDefinition.DefineSync(
        "scene.streaming_status",
        "Reports World Streaming configuration, active Streaming Sources (or primary Camera fallback), per-SubScene state, and state counts.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
            }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var assets = AssetStore.Of(world);
            var runtime = world.GetObjectResource<WorldStreamingRuntime>(WorldStreamingResources.Runtime);
            var (enabled, maxLoads, maxSpawn, maxDespawn, editModeStream) = ReadConfig(world);

            var sources = new List<WorldStreamingRuntime.SourceSnapshot>();
            GatherSources(world, sources);
            var sourcesArr = new JsonArray();
            for (var i = 0; i < sources.Count; i++)
            {
                var s = sources[i];
                var sObj = new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(s.Entity),
                    ["position"] = Vec3Json(s.Position),
                    ["enabled"] = true,
                    ["weight"] = ValueCodec.ShortestF32(s.Weight),
                    ["radiusScale"] = ValueCodec.ShortestF32(s.RadiusScale),
                    ["channelMask"] = s.ChannelMask,
                    ["fallbackCamera"] = s.FallbackCamera,
                };
                if (ValueCodec.SceneIdOf(world, s.Entity) is { } sSid) sObj["sceneId"] = sSid;
                sourcesArr.Add((JsonNode?)sObj);
            }

            List<Entity> subEntities;
            if (p.TryGetPropertyValue("entity", out var entNode) && entNode is not null)
            {
                var target = ValueCodec.ResolveEntity(world, entNode, "entity");
                if (world.Get(target, WorldStreamingComponents.SubScene) is null)
                    throw IcicleError.InvalidParams("entity", "Entity does not have an icicle.SubScene Component");
                subEntities = [target];
            }
            else
            {
                subEntities = [.. VolumeMath.SortedEntitiesWith(world, WorldStreamingComponents.SubScene)];
            }

            var subArr = new JsonArray();
            int cUnloaded = 0, cLoading = 0, cSpawning = 0, cLoaded = 0, cUnloading = 0, cFailed = 0;

            for (var i = 0; i < subEntities.Count; i++)
            {
                var e = subEntities[i];
                var subRec = world.Get(e, WorldStreamingComponents.SubScene);
                if (subRec is null) continue;
                var stateRec = world.Get(e, WorldStreamingComponents.SubSceneState);
                TrackedSubScene? tracked = null;
                runtime?.Tracked.TryGetValue(e, out tracked);

                var state = stateRec is not null ? (string)stateRec["state"]! : (tracked?.State ?? "unloaded");
                var sceneHandle = stateRec is not null ? (uint)stateRec["sceneHandle"]! : (tracked?.SceneHandle ?? 0u);
                var spawned = stateRec is not null ? (uint)stateRec["spawnedEntities"]! : (tracked?.SpawnedEntities ?? 0u);
                var total = stateRec is not null ? (uint)stateRec["totalEntities"]! : (tracked?.TotalEntities ?? 0u);
                var dist = tracked is not null
                    ? tracked.LastDistance
                    : (stateRec is not null ? (float)stateRec["distance"]! : double.PositiveInfinity);

                switch (state)
                {
                    case "unloaded": cUnloaded++; break;
                    case "loading": cLoading++; break;
                    case "spawning": cSpawning++; break;
                    case "loaded": cLoaded++; break;
                    case "unloading": cUnloading++; break;
                    case "failed": cFailed++; break;
                }

                var rawScene = (string)subRec["scene"]!;
                var canonScene = assets is not null ? CanonicalizeRef(assets, rawScene) : rawScene;

                var item = new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(e),
                    ["scene"] = canonScene,
                    ["state"] = state,
                    ["sceneHandle"] = sceneHandle,
                    ["spawnedEntities"] = spawned,
                    ["totalEntities"] = total,
                    ["distance"] = double.IsFinite(dist) ? JsonValue.Create(ValueCodec.ShortestF32((float)dist)) : null,
                    ["loadRadius"] = ValueCodec.ShortestF32((float)subRec["loadRadius"]!),
                    ["unloadRadius"] = ValueCodec.ShortestF32((float)subRec["unloadRadius"]!),
                    ["priority"] = (int)subRec["priority"]!,
                    ["pin"] = (bool)subRec["pin"]!,
                    ["cascadeRelease"] = (bool)subRec["cascadeRelease"]!,
                };
                if (ValueCodec.SceneIdOf(world, e) is { } eSid) item["sceneId"] = eSid;
                if (tracked?.Error is { Length: > 0 } err) item["error"] = err;
                subArr.Add((JsonNode?)item);
            }

            return new JsonObject
            {
                ["config"] = new JsonObject
                {
                    ["enabled"] = enabled,
                    ["maxConcurrentLoads"] = maxLoads,
                    ["maxSpawnEntitiesPerStep"] = maxSpawn,
                    ["maxDespawnEntitiesPerStep"] = maxDespawn,
                    ["editModeStream"] = editModeStream,
                },
                ["sources"] = sourcesArr,
                ["subScenes"] = subArr,
                ["counts"] = new JsonObject
                {
                    ["total"] = subArr.Count,
                    ["unloaded"] = cUnloaded,
                    ["loading"] = cLoading,
                    ["spawning"] = cSpawning,
                    ["loaded"] = cLoaded,
                    ["unloading"] = cUnloading,
                    ["failed"] = cFailed,
                },
            };
        });

    public static InspectionMethodDefinition StreamingPinMethod { get; } = InspectionMethodDefinition.DefineSync(
        "scene.streaming_pin",
        "Pins or unpins an icicle.SubScene Entity via world.apply and returns reversible inverse ops and cursor.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["pin"] = JsonSchemaValidator.BoolSchema(),
            },
            required: ["entity", "pin"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var e = ValueCodec.ResolveEntity(world, p["entity"], "entity");
            if (world.Get(e, WorldStreamingComponents.SubScene) is null)
                throw IcicleError.InvalidParams("entity", "Entity does not have an icicle.SubScene Component");
            var pin = p["pin"]!.GetValue<bool>();

            var op = new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = ValueCodec.EncodeEntityId(e),
                ["components"] = new JsonObject
                {
                    [WorldStreamingComponents.SubScene.Id] = new JsonObject { ["pin"] = pin },
                },
            };
            var applied = CoreInspectionMethods.ApplyWorldOps(world, new JsonArray((JsonNode?)op));
            world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();

            var stateRec = world.Get(e, WorldStreamingComponents.SubSceneState);
            var state = stateRec is not null ? (string)stateRec["state"]! : "unloaded";
            return new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(e),
                ["pin"] = pin,
                ["state"] = state,
                ["inverse"] = applied["inverse"]!.DeepClone(),
                ["cursor"] = applied["cursor"]!.DeepClone(),
            };
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.worldStreaming",
        requires: [TransformPlugin.Instance, VolumePlugin.Instance],
        register:
        [
            WorldStreamingComponents.SubScene,
            WorldStreamingComponents.SubSceneState,
            WorldStreamingComponents.StreamingSource,
            WorldStreamingResources.Config,
            WorldStreamingResources.Runtime,
            UpdateSystem,
            StreamingStatusMethod,
            StreamingPinMethod,
        ],
        startSync: static (ctx, _) => ctx.World.InsertObjectResource(WorldStreamingResources.Runtime, new WorldStreamingRuntime()));
}
