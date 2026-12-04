using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>One entity's deterministic time advance recorded by the <c>Update</c> step system for <c>Extract</c>.</summary>
public struct ParticleStepCommand
{
    public Entity Entity;
    public float PrevTime;
    public float NextTime;
    public float Dt;
    public uint StepCount;
    public uint ResetNonce;
}

/// <summary>One runtime burst queued via protocol or gameplay code.</summary>
public readonly record struct PendingParticleBurst(Entity Entity, object? Emitter, int Count);

/// <summary>Reusable per-step deterministic command and burst buffer shared between <c>Update</c> and <c>Extract</c>.</summary>
public sealed class ParticleStepBuffer
{
    private readonly List<ParticleStepCommand> _commands = [];
    private readonly List<PendingParticleBurst> _pendingBursts = [];

    public int Count { get; private set; }
    public IReadOnlyList<ParticleStepCommand> Commands => _commands;
    public IReadOnlyList<PendingParticleBurst> PendingBursts => _pendingBursts;

    public void Reset() => Count = 0;

    public void Push(Entity entity, float prevTime, float nextTime, float dt, uint stepCount, uint resetNonce)
    {
        var idx = Count++;
        var cmd = new ParticleStepCommand
        {
            Entity = entity,
            PrevTime = prevTime,
            NextTime = nextTime,
            Dt = dt,
            StepCount = stepCount,
            ResetNonce = resetNonce,
        };
        if (idx < _commands.Count) _commands[idx] = cmd;
        else _commands.Add(cmd);
    }

    public void QueueBurst(PendingParticleBurst burst) => _pendingBursts.Add(burst);

    public PendingParticleBurst[] DrainBursts()
    {
        if (_pendingBursts.Count == 0) return [];
        var copy = _pendingBursts.ToArray();
        _pendingBursts.Clear();
        return copy;
    }
}

/// <summary>
/// Registers <c>icicle.ParticleSystem</c>, <c>icicle.ParticleForceField</c>, <c>icicle.ParticleStepState</c>,
/// and the deterministic <c>icicle.particles.step</c> update system.
/// </summary>
public static class ParticleEcsPlugin
{
    public static ComponentDefinition ParticleSystem { get; } = ComponentDefinition.Define(
        "icicle.ParticleSystem",
        ComponentSchema.Create(
            ("effect", FieldSchema.AssetRef("icicle.vfx")),
            ("playing", FieldSchema.U32.Default(1u)),
            ("loop", FieldSchema.EnumOf("asset", "on", "off")),
            ("playbackSpeed", FieldSchema.F32.Default(1f).Bounds(0, 10)),
            ("seed", FieldSchema.U32.Default(0u)),
            ("emissionScale", FieldSchema.F32.Default(1f).Bounds(0, 100)),
            ("time", FieldSchema.F32.Default(0f)),
            ("stepCount", FieldSchema.U32.Default(0u)),
            ("resetNonce", FieldSchema.U32.Default(0u))),
        track: true,
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition ParticleForceField { get; } = ComponentDefinition.Define(
        "icicle.ParticleForceField",
        ComponentSchema.Create(
            ("kind", FieldSchema.EnumOf("wind", "attractor", "repulsor", "vortex", "turbulence")),
            ("shape", FieldSchema.EnumOf("global", "sphere", "box")),
            ("strength", FieldSchema.F32.Default(5f)),
            ("radius", FieldSchema.F32.Default(5f).Bounds(0.001, 10000)),
            ("falloff", FieldSchema.F32.Default(1f).Bounds(0, 4)),
            ("direction", FieldSchema.Vec3f.Default(new[] { 1f, 0f, 0f })),
            ("halfExtents", FieldSchema.Vec3f.Default(new[] { 1f, 1f, 1f })),
            ("frequency", FieldSchema.F32.Default(1f).Bounds(0.001, 100)),
            ("enabled", FieldSchema.U32.Default(1u))),
        requires: [CoreComponents.Transform]);

    public static ResourceDefinition ParticleStepState { get; } =
        ResourceDefinition.DefineObject<ParticleStepBuffer>("icicle.ParticleStepState", state: false);

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        "icicle.particles.step",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["systems"] = SystemParam.Query([QueryTerm.Write(ParticleSystem)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["world"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var stepState = ctx.World.GetObjectResource<ParticleStepBuffer>(ParticleStepState);
            if (stepState is null) return;
            stepState.Reset();
            var timeRec = ctx.World.GetResource(CoreResources.Time);
            var baseDt = MathF.Max(0f, GiResources.ReadFloat(timeRec, "dt", 0f));
            ctx.Query("systems").ForEach((entity, row) =>
            {
                var sys = row.Read(ParticleSystem)!;
                if ((uint)sys["playing"]! == 0u) return;
                var speed = MathF.Max(0f, (float)sys["playbackSpeed"]!);
                var dtEff = baseDt * speed;
                if (dtEff <= 0f) return;
                var prevTime = (float)sys["time"]!;
                var nextTime = prevTime + dtEff;
                var nextStep = unchecked((uint)sys["stepCount"]! + 1u);
                var resetNonce = (uint)sys["resetNonce"]!;
                row.SetField(ParticleSystem, "time", nextTime);
                row.SetField(ParticleSystem, "stepCount", nextStep);
                stepState.Push(entity, prevTime, nextTime, dtEff, nextStep, resetNonce);
            });
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.particleEcs",
        requires: [TransformPlugin.Instance, VisibilityPlugin.Plugin],
        register: [ParticleSystem, ParticleForceField, ParticleStepState, StepSystem],
        start: static (ctx, _, _) =>
        {
            ctx.World.InsertObjectResource(ParticleStepState, new ParticleStepBuffer());
            return ValueTask.CompletedTask;
        });
}
