using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;

namespace Icicle.Particles;

internal sealed class TrackedParticleSystem(
    uint effectHandle,
    int effectGeneration,
    string effectRef,
    uint resetNonce,
    List<ParticleEmitterHandle> emitterHandles,
    List<int> emitterCapacities,
    List<int> spawnedLastStep)
{
    public uint EffectHandle = effectHandle;
    public int EffectGeneration = effectGeneration;
    public string EffectRef = effectRef;
    public uint ResetNonce = resetNonce;
    public readonly List<ParticleEmitterHandle> EmitterHandles = emitterHandles;
    public readonly List<int> EmitterCapacities = emitterCapacities;
    public readonly List<int> SpawnedLastStep = spawnedLastStep;
}

/// <summary>Render-side Edit Mode preview playback state (never mutates ECS World or World Hash).</summary>
public sealed class VfxPreviewState
{
    public bool Active { get; set; }
    public Entity? Entity { get; set; }
    public double Time { get; set; }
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
/// (attached dynamically to <c>icicle.forwardPlus</c>, <c>icicle.deferred</c>, and <c>icicle.2d</c>),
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
        }
        return new TrackedParticleSystem(effectHandle, effectGeneration, effectRef, resetNonce, handles, caps, spawned);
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

    private static float[] PlaceOf(World world, Entity entity, in GlobalTransform at) =>
        [.. TransformMath.CurrentGlobalMatrix(world, entity, [at.X.X, at.X.Y, at.X.Z, at.X.W, at.Y.X, at.Y.Y, at.Y.Z, at.Y.W, at.Z.X, at.Z.Y, at.Z.Z, at.Z.W])];

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.particles.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.residency.sync", "icicle.views.extract"],
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["removed"] = SystemParam.ReadMessages(LifecycleMessage.Removed(ParticleSystem)),
            ["bursts"] = SystemParam.ReadMessages(EmitParticles.Definition),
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
            var time = world.Resource<TimeData>();

            sim.SetDepthHistoryCamera(world.GetObjectResource<RenderViews>(RenderViews.Resource)?.SceneView is { Path.Kind: RenderPathKind.Scene3D } view
                ? ParticleRenderer.DepthCameraFromView(view)
                : null);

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

            var bursts = new List<EmitParticles>();
            foreach (var burst in ctx.MessagesReader("bursts").Read<EmitParticles>()) bursts.Add(burst);
            // What is made again to compare it was told when it was made first.
            if (world.GetObjectResource<StepNumber>(StepNumber.Resource) is { Plan.Take: Take.Whole }) return;

            var extractedFields = new List<ParticleForceFieldInput>();
            var fieldsLeftOut = 0;
            foreach (var (entity, field, at) in Query<ParticleForceField, GlobalTransform>.In(world))
            {
                if (!field.Enabled) continue;
                if (extractedFields.Count >= ParticleSimulator.MaxForceFields)
                {
                    fieldsLeftOut++;
                    continue;
                }
                var m = PlaceOf(world, entity, at);
                var d = field.Direction;
                extractedFields.Add(new ParticleForceFieldInput(
                    field.Kind,
                    field.Shape,
                    new(m[3], m[7], m[11]),
                    new(m[0] * d.X + m[1] * d.Y + m[2] * d.Z, m[4] * d.X + m[5] * d.Y + m[6] * d.Z, m[8] * d.X + m[9] * d.Y + m[10] * d.Z),
                    field.HalfExtents,
                    field.Strength,
                    field.Radius,
                    field.Falloff,
                    field.Frequency));
            }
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

            foreach (var (entity, system, at, visibility) in Query<ParticleSystem, GlobalTransform, InheritedVisibility>.In(world))
            {
                aliveEntities.Add(entity);
                var effectH = (uint)system.Effect;
                var effect = effectH != 0u ? assets?.GetData(effectH) as VfxEffect : null;
                if (effect is null || effect.Emitters.Count == 0)
                {
                    if (tracked.Remove(entity, out var old)) ReleaseTracked(sim, old);
                    continue;
                }

                var info = assets?.GetInfo(effectH);
                var gen = info?.Generation ?? 0;
                var effectRef = info?.Ref ?? "";
                tracked.TryGetValue(entity, out var entry);
                var starts = false;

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
                        entry = AllocateForEffect(sim, effect, effectH, gen, effectRef, system.ResetNonce);
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        var what = $"{effectH}@{gen}";
                        if (refused.TryGetValue(entity, out var prevWhat) && prevWhat == what) continue;
                        refused[entity] = what;
                        ctx.Logger.Warn($"Entity {entity.Raw} has no particles of {effectRef}: {ex.Message}");
                        continue;
                    }
                    tracked[entity] = entry;
                    refused.Remove(entity);
                    starts = true;
                }

                if (system.ResetNonce != entry.ResetNonce)
                {
                    entry.ResetNonce = system.ResetNonce;
                    starts = true;
                }

                // One that starts has emitted nothing yet of the last Step, nor, after the game went back, of any Step that nobody was shown.
                var steps = !ctx.WentBack ? Math.Min(system.StepCount, 1u) : starts ? system.StepCount : 0u;
                double now = system.Time;
                var began = Math.Max(0.0, now - steps * (double)system.PlayedIn(time.Dt));
                var (stepCount, elapsed) = (system.StepCount, time.Elapsed);
                // Also while it does not play: an effect that is taken to its own second and back would emit all that lies between.
                if (ctx.IsEditMode && preview.Entity == entity)
                {
                    starts |= preview.PendingReset;
                    preview.PendingReset = false;
                    if (preview.Playing)
                    {
                        preview.Time += 1.0 / 60.0;
                        // The preview advances one frame per frame, so a playing preview asks for the next one.
                        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                    }
                    (now, began, elapsed) = (preview.Time, 0.0, (float)preview.Time);
                    stepCount = (uint)Math.Max(1, (int)Math.Round(now * 60.0, MidpointRounding.AwayFromZero));
                }

                var baseSeed = ResolveSeed(world, entity, system.Seed);
                var subLinks = BuildSubEmitterLinks(effect, entry.EmitterHandles);
                var isVisible = VisibilityComponents.Drawn(visibility.State, hidden, entity);
                var worldMat = PlaceOf(world, entity, at);

                for (var i = 0; i < effect.Emitters.Count; i++)
                {
                    var em = effect.Emitters[i];
                    var handle = entry.EmitterHandles[i];
                    var extra = 0;
                    foreach (var burst in bursts)
                    {
                        if (burst.System == entity && burst.Emitter.ToString() is var name && (name.Length == 0 || name == em.Name)) extra += Math.Max(0, burst.Count);
                    }

                    var meshBinding = em.Render.Mode == "mesh"
                        ? ResolveMeshBinding(assets, residency, em.Render.Mesh)
                        : null;
                    var texHandle = ResolveTextureHandle(assets, residency, em.Render.Texture);
                    var emitterSeed = unchecked(baseSeed ^ ((uint)(i + 1) * 0x9e3779b9u));

                    entry.SpawnedLastStep[i] = sim.SetEmitter(handle, new ParticleEmitterFrameParams
                    {
                        Emitter = em,
                        World = worldMat,
                        Seed = emitterSeed,
                        Time = now,
                        Began = began,
                        Starts = starts,
                        Loop = system.Loop,
                        EmissionScale = system.EmissionScale,
                        Extra = extra,
                        StepCount = stepCount,
                        Elapsed = elapsed,
                        TextureHandle = texHandle,
                        DrawVertexCount = em.Render.Mode == "mesh" ? MaxClusterVertices : 6,
                        ClusterCount = em.Render.Mode == "mesh" ? (meshBinding?.ClusterCount ?? 0) : 1,
                        Children = subLinks[i],
                    });
                    totalSpawned += entry.SpawnedLastStep[i];

                    if (isVisible && (em.Render.Mode != "mesh" || meshBinding is not null))
                    {
                        draws.Add(new ParticleDrawEntry(handle, em.Render.Mode, em.Render.Blend, em.Render.SortMode, meshBinding));
                    }
                }
            }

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
                if (!world.TryGet(e, out ParticleSystem system) || assets?.GetData<VfxEffect>(system.Effect) is not { } effect) continue;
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
                    ["playing"] = system.Playing,
                    ["time"] = system.Time,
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
                if (!world.Has<ParticleSystem>(entity))
                    throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {entity.Raw} does not have an icicle.ParticleSystem component.");
                if (preview.Entity != entity)
                {
                    preview.Entity = entity;
                    preview.Time = 0;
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
                preview.PendingReset = true;
            }
            if (timeVal is { } tv)
            {
                // Nothing that lives can be taken back to an earlier second.
                preview.PendingReset |= tv < preview.Time;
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
        "Queues a deterministic burst of particles on a ParticleSystem entity for the next step: of the Emitter with that name, or of every one.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = JsonUtil.StringArray(["entity", "count"]),
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["emitter"] = new JsonObject { ["type"] = "string" },
                ["count"] = new JsonObject { ["type"] = "integer" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var entity = p.Entity(world, "entity");
            if (!world.Has<ParticleSystem>(entity))
                throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {entity.Raw} does not have an icicle.ParticleSystem component.");
            var clamped = Math.Max(0, p.Integer("count"));
            if (clamped > 0) world.Send(new EmitParticles { System = entity, Emitter = p.StringOrNull("emitter") ?? "", Count = clamped });
            return new JsonObject { ["queued"] = clamped };
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.particles",
        icon: "vfx",
        requires: [RenderPlugin.Plugin, ParticleEcsPlugin.Plugin, RenderAssetsPlugin.Plugin, AssetResidencyPlugin.Plugin],
        config: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["budget"] = JsonSchemaValidator.IntegerSchema(1, long.MaxValue).WithDescription("The most GPU memory for all particles, in bytes. Without it only the GPU sets a limit.") }),
        register:
        [
            ParticleRuntime.Resource,
            .. RenderFeatureEntry.FromResource<ParticleRuntime>(
                ParticleRuntime.Resource,
                static rt => rt.Features,
                "icicle.particles.simulate"),
            .. RenderFeatureEntry.FromResource<ParticleRuntime>(ParticleRuntime.Resource, static rt => rt.Features, RenderPathKind.Scene3D, "icicle.particles.render"),
            .. RenderFeatureEntry.FromResource<ParticleRuntime>(ParticleRuntime.Resource, static rt => rt.Features, RenderPathKind.Scene2D, "icicle.particles.render2d"),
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

            // The VFX preview outlives the GPU Session, so each session's runtime carries the last one's on.
            VfxPreviewState? preview = null;
            await renderer.OnSession(r =>
            {
                var residency = world.GetObjectResource<AssetResidency>(AssetResidency.Resource);
                var sim = new ParticleSimulator(new ParticleSimulatorOptions { Session = r.Session, Budget = budget });
                var pr = new ParticleRenderer(new ParticleRendererOptions
                {
                    Session = r.Session,
                    Simulator = sim,
                    Pages = r.Pages,
                    Textures = r.Textures,
                    Geometry = residency?.Geometry,
                    Frame = SceneLightingResources.FromWorld(world),
                });
                preview = r.Own(RuntimeResource, new ParticleRuntime(sim, pr, preview)).Preview;
            }).ConfigureAwait(false);
        });
}
