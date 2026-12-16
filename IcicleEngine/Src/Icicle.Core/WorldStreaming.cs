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

internal sealed class StagedDespawnJob(List<Entity> leafFirstEntities)
{
    /// <summary>Entities collected in BFS order; popped from the tail so deepest leaves despawn first.</summary>
    public List<Entity> BfsEntities { get; } = leafFirstEntities;
    public int RemainingIndex { get; set; } = leafFirstEntities.Count - 1;
}

/// <summary>Where a Sub-Scene is in World Streaming; <see cref="SubSceneLifecycle.WireName"/> gives its <c>icicle.SubSceneState</c> string.</summary>
internal enum SubScenePhase
{
    Unloaded,
    Loading,
    Spawning,
    Loaded,
    Unloading,
    Failed,
}

/// <summary>
/// One Sub-Scene's streaming lifecycle. The phase changes only through the named transitions, and each transition sets
/// every field that goes with its new phase; a transition called from any other phase throws. Outside World Streaming a
/// Sub-Scene matters only while <see cref="IsActive"/>, through the Scene handles it holds.
/// </summary>
internal sealed class SubSceneLifecycle
{
    public SubScenePhase Phase { get; private set; }
    public string CanonicalSceneRef { get; private set; } = string.Empty;
    public uint SceneHandle { get; private set; }
    public bool CascadeRelease { get; private set; } = true;
    /// <summary>The Scene was unloaded for a hot reload and loads again once unloaded, without being released.</summary>
    public bool PendingReload { get; private set; }
    public IReadOnlySet<uint>? VariantChainHandles { get; private set; }
    public SceneSpawn.Job? SpawnJob { get; private set; }
    public StagedDespawnJob? DespawnJob { get; private set; }
    /// <summary>Entities spawned so far while spawning or loaded, or left to despawn while unloading.</summary>
    public uint SpawnedEntities { get; private set; }
    public uint TotalEntities { get; private set; }
    public string? Error { get; private set; }
    public double LastDistance { get; set; } = double.PositiveInfinity;

    public bool HasSyncedState { get; set; }
    public SubScenePhase SyncedPhase { get; set; }
    public uint SyncedHandle { get; set; }
    public uint SyncedSpawned { get; set; }
    public uint SyncedTotal { get; set; }
    public float SyncedDistance { get; set; } = float.NaN;

    /// <summary>Loading, spawning, loaded or unloading: the Sub-Scene holds its Scene and is the Scene of the Entities under it.</summary>
    public bool IsActive => Phase is SubScenePhase.Loading or SubScenePhase.Spawning or SubScenePhase.Loaded or SubScenePhase.Unloading;

    /// <summary>The Scene handles an active Sub-Scene keeps resident: its Scene, then the Scene Variant chain it resolved.</summary>
    public IEnumerable<uint> HeldHandles
    {
        get
        {
            if (!IsActive) yield break;
            if (SceneHandle != 0u) yield return SceneHandle;
            if (VariantChainHandles is null) yield break;
            foreach (var h in VariantChainHandles)
            {
                if (h != 0u && h != SceneHandle) yield return h;
            }
        }
    }

    public bool Holds(uint handle) => handle != 0u && IsActive && HeldHandles.Contains(handle);

    /// <summary>The Scene handle to cascade-release if the Sub-Scene ended now, or 0: none while a reload keeps it or cascadeRelease is off.</summary>
    public uint ReleaseHandle => !PendingReload && CascadeRelease ? SceneHandle : 0u;

    public static string WireName(SubScenePhase phase) => phase switch
    {
        SubScenePhase.Unloaded => "unloaded",
        SubScenePhase.Loading => "loading",
        SubScenePhase.Spawning => "spawning",
        SubScenePhase.Loaded => "loaded",
        SubScenePhase.Unloading => "unloading",
        SubScenePhase.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(phase)),
    };

    /// <summary>unloaded → loading: records the request for <paramref name="sceneRef"/>, whose asset is <paramref name="handle"/>.</summary>
    public void BeginLoad(string sceneRef, uint handle, bool cascadeRelease)
    {
        if (Phase != SubScenePhase.Unloaded) throw Refused(nameof(BeginLoad));
        Phase = SubScenePhase.Loading;
        CanonicalSceneRef = sceneRef;
        SceneHandle = handle;
        CascadeRelease = cascadeRelease;
        PendingReload = false;
        VariantChainHandles = null;
        Error = null;
        SpawnedEntities = 0u;
        TotalEntities = 0u;
    }

    /// <summary>loading → spawning: <paramref name="job"/> spawns the resolved Scene within the per-Step budget.</summary>
    public void Promote(SceneSpawn.Job job, IReadOnlySet<uint>? variantChain, int totalEntities)
    {
        if (Phase != SubScenePhase.Loading) throw Refused(nameof(Promote));
        Phase = SubScenePhase.Spawning;
        SpawnJob = job;
        VariantChainHandles = variantChain;
        SpawnedEntities = 0u;
        TotalEntities = (uint)totalEntities;
        Error = null;
    }

    /// <summary>spawning → loaded once every Entity exists.</summary>
    public void CompleteSpawn()
    {
        if (Phase != SubScenePhase.Spawning) throw Refused(nameof(CompleteSpawn));
        Phase = SubScenePhase.Loaded;
        SpawnJob = null;
    }

    /// <summary>
    /// loading, spawning, loaded or unloading → unloading: despawns <paramref name="subtree"/> leaf-first within the per-Step
    /// budget; from unloading it goes on with Entities that appeared meanwhile. <paramref name="reload"/> keeps the Scene for a
    /// hot reload. With nothing to despawn it is <see cref="Reset"/> at once and returns the Scene handle to cascade-release.
    /// </summary>
    public uint BeginUnload(List<Entity> subtree, bool reload)
    {
        if (Phase is not (SubScenePhase.Loading or SubScenePhase.Spawning or SubScenePhase.Loaded or SubScenePhase.Unloading))
            throw Refused(nameof(BeginUnload));
        if (subtree.Count == 0) return Reset(reload);
        Phase = SubScenePhase.Unloading;
        PendingReload = reload;
        SpawnJob = null;
        DespawnJob = new StagedDespawnJob(subtree);
        SpawnedEntities = (uint)subtree.Count;
        return 0u;
    }

    /// <summary>unloading → loading: the Scene is still Ready, so the despawned Sub-Scene spawns it again without a release.</summary>
    public void CancelUnload()
    {
        if (Phase != SubScenePhase.Unloading) throw Refused(nameof(CancelUnload));
        Phase = SubScenePhase.Loading;
        DespawnJob = null;
        SpawnedEntities = 0u;
        TotalEntities = 0u;
    }

    /// <summary>
    /// Any phase → unloaded, holding nothing. <paramref name="reload"/> keeps the Scene for a hot reload, so it loads again
    /// next; otherwise returns the Scene handle to cascade-release (see <see cref="ReleaseHandle"/>).
    /// </summary>
    public uint Reset(bool reload)
    {
        PendingReload = reload;
        var release = ReleaseHandle;
        Phase = SubScenePhase.Unloaded;
        CanonicalSceneRef = string.Empty;
        SceneHandle = 0u;
        VariantChainHandles = null;
        SpawnJob = null;
        DespawnJob = null;
        SpawnedEntities = 0u;
        TotalEntities = 0u;
        Error = null;
        return release;
    }

    /// <summary>loading or spawning → failed with <paramref name="error"/>; the Scene handle stays until <see cref="Reset"/> releases it.</summary>
    public void Fail(string error)
    {
        if (Phase is not (SubScenePhase.Loading or SubScenePhase.Spawning)) throw Refused(nameof(Fail));
        Phase = SubScenePhase.Failed;
        SpawnJob = null;
        SpawnedEntities = 0u;
        Error = error;
    }

    /// <summary>unloaded → failed: requesting <paramref name="sceneRef"/> failed with <paramref name="error"/>, so no Scene is held.</summary>
    public void FailRequest(string sceneRef, bool cascadeRelease, string error)
    {
        if (Phase != SubScenePhase.Unloaded) throw Refused(nameof(FailRequest));
        BeginLoad(sceneRef, 0u, cascadeRelease);
        Fail(error);
    }

    /// <summary>While spawning or unloading: <paramref name="entities"/> spawned so far, or left to despawn.</summary>
    public void Progress(uint entities)
    {
        if (Phase is not (SubScenePhase.Spawning or SubScenePhase.Unloading)) throw Refused(nameof(Progress));
        SpawnedEntities = entities;
    }

    /// <summary>A pending hot reload is abandoned, so an unload in flight now releases the Scene like any other.</summary>
    public void DropReload() => PendingReload = false;

    private InvalidOperationException Refused(string transition) =>
        new($"A Sub-Scene cannot {transition} while {WireName(Phase)}.");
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
        SubSceneLifecycle Tracked);

    internal Dictionary<Entity, SubSceneLifecycle> Tracked { get; } = [];
    internal List<SourceSnapshot> SourcesScratch { get; } = [];
    internal List<SubSceneCandidate> CandidatesScratch { get; } = [];
    internal List<Entity> StaleKeysScratch { get; } = [];
    internal List<uint> PendingReleasesScratch { get; } = [];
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
                if (world.Alive(otherEnt) && other.Holds(handle))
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

    private static void SyncSubSceneState(World world, Entity e, SubSceneLifecycle tracked)
    {
        var podDist = FiniteDistanceForPod(tracked.LastDistance);
        var hasComp = world.TryLocate(e, out var arch, out _, out _) && arch.Has(WorldStreamingComponents.SubSceneState);
        if (hasComp && tracked.HasSyncedState &&
            tracked.SyncedPhase == tracked.Phase &&
            tracked.SyncedHandle == tracked.SceneHandle &&
            tracked.SyncedSpawned == tracked.SpawnedEntities &&
            tracked.SyncedTotal == tracked.TotalEntities &&
            tracked.SyncedDistance == podDist)
        {
            return;
        }
        world.Insert(e, WorldStreamingComponents.SubSceneState.Init(
            ("state", SubSceneLifecycle.WireName(tracked.Phase)),
            ("sceneHandle", tracked.SceneHandle),
            ("spawnedEntities", tracked.SpawnedEntities),
            ("totalEntities", tracked.TotalEntities),
            ("distance", podDist)));
        tracked.HasSyncedState = true;
        tracked.SyncedPhase = tracked.Phase;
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

            var renewed = SceneSpawn.Renewed(assets, ctx.MessagesReader("events").Read());

            // 1. Clean up jobs & tracked records for despawned or component-removed SubScene entities.
            if (runtime.Tracked.Count > 0)
            {
                var stale = runtime.StaleKeysScratch;
                var releases = runtime.PendingReleasesScratch;
                stale.Clear();
                releases.Clear();

                foreach (var (e, tracked) in runtime.Tracked)
                {
                    if (world.Alive(e))
                    {
                        if (world.TryLocate(e, out var arch, out _, out _) && arch.Has(WorldStreamingComponents.SubScene)) continue;
                        DespawnSubtreeLeafFirstImmediate(world, e);
                        if (world.TryLocate(e, out var a2, out _, out _) && a2.Has(WorldStreamingComponents.SubSceneState))
                            world.Remove(e, WorldStreamingComponents.SubSceneState);
                    }
                    stale.Add(e);
                    releases.Add(tracked.ReleaseHandle);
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
                            tracked = new SubSceneLifecycle();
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
                var sr = (t.Phase is SubScenePhase.Loaded or SubScenePhase.Spawning) &&
                    t.SceneHandle != 0u && renewed is not null && renewed.Contains(t.SceneHandle);
                if (t.Phase == SubScenePhase.Unloading ||
                    ((t.Phase is SubScenePhase.Loaded or SubScenePhase.Spawning or SubScenePhase.Loading) && (c.WantsUnload || sc)) ||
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
                // The Sub-Scene no longer wants its current Scene: out of range, or its scene ref changed or was cleared.
                var abandon = c.WantsUnload || sceneChanged || string.IsNullOrEmpty(c.CanonicalSceneRef);
                var reload = sceneReloaded && !abandon;

                if (t.PendingReload && abandon) t.DropReload();

                // Cancel unload smoothly if source re-entered <= loadRadius for the same scene (not during a budgeted hot-reload unload).
                if (t.Phase == SubScenePhase.Unloading && c.WantsLoad && !sceneChanged && !t.PendingReload)
                {
                    DespawnSubtreeLeafFirstImmediate(world, c.Entity);
                    if (t.SceneHandle != 0u && assets.GetState(new AssetHandle(t.SceneHandle)) == AssetState.Ready)
                        t.CancelUnload(); // Phase 5 respawns the still-Ready Scene without releasing it.
                    else
                        phase4Releases.Add(t.Reset(reload: false)); // Finish the unload now; a re-request in Phase 6 revokes the release.
                    continue;
                }

                // Clear failed state when moving out of range, changing scene ref, or hot-reloading the failed scene so retry is clean.
                if (t.Phase == SubScenePhase.Failed && (abandon || sceneReloaded))
                {
                    phase4Releases.Add(t.Reset(reload));
                    continue;
                }

                if (((t.Phase is SubScenePhase.Loaded or SubScenePhase.Spawning or SubScenePhase.Loading) && abandon) ||
                    ((t.Phase is SubScenePhase.Loaded or SubScenePhase.Spawning) && sceneReloaded))
                {
                    phase4Releases.Add(t.BeginUnload(CollectSubtreeBfs(world, c.Entity), reload));
                }
            }

            var despawnBudget = (int)maxDespawnPerStep;
            for (var i = 0; i < candidates.Count && despawnBudget > 0; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.Phase != SubScenePhase.Unloading || t.DespawnJob is not { } job) continue;

                while (despawnBudget > 0 && job.RemainingIndex >= 0)
                {
                    var doomed = job.BfsEntities[job.RemainingIndex--];
                    if (!world.Alive(doomed)) continue;
                    world.Despawn(doomed);
                    despawnBudget--;
                }

                // Re-check in case external gameplay spawned extra children during unload.
                if (job.RemainingIndex < 0)
                    phase4Releases.Add(t.BeginUnload(CollectSubtreeBfs(world, c.Entity), t.PendingReload));
                else
                    t.Progress((uint)(job.RemainingIndex + 1));
            }

            // Reclaim tracked records & assets for any nested SubScenes despawned by an unloading ancestor in Phase 4.
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (world.Alive(c.Entity)) continue;
                if (runtime.Tracked.Remove(c.Entity)) phase4Releases.Add(c.Tracked.ReleaseHandle);
            }

            TrySafeCascadeReleaseBatch(world, assets, runtime, phase4Releases);

            // 5. Promote ready loads (loading -> spawning) so freed load slots are immediately available for Phase 6.
            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.Phase != SubScenePhase.Loading) continue;
                var handle = t.SceneHandle;
                var info = handle != 0u ? assets.GetInfo(handle) : null;
                if (info is null)
                {
                    t.Fail($"Scene handle {handle} is unknown.");
                    continue;
                }
                if (info.State == AssetState.Failed)
                {
                    t.Fail($"Scene {info.Ref} failed: {info.Error}");
                    ctx.Logger.Error($"Sub-Scene {c.Entity} failed to load {info.Ref}: {info.Error}");
                    continue;
                }
                if (info.State == AssetState.Released)
                {
                    t.Reset(reload: false); // Already released: nothing left to release.
                    continue;
                }
                if (info.State != AssetState.Ready) continue;

                try
                {
                    var resolved = SceneSpawn.Resolve(world, handle, null, c.Entity);
                    if (resolved.Status == SceneSpawnStatus.NotReady) continue;
                    if (resolved.Status == SceneSpawnStatus.InsideSameScene)
                        throw new SceneError("scene", $"Sub-Scene {c.Entity} cannot spawn {info.Ref}: it is inside an ancestor of the same Scene");
                    if (resolved.Status == SceneSpawnStatus.AncestorInVariantChain)
                        throw new SceneError("base", $"Sub-Scene {c.Entity} cannot spawn {info.Ref}: its Variant chain contains an ancestor Scene");

                    t.Promote(new SceneSpawn.Job(world, resolved.Plan!), resolved.VariantChain, resolved.Plan!.Count);
                }
                catch (Exception ex)
                {
                    t.Fail(ex.Message);
                    ctx.Logger.Error($"Sub-Scene {c.Entity} cannot spawn {info.Ref}: {ex.Message}");
                }
            }

            // 6. Start concurrent async loads (unloaded -> loading) up to maxConcurrentLoads in deterministic priority order.
            var inFlightLoads = 0u;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (world.Alive(candidates[i].Entity) && candidates[i].Tracked.Phase == SubScenePhase.Loading) inFlightLoads++;
            }

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                var shouldLoad = c.WantsLoad || (t.PendingReload && !c.WantsUnload);
                if (t.Phase != SubScenePhase.Unloaded || !shouldLoad || string.IsNullOrEmpty(c.CanonicalSceneRef))
                    continue;
                if (inFlightLoads >= maxConcurrentLoads) break;

                try
                {
                    // A Scene already loaded inside an ancestor of the same Scene fails without another load request.
                    var existingHandle = assets.Lookup(c.CanonicalSceneRef);
                    var inside = existingHandle.HasValue && SceneSpawn.IsInsideSameScene(world, c.Entity, existingHandle.Value);
                    var handle = inside ? existingHandle.GetValueOrDefault() : assets.Load(c.CanonicalSceneRef);
                    inside = inside || SceneSpawn.IsInsideSameScene(world, c.Entity, handle);
                    t.BeginLoad(c.CanonicalSceneRef, handle, c.CascadeRelease);
                    if (inside)
                    {
                        t.Fail($"Sub-Scene {c.Entity} cannot load {c.CanonicalSceneRef}: it is inside an ancestor of the same Scene.");
                        ctx.Logger.Error(t.Error!);
                        continue;
                    }
                    inFlightLoads++;
                }
                catch (Exception ex)
                {
                    t.FailRequest(c.CanonicalSceneRef, c.CascadeRelease, ex.Message);
                    ctx.Logger.Error($"Sub-Scene {c.Entity} failed to request {c.CanonicalSceneRef}: {ex.Message}");
                }
            }

            // 7. Budgeted Staged Spawn (parent-before-child + immediate ChildOf + PlaceSubtree + cross-entity EntityRefs at completion).
            var spawnBudget = (int)maxSpawnPerStep;
            var nodesQuery = ctx.Query("nodes");
            var anyTransformPlaced = false;
            var needRedraw = false;
            Span<float> subMat = stackalloc float[12];

            for (var i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!world.Alive(c.Entity)) continue;
                var t = c.Tracked;
                if (t.Phase != SubScenePhase.Spawning || t.SpawnJob is not { } job) continue;

                var hasSubMat = false;

                try
                {
                    while (spawnBudget > 0 && job.SpawnNext(world, out var entity, out var parentEntity))
                    {
                        // Parent is already placed in topological order and entity has no children yet -> O(1) GlobalTransform update.
                        if (world.TryLocate(entity, out var entArch, out _, out _) &&
                            entArch.TransformSlot >= 0 && entArch.GlobalTransformSlot >= 0)
                        {
                            if (parentEntity == c.Entity)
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

                    t.Progress((uint)job.SpawnedCount);
                    if (job.Finish(world)) t.CompleteSpawn();
                }
                catch (Exception ex)
                {
                    if (world.Alive(c.Entity)) DespawnSubtreeLeafFirstImmediate(world, c.Entity);
                    t.Fail(ex.Message);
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
                if (t.Phase is SubScenePhase.Spawning or SubScenePhase.Unloading ||
                    (t.Phase == SubScenePhase.Loading && t.SceneHandle != 0u && assets.GetState(new AssetHandle(t.SceneHandle)) == AssetState.Ready))
                {
                    needRedraw = true;
                }
                SyncSubSceneState(world, c.Entity, t);
            }

            if (needRedraw)
                world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
        });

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
                ["entity"] = ValueCodec.EntityRefSchema,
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
                SubSceneLifecycle? tracked = null;
                runtime?.Tracked.TryGetValue(e, out tracked);

                var state = stateRec is not null ? (string)stateRec["state"]! : SubSceneLifecycle.WireName(tracked?.Phase ?? SubScenePhase.Unloaded);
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
                ["entity"] = ValueCodec.EntityRefSchema,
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
            var applied = WorldOpBatch.Apply(world, new JsonArray((JsonNode?)op));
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
