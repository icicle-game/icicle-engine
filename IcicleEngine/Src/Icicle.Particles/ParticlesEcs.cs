using System.Numerics;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Particles;

public enum ForceFieldKind
{
    Wind,
    Attractor,
    Repulsor,
    Vortex,
    Turbulence,
}

public enum ForceFieldShape
{
    Global,
    Sphere,
    Box,
}

/// <summary>Strongly-typed <c>icicle.ParticleForceField</c> component.</summary>
[IcicleComponent("icicle.ParticleForceField", Requires = [typeof(Transform)])]
public partial struct ParticleForceField
{
    public ForceFieldKind Kind;
    public ForceFieldShape Shape;
    public float Strength = 5f;

    [IcicleField(Min = 0.001, Max = 10000)]
    public float Radius = 5f;

    [IcicleField(Min = 0, Max = 4)]
    public float Falloff = 1f;

    public Vector3 Direction = new(1f, 0f, 0f);
    public Vector3 HalfExtents = Vector3.One;

    [IcicleField(Min = 0.001, Max = 100)]
    public float Frequency = 1f;

    [IcicleField(AsNumber = true)]
    public bool Enabled = true;
}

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
public sealed class ParticleStepBuffer : IResource<ParticleStepBuffer>
{
    static ResourceDefinition<ParticleStepBuffer> IResource<ParticleStepBuffer>.Definition => ParticleEcsPlugin.ParticleStepState;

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

/// <summary>Whether a <see cref="ParticleSystem"/> starts over at its end; Asset leaves it to the effect.</summary>
public enum ParticleLoop
{
    Asset,
    On,
    Off,
}

[IcicleComponent("icicle.ParticleSystem", Track = true, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct ParticleSystem
{
    [IcicleField(AssetKind = "icicle.vfx")]
    public AssetHandle Effect;

    [IcicleField(AsNumber = true)]
    public bool Playing = true;

    public ParticleLoop Loop;

    [IcicleField(Min = 0, Max = 10)]
    public float PlaybackSpeed = 1f;

    public uint Seed;

    [IcicleField(Min = 0, Max = 100)]
    public float EmissionScale = 1f;

    public float Time;
    public uint StepCount;
    public uint ResetNonce;
}

/// <summary>
/// Registers <c>icicle.ParticleSystem</c>, <c>icicle.ParticleForceField</c>, <c>icicle.ParticleStepState</c>,
/// and the deterministic <c>icicle.particles.step</c> update system.
/// </summary>
public static class ParticleEcsPlugin
{
    public static ComponentDefinition<ParticleSystem> ParticleSystem => global::Icicle.Particles.ParticleSystem.Definition;

    public static ComponentDefinition<ParticleForceField> ParticleForceField => global::Icicle.Particles.ParticleForceField.Definition;

    public static ResourceDefinition<ParticleStepBuffer> ParticleStepState { get; } =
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
            var baseDt = MathF.Max(0f, ctx.World.GetResource(CoreResources.Time).Dt);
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
        register: [VfxAsset.Kind, ParticleSystem, ParticleForceField, ParticleStepState, StepSystem],
        start: static (ctx, _, _) =>
        {
            ctx.World.InsertObjectResource(ParticleStepState, new ParticleStepBuffer());
            return ValueTask.CompletedTask;
        });
}
