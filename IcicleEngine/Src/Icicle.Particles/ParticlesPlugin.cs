using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.ForwardPlus;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Particles;

internal sealed class TrackedParticleSystem(
    uint effectHandle,
    int effectGeneration,
    string effectRef,
    uint resetNonce,
    List<ParticleEmitterHandle> emitterHandles,
    List<int> emitterCapacities,
    List<int> spawnedLastStep,
    List<int> extraSeqOffsets)
{
    public uint EffectHandle = effectHandle;
    public int EffectGeneration = effectGeneration;
    public string EffectRef = effectRef;
    public uint ResetNonce = resetNonce;
    public readonly List<ParticleEmitterHandle> EmitterHandles = emitterHandles;
    public readonly List<int> EmitterCapacities = emitterCapacities;
    public readonly List<int> SpawnedLastStep = spawnedLastStep;
    public readonly List<int> ExtraSeqOffsets = extraSeqOffsets;
    public float LastTime;
}

/// <summary>Render-side Edit Mode preview playback state (never mutates ECS World or World Hash).</summary>
public sealed class VfxPreviewState
{
    public bool Active { get; set; }
    public Entity? Entity { get; set; }
    public double Time { get; set; }
    public double LastSimulatedTime { get; set; }
    public bool Playing { get; set; }
    public bool PendingReset { get; set; }
}

/// <summary>Render-side GPU particle runtime owned by the active <see cref="GpuSession"/>.</summary>
public sealed class ParticleRuntime : IDisposable, IResource<ParticleRuntime>
{
    static ResourceDefinition<ParticleRuntime> IResource<ParticleRuntime>.Definition => Resource;

    public static ResourceDefinition<ParticleRuntime> Resource { get; } =
        ResourceDefinition.DefineObject<ParticleRuntime>("icicle.ParticleRuntime", state: false);

    public ParticleSimulator Simulator { get; }
    public ParticleRenderer Renderer { get; }
    public IReadOnlyList<IRenderFeature> Features { get; }
    internal Dictionary<Entity, TrackedParticleSystem> Tracked { get; } = [];
    internal Dictionary<Entity, string> Refused { get; } = [];
    public VfxPreviewState Preview { get; }
    public int SpawnedLastStep { get; internal set; }
    public int ForceFieldCount { get; internal set; }
    internal int ForceFieldsLeftOut { get; set; }

    public ParticleRuntime(ParticleSimulator simulator, ParticleRenderer renderer, VfxPreviewState? previousPreview = null)
    {
        Simulator = simulator;
        Renderer = renderer;
        Features = [simulator.Feature, renderer.RenderFeature, renderer.Render2dFeature];
        Preview = previousPreview is not null
            ? new VfxPreviewState
            {
                Active = previousPreview.Active,
                Entity = previousPreview.Entity,
                Time = previousPreview.Time,
                LastSimulatedTime = 0,
                Playing = previousPreview.Playing,
                PendingReset = previousPreview.Active,
            }
            : new VfxPreviewState();
    }

    public Task ReadyAsync() => Task.WhenAll(Simulator.ReadyAsync(), Renderer.ReadyAsync());

    public void Dispose()
    {
        Renderer.Dispose();
        Simulator.Dispose();
    }
}

/// <summary>
/// Full GPU Particle &amp; VFX Plugin: registers GPU compute simulation, bitonic sort, 3D/2D render features
/// (attached dynamically to <c>icicle.forwardPlus</c>, <c>icicle.visibilityBuffer</c>, and <c>icicle.2d</c>),
/// 4 perf counters, and <c>particles.stats</c>, <c>particles.preview</c>, and <c>particles.burst</c> methods.
/// </summary>
public static class ParticlePlugin
{
    private const int MaxClusterVertices = 384;

    public static ComponentDefinition ParticleSystem => ParticleEcsPlugin.ParticleSystem;
    public static ComponentDefinition ParticleForceField => ParticleEcsPlugin.ParticleForceField;
    public static ResourceDefinition RuntimeResource => ParticleRuntime.Resource;

    private static uint Fnv1a32(string text)
    {
        uint h = 0x811c9dc5u;
        for (var i = 0; i < text.Length; i++)
            h = unchecked((h ^ text[i]) * 0x01000193u);
        return h == 0u ? 1u : h;
    }

    private static uint ResolveSeed(World world, Entity entity, uint configuredSeed)
    {
        if (configuredSeed != 0u) return configuredSeed;
        var sid = world.GetObject<string>(entity, CoreComponents.SceneId);
        if (!string.IsNullOrEmpty(sid)) return Fnv1a32(sid);
        var h = unchecked(((uint)entity.Raw + 1u) * 2654435761u);
        return h == 0u ? 1u : h;
    }

    private static void ReleaseTracked(ParticleSimulator sim, TrackedParticleSystem entry)
    {
        foreach (var h in entry.EmitterHandles) sim.Free(h);
        entry.EmitterHandles.Clear();
        entry.EmitterCapacities.Clear();
        entry.SpawnedLastStep.Clear();
        entry.ExtraSeqOffsets.Clear();
    }

    private static TrackedParticleSystem AllocateForEffect(
        ParticleSimulator sim,
        VfxEffect effect,
        uint effectHandle,
        int effectGeneration,
        string effectRef,
        uint resetNonce)
    {
        var handles = new List<ParticleEmitterHandle>(effect.Emitters.Count);
        var caps = new List<int>(effect.Emitters.Count);
        var spawned = new List<int>(effect.Emitters.Count);
        var extraSeq = new List<int>(effect.Emitters.Count);
        foreach (var em in effect.Emitters)
        {
            try
            {
                handles.Add(sim.Allocate(em.Capacity));
            }
            catch
            {
                foreach (var h in handles) sim.Free(h);
                throw;
            }
            caps.Add(em.Capacity);
            spawned.Add(0);
            extraSeq.Add(0);
        }
        return new TrackedParticleSystem(effectHandle, effectGeneration, effectRef, resetNonce, handles, caps, spawned, extraSeq);
    }

    private static bool SameEmitterTopology(TrackedParticleSystem entry, VfxEffect effect)
    {
        if (entry.EmitterCapacities.Count != effect.Emitters.Count) return false;
        for (var i = 0; i < effect.Emitters.Count; i++)
            if (entry.EmitterCapacities[i] != effect.Emitters[i].Capacity) return false;
        return true;
    }

    private static List<ParticleSubEmitterLink>[] BuildSubEmitterLinks(VfxEffect effect, IReadOnlyList<ParticleEmitterHandle> handles)
    {
        var bySource = new List<ParticleSubEmitterLink>[effect.Emitters.Count];
        for (var i = 0; i < bySource.Length; i++) bySource[i] = [];
        for (var i = 0; i < effect.Emitters.Count; i++)
        {
            if (effect.Emitters[i].Spawn.SubEmitter is not { } sub) continue;
            if ((uint)sub.Source >= (uint)bySource.Length) continue;
            bySource[sub.Source].Add(new ParticleSubEmitterLink(handles[i], sub.Trigger, sub.Count));
        }
        return bySource;
    }

    private static ParticleMeshBinding? ResolveMeshBinding(AssetStore? assets, AssetResidency? residency, string? meshRef)
    {
        if (string.IsNullOrEmpty(meshRef) || assets is null || residency is null) return null;
        var handle = assets.Lookup(meshRef);
        if (handle is not { } h) return null;
        var resident = residency.MeshOf(h);
        if (resident is null || resident.Mesh.Sections.Count == 0) return null;
        var firstSec = resident.Mesh.Sections[0];
        var clusterCount = firstSec.LeafClusterCount > 0 ? firstSec.LeafClusterCount : firstSec.ClusterCount;
        if (resident.Mesh.PageBase is not null && resident.Mesh.Streaming is { } streaming)
        {
            for (var idx = 1; idx < streaming.Pages.Count; idx++)
            {
                if (streaming.Pages[idx].Section == 0)
                {
                    clusterCount = streaming.Pages[idx].ClusterOffset;
                    break;
                }
            }
        }
        return new ParticleMeshBinding(
            resident.Mesh.VertexBase,
            resident.Mesh.StaticVertexBase,
            firstSec.FirstCluster,
            Math.Max(1, clusterCount));
    }

    private static uint ResolveTextureHandle(AssetStore? assets, AssetResidency? residency, string? texRef)
    {
        if (string.IsNullOrEmpty(texRef) || assets is null || residency is null) return 0u;
        var handle = assets.Lookup(texRef);
        return handle is { } h ? residency.TextureHandleOf(h) : 0u;
    }

    private static CameraView? SelectPrimary3dView(IReadOnlyList<CameraView> views)
    {
        static bool Is3d(CameraView v) =>
            v.Path.Id is ForwardPlusRenderer.PathId or VisibilityBufferRenderer.PathId;
        CameraView? fallback = null;
        foreach (var v in views)
        {
            if (!Is3d(v)) continue;
            if (v.Window == "main") return v;
            fallback ??= v;
        }
        return fallback;
    }

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.particles.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.residency.sync", "icicle.views.extract"],
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["removed"] = SystemParam.ReadMessages(LifecycleMessage.Removed(ParticleSystem)),
            ["systems"] = SystemParam.Query([QueryTerm.Read(ParticleSystem), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(VisibilityComponents.InheritedVisibility)]),
            ["fields"] = SystemParam.Query([QueryTerm.Read(ParticleForceField), QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["log"] = SystemParam.Log(),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            var runtime = world.GetObjectResource<ParticleRuntime>(RuntimeResource);
            // Particles live on the GPU alone, so those of the present stay while a past Step is shown.
            if (runtime is null || world.Shown is not null) return;
            var sim = runtime.Simulator;
            var renderer = runtime.Renderer;
            var tracked = runtime.Tracked;
            var refused = runtime.Refused;
            var preview = runtime.Preview;

            var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets);
            var residency = world.GetObjectResource<AssetResidency>(AssetResidency.Resource);
            var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
            var stepState = world.GetObjectResource<ParticleStepBuffer>(ParticleEcsPlugin.ParticleStepState);
            var elapsed = world.GetResource(CoreResources.Time).Elapsed;

            var renderViews = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            var primary3d = renderViews is not null ? SelectPrimary3dView(renderViews.Views) : null;
            sim.SetDepthHistoryCamera(primary3d is not null ? ParticleRenderer.DepthCameraFromView(primary3d) : null);

            foreach (var msg in ctx.MessagesReader("removed").Read())
            {
                if (!msg.TryGetValue("entity", out var rawEnt) || rawEnt is not Entity remEntity) continue;
                if (tracked.Remove(remEntity, out var remEntry)) ReleaseTracked(sim, remEntry);
                if (preview.Entity == remEntity)
                {
                    preview.Active = false;
                    preview.Entity = null;
                }
            }

            var cmdByEntity = new Dictionary<Entity, ParticleStepCommand>();
            if (stepState is not null)
            {
                for (var i = 0; i < stepState.Count; i++)
                {
                    var cmd = stepState.Commands[i];
                    cmdByEntity[cmd.Entity] = cmd;
                }
                stepState.Reset();
            }

            var burstsByEntity = new Dictionary<Entity, List<(object? Emitter, int Count)>>();
            if (stepState is not null)
            {
                foreach (var b in stepState.DrainBursts())
                {
                    if (!burstsByEntity.TryGetValue(b.Entity, out var list))
                    {
                        list = [];
                        burstsByEntity[b.Entity] = list;
                    }
                    list.Add((b.Emitter, b.Count));
                }
            }

            var extractedFields = new List<ParticleForceFieldInput>();
            var fieldsLeftOut = 0;
            ctx.Query("fields").ForEach((entity, row) =>
            {
                var ff = row.Read(ParticleForceField)!;
                if ((uint)ff["enabled"]! == 0u) return;
                if (extractedFields.Count >= ParticleSimulator.MaxForceFields)
                {
                    fieldsLeftOut++;
                    return;
                }
                var m = TransformMath.CurrentGlobalMatrix(world, entity, row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix"));
                var d = (float[])ff["direction"]!;
                var ext = (float[])ff["halfExtents"]!;
                var wdx = m[0] * d[0] + m[1] * d[1] + m[2] * d[2];
                var wdy = m[4] * d[0] + m[5] * d[1] + m[6] * d[2];
                var wdz = m[8] * d[0] + m[9] * d[1] + m[10] * d[2];
                extractedFields.Add(new ParticleForceFieldInput(
                    (string)ff["kind"]!,
                    (string)ff["shape"]!,
                    (m[3], m[7], m[11]),
                    (wdx, wdy, wdz),
                    (ext[0], ext[1], ext[2]),
                    (float)ff["strength"]!,
                    (float)ff["radius"]!,
                    (float)ff["falloff"]!,
                    (float)ff["frequency"]!));
            });
            sim.SetForceFields(extractedFields);
            runtime.ForceFieldCount = extractedFields.Count;
            if (fieldsLeftOut > 0 && runtime.ForceFieldsLeftOut == 0)
            {
                ctx.Logger.Warn(
                    $"{fieldsLeftOut} of {extractedFields.Count + fieldsLeftOut} force fields push no particles: " +
                    $"at most {ParticleSimulator.MaxForceFields} count at once.");
            }
            runtime.ForceFieldsLeftOut = fieldsLeftOut;

            var aliveEntities = new HashSet<Entity>();
            var draws = new List<ParticleDrawEntry>();
            var totalSpawned = 0;

            ctx.Query("systems").ForEach((entity, row) =>
            {
                aliveEntities.Add(entity);
                var sys = row.Read(ParticleSystem)!;
                var effectH = (uint)sys["effect"]!;
                var effect = effectH != 0u ? assets?.GetData(effectH) as VfxEffect : null;
                if (effect is null || effect.Emitters.Count == 0)
                {
                    if (tracked.Remove(entity, out var old)) ReleaseTracked(sim, old);
                    return;
                }

                var info = assets?.GetInfo(effectH);
                var gen = info?.Generation ?? 0;
                var effectRef = info?.Ref ?? "";
                var resetNonce = (uint)sys["resetNonce"]!;
                tracked.TryGetValue(entity, out var entry);
                var (forceReset, isNew) = (false, false);

                if (entry is not null && (entry.EffectHandle != effectH || entry.EffectGeneration != gen))
                {
                    entry.EffectHandle = effectH;
                    entry.EffectGeneration = gen;
                    entry.EffectRef = effectRef;
                    if (!SameEmitterTopology(entry, effect))
                    {
                        ReleaseTracked(sim, entry);
                        tracked.Remove(entity);
                        entry = null;
                    }
                }
                if (entry is null)
                {
                    try
                    {
                        entry = AllocateForEffect(sim, effect, effectH, gen, effectRef, resetNonce);
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        var what = $"{effectH}@{gen}";
                        if (refused.TryGetValue(entity, out var prevWhat) && prevWhat == what) return;
                        refused[entity] = what;
                        ctx.Logger.Warn($"Entity {entity.Raw} has no particles of {effectRef}: {ex.Message}");
                        return;
                    }
                    tracked[entity] = entry;
                    refused.Remove(entity);
                    forceReset = true;
                    isNew = true;
                }

                if (resetNonce != entry.ResetNonce)
                {
                    entry.ResetNonce = resetNonce;
                    entry.LastTime = 0f;
                    for (var i = 0; i < entry.ExtraSeqOffsets.Count; i++) entry.ExtraSeqOffsets[i] = 0;
                    forceReset = true;
                }

                var isPreviewTarget = preview.Active && preview.Entity == entity;
                double prevTime = (float)sys["time"]!;
                double nextTime = prevTime;
                var dt = 0f;
                var stepCount = (uint)sys["stepCount"]!;

                if (cmdByEntity.TryGetValue(entity, out var cmd))
                {
                    nextTime = cmd.NextTime;
                    // What it emitted in Steps that nobody was shown comes now, and nothing comes twice.
                    prevTime = !ctx.WentBack ? cmd.PrevTime : isNew ? Math.Max(0.0, nextTime - cmd.StepCount * (double)cmd.Dt) : Math.Min(nextTime, entry.LastTime);
                    dt = cmd.Dt;
                    stepCount = cmd.StepCount;
                    entry.LastTime = cmd.NextTime;
                }
                else if (isPreviewTarget)
                {
                    if (preview.PendingReset || preview.Time < preview.LastSimulatedTime)
                    {
                        forceReset = true;
                        preview.PendingReset = false;
                        preview.LastSimulatedTime = 0;
                    }
                    if (preview.Playing)
                    {
                        preview.Time += 1.0 / 60.0;
                        // The preview advances one frame per frame, so a playing preview asks for the next one.
                        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                    }
                    prevTime = preview.LastSimulatedTime;
                    nextTime = preview.Time;
                    dt = (float)Math.Max(0.0, nextTime - prevTime);
                    preview.LastSimulatedTime = nextTime;
                    stepCount = (uint)Math.Max(1, (int)Math.Round(nextTime * 60.0, MidpointRounding.AwayFromZero));
                }

                var baseSeed = ResolveSeed(world, entity, (uint)sys["seed"]!);
                var loopMode = (string)sys["loop"]!;
                var emissionScale = (float)sys["emissionScale"]!;
                var subLinks = BuildSubEmitterLinks(effect, entry.EmitterHandles);
                burstsByEntity.TryGetValue(entity, out var entityBursts);
                var isVisible = VisibilityComponents.Drawn(world.Get<InheritedVisibility>(entity).State, hidden, entity);
                var worldMat = TransformMath.CurrentGlobalMatrix(world, entity, row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix")).ToArray();

                for (var i = 0; i < effect.Emitters.Count; i++)
                {
                    var em = effect.Emitters[i];
                    var handle = entry.EmitterHandles[i];
                    var interval = VfxAsset.CountIntervalSpawns(em, prevTime, nextTime, loopMode, emissionScale);
                    var extraBurst = 0;
                    if (entityBursts is not null)
                    {
                        foreach (var (target, cnt) in entityBursts)
                        {
                            if (target is null ||
                                (target is int ti && ti == i) ||
                                (target is string ts && string.Equals(ts, em.Name, StringComparison.Ordinal)))
                            {
                                extraBurst += Math.Max(0, cnt);
                            }
                        }
                    }
                    var spawnCount = interval.Count + extraBurst;
                    var seqBase = interval.SpawnSeqBase + entry.ExtraSeqOffsets[i];
                    entry.ExtraSeqOffsets[i] += extraBurst;
                    entry.SpawnedLastStep[i] = spawnCount;
                    totalSpawned += spawnCount;

                    var meshBinding = em.Render.Mode == "mesh"
                        ? ResolveMeshBinding(assets, residency, em.Render.Mesh)
                        : null;
                    var texHandle = ResolveTextureHandle(assets, residency, em.Render.Texture);
                    var emitterSeed = unchecked(baseSeed ^ ((uint)(i + 1) * 0x9e3779b9u));

                    sim.SetEmitter(handle, new ParticleEmitterFrameParams
                    {
                        Emitter = em,
                        World = worldMat,
                        Seed = emitterSeed,
                        SpawnCount = spawnCount,
                        SpawnSeqBase = seqBase,
                        StepCount = stepCount,
                        Dt = dt,
                        Elapsed = isPreviewTarget ? (float)nextTime : elapsed,
                        TextureHandle = texHandle,
                        DrawVertexCount = em.Render.Mode == "mesh" ? MaxClusterVertices : 6,
                        ClusterCount = em.Render.Mode == "mesh" ? (meshBinding?.ClusterCount ?? 0) : 1,
                        Children = subLinks[i],
                        Reset = forceReset,
                    });

                    if (isVisible && (em.Render.Mode != "mesh" || meshBinding is not null))
                    {
                        draws.Add(new ParticleDrawEntry(handle, em.Render.Mode, em.Render.Blend, em.Render.SortMode, meshBinding));
                    }
                }
            });

            var stale = tracked.Keys.Where(e => !aliveEntities.Contains(e)).ToArray();
            foreach (var e in stale)
            {
                ReleaseTracked(sim, tracked[e]);
                tracked.Remove(e);
            }
            var staleRefused = refused.Keys.Where(e => !aliveEntities.Contains(e)).ToArray();
            foreach (var e in staleRefused) refused.Remove(e);

            runtime.SpawnedLastStep = totalSpawned;
            renderer.SetDraws(draws);
        });

    public static InspectionMethodDefinition StatsMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "particles.stats",
        "Active particle systems, emitters, capacity, deterministic last-step spawn count, GPU arena bytes, and force field count. Zero GPU readback by default; pass readback: true for exact GPU live particle counts.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["readback"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (args, ctx) =>
        {
            Renderer.LiveOf(ctx.App);
            var world = ctx.App.World;
            var runtime = world.GetObjectResource<ParticleRuntime>(RuntimeResource);
            if (runtime is null)
            {
                return new JsonObject
                {
                    ["systems"] = 0,
                    ["emitters"] = 0,
                    ["totalCapacity"] = 0,
                    ["spawnedLastStep"] = 0,
                    ["gpuBytes"] = 0,
                    ["forceFields"] = 0,
                    ["details"] = new JsonArray(),
                };
            }

            var targetEntity = args.EntityOrNull(world, "entity");
            var readback = args.Bool("readback");
            var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets);
            var details = new JsonArray();
            var reads = new List<(JsonObject Item, Task<ParticleCounterSnapshot> Counters)>();

            foreach (var (e, entry) in runtime.Tracked)
            {
                if (targetEntity is { } te && e != te) continue;
                var sys = world.Get(e, ParticleSystem);
                var effect = sys is not null ? assets?.GetData((uint)sys["effect"]!) as VfxEffect : null;
                if (sys is null || effect is null) continue;
                var sid = world.GetObject<string>(e, CoreComponents.SceneId);

                var emitterArr = new JsonArray();
                for (var i = 0; i < effect.Emitters.Count; i++)
                {
                    var em = effect.Emitters[i];
                    var item = new JsonObject
                    {
                        ["name"] = em.Name,
                        ["capacity"] = em.Capacity,
                        ["spawnedLastStep"] = i < entry.SpawnedLastStep.Count ? entry.SpawnedLastStep[i] : 0,
                        ["renderMode"] = em.Render.Mode,
                        ["collisionMode"] = em.Update.Collision.Mode,
                    };
                    if (readback && i < entry.EmitterHandles.Count)
                        reads.Add((item, runtime.Simulator.ReadCountersAsync(entry.EmitterHandles[i])));
                    emitterArr.Add((JsonNode?)item);
                }

                var sysObj = new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(e),
                    ["effect"] = entry.EffectRef,
                    ["playing"] = (uint)sys["playing"]! != 0u,
                    ["time"] = (float)sys["time"]!,
                    ["emitters"] = emitterArr,
                };
                if (!string.IsNullOrEmpty(sid)) sysObj["sceneId"] = sid;
                details.Add((JsonNode?)sysObj);
            }

            var stats = new JsonObject
            {
                ["systems"] = runtime.Tracked.Count,
                ["emitters"] = runtime.Simulator.ActiveEmitterCount,
                ["totalCapacity"] = runtime.Simulator.TotalAllocatedCapacity,
                ["spawnedLastStep"] = runtime.SpawnedLastStep,
                ["gpuBytes"] = runtime.Simulator.GpuBytes,
                ["forceFields"] = runtime.ForceFieldCount,
                ["details"] = details,
            };
            // The World was read in full before the first await; the readbacks only fill in their counts.
            foreach (var (item, counters) in reads)
                item["alive"] = (await counters.ConfigureAwait(false)).Alive;
            return stats;
        });

    public static InspectionMethodDefinition PreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "particles.preview",
        "Controls render-side particle preview playback or time scrubbing in Edit Mode without modifying ECS components or World Hash.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["time"] = new JsonObject { ["type"] = "number" },
                ["playing"] = new JsonObject { ["type"] = "boolean" },
                ["reset"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            Renderer.LiveOf(ctx.App);
            var world = ctx.App.World;
            var runtime = world.GetObjectResource<ParticleRuntime>(RuntimeResource)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Particle runtime is not initialized.");
            var preview = runtime.Preview;

            var timeVal = args.FloatOrNull("time");
            var playing = args.BoolOrNull("playing");
            var reset = args.Bool("reset");

            if (args.EntityOrNull(world, "entity") is { } entity)
            {
                if (world.Get(entity, ParticleSystem) is null)
                    throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {entity.Raw} does not have an icicle.ParticleSystem component.");
                if (preview.Entity != entity)
                {
                    preview.Entity = entity;
                    preview.Time = 0;
                    preview.LastSimulatedTime = 0;
                    preview.PendingReset = true;
                }
                preview.Active = true;
            }
            else if (playing == false && timeVal is null && !reset)
            {
                preview.Active = false;
                preview.Playing = false;
            }

            if (reset)
            {
                preview.Time = 0;
                preview.LastSimulatedTime = 0;
                preview.PendingReset = true;
            }
            if (timeVal is { } tv)
            {
                preview.Time = Math.Max(0.0, tv);
                preview.Active = preview.Entity is not null;
            }
            if (playing is { } pl)
            {
                preview.Playing = pl;
                if (pl && preview.Entity is not null) preview.Active = true;
            }

            world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            return new JsonObject
            {
                ["active"] = preview.Active,
                ["entity"] = preview.Entity is { } pe ? ValueCodec.EncodeEntityId(pe) : null,
                ["time"] = preview.Time,
                ["playing"] = preview.Playing,
            };
        });

    public static InspectionMethodDefinition BurstMethod { get; } = InspectionMethodDefinition.DefineSync(
        "particles.burst",
        "Queues a deterministic burst of particles on a ParticleSystem entity for the next step.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["entity", "count"]),
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["emitter"] = new JsonObject
                {
                    ["oneOf"] = new JsonArray
                    {
                        (JsonNode?)new JsonObject { ["type"] = "string" },
                        (JsonNode?)new JsonObject { ["type"] = "integer" },
                    },
                },
                ["count"] = new JsonObject { ["type"] = "integer" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var entity = p.Entity(world, "entity");
            if (world.Get(entity, ParticleSystem) is null)
                throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {entity.Raw} does not have an icicle.ParticleSystem component.");
            var stepState = world.GetObjectResource<ParticleStepBuffer>(ParticleEcsPlugin.ParticleStepState)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, "Particle step buffer is not initialized.");

            object? emitter = p.Json("emitter") is not { } named ? null : named.GetValueKind() == JsonValueKind.String ? p.String("emitter") : p.Integer("emitter");
            var clamped = Math.Max(0, p.Integer("count"));
            if (clamped > 0)
                stepState.QueueBurst(new PendingParticleBurst(entity, emitter, clamped));
            return new JsonObject { ["queued"] = clamped };
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.particles",
        requires: [RenderPlugin.Plugin, ParticleEcsPlugin.Plugin, RenderAssetsPlugin.Plugin, AssetResidencyPlugin.Plugin],
        config: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["budget"] = JsonSchemaValidator.IntegerSchema(1, long.MaxValue).WithDescription("The most GPU memory for all particles, in bytes. Without it only the GPU sets a limit.") }),
        register:
        [
            ParticleRuntime.Resource,
            .. RenderFeatureEntry.FromResource<ParticleRuntime>(
                ParticleRuntime.Resource,
                static rt => rt.Features,
                "icicle.particles.simulate",
                "icicle.particles.render",
                "icicle.particles.render2d"),
            ExtractSystem,
            StatsMethod,
            PreviewMethod,
            BurstMethod,
            new PerfCounter("icicle.particles.emitters", static world => world.GetObjectResource<ParticleRuntime>(RuntimeResource)?.Simulator.ActiveEmitterCount ?? 0),
            new PerfCounter("icicle.particles.capacity", static world => world.GetObjectResource<ParticleRuntime>(RuntimeResource)?.Simulator.TotalAllocatedCapacity ?? 0),
            new PerfCounter("icicle.particles.spawned", static world => world.GetObjectResource<ParticleRuntime>(RuntimeResource)?.SpawnedLastStep ?? 0),
            new PerfCounter("icicle.particles.draws", static world => world.GetObjectResource<ParticleRuntime>(RuntimeResource)?.Renderer.DrawsLastFrame ?? 0),
        ],
        start: static async (ctx, config, _) =>
        {
            var budget = (ulong?)new JsonFields(config).LongOrNull("budget");

            var world = ctx.World;
            var renderer = world.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is null) return;

            Renderer.EnableFeatureOnPaths(renderer, [ForwardPlusRenderer.PathId, VisibilityBufferRenderer.PathId], "icicle.particles.render");
            Renderer.EnableFeatureOnPaths(renderer, ["icicle.2d"], "icicle.particles.render2d");

            // The VFX preview outlives the GPU Session, so each session's runtime carries the last one's on.
            VfxPreviewState? preview = null;
            await renderer.OnSession(r =>
            {
                var residency = world.GetObjectResource<AssetResidency>(AssetResidency.Resource);
                var views = world.GetObjectResource<RenderViews>(RenderViews.Resource)!;
                var sim = new ParticleSimulator(new ParticleSimulatorOptions { Session = r.Session, Budget = budget });
                var pr = new ParticleRenderer(new ParticleRendererOptions
                {
                    Session = r.Session,
                    Simulator = sim,
                    Pages = r.Pages,
                    Textures = r.Textures,
                    Geometry = residency?.Geometry,
                    Views = views,
                    Frame = SceneLightingResources.FromWorld(world),
                });
                preview = r.Own(RuntimeResource, new ParticleRuntime(sim, pr, preview)).Preview;
            }).ConfigureAwait(false);
        });
}
