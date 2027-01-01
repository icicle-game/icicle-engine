using System.Numerics;
using Icicle.Core;
using Icicle.Render;

namespace Icicle.Particles;

/// <summary>What a <see cref="ParticleForceField"/> does to particles.</summary>
public enum ForceFieldKind
{
    /// <summary>Pushes along <see cref="ParticleForceField.Direction"/>.</summary>
    Wind,
    /// <summary>Pulls toward the Entity.</summary>
    Attractor,
    /// <summary>Pushes away from the Entity.</summary>
    Repulsor,
    /// <summary>Swirls around the Entity, about the axis <see cref="ParticleForceField.Direction"/>.</summary>
    Vortex,
    /// <summary>Stirs particles with noise that changes over time.</summary>
    Turbulence,
}

/// <summary>Where a <see cref="ParticleForceField"/> works.</summary>
public enum ForceFieldShape
{
    /// <summary>Everywhere, at full strength.</summary>
    Global,
    /// <summary>Within <see cref="ParticleForceField.Radius"/> of the Entity.</summary>
    Sphere,
    /// <summary>In a box around the Entity that always lies along the world's axes.</summary>
    Box,
}

/// <summary>Pushes the particles of all Particle Systems that are inside its shape. At most 64 count at once.</summary>
[IcicleComponent("icicle.ParticleForceField", Icon = "force-field", Requires = [typeof(Transform)])]
public partial struct ParticleForceField
{
    /// <summary>Which way particles are pushed.</summary>
    public ForceFieldKind Kind;
    /// <summary>Where the field works.</summary>
    public ForceFieldShape Shape;
    /// <summary>Acceleration; below 0 it pushes the other way.</summary>
    [IcicleField(Unit = "m/s²")]
    public float Strength = 5f;

    /// <summary>Radius of the <see cref="ForceFieldShape.Sphere"/>. The Entity's scale does not change it.</summary>
    [IcicleField(Min = 0.001, Max = 10000, Unit = "m")]
    public float Radius = 5f;

    /// <summary>How the field weakens toward the edge of a <see cref="ForceFieldShape.Sphere"/> or <see cref="ForceFieldShape.Box"/>: 0 not at all, 1 evenly, more keeps it to the middle.</summary>
    [IcicleField(Min = 0, Max = 4)]
    public float Falloff = 1f;

    /// <summary>The way <see cref="ForceFieldKind.Wind"/> blows and the axis of a <see cref="ForceFieldKind.Vortex"/>, in the Entity's axes. Its length does not matter.</summary>
    public Vector3 Direction = new(1f, 0f, 0f);
    /// <summary>Half the size of the <see cref="ForceFieldShape.Box"/> along the world's axes. The Entity's rotation and scale do not change it.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 HalfExtents = Vector3.One;

    /// <summary>How fine <see cref="ForceFieldKind.Turbulence"/> is, per meter: the higher, the smaller the swirls.</summary>
    [IcicleField(Min = 0.001, Max = 100)]
    public float Frequency = 1f;

    /// <summary>Off, the field pushes nothing.</summary>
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
/// <param name="Entity">The Entity with the <see cref="ParticleSystem"/>.</param>
/// <param name="Emitter">The number of an Emitter in the effect, or its name; null for every one.</param>
/// <param name="Count">How many particles each Emitter adds.</param>
public readonly record struct PendingParticleBurst(Entity Entity, object? Emitter, int Count);

/// <summary>What the Particle Systems do in this Step, and the bursts that the game asks for.</summary>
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

    /// <summary>Lets a <see cref="ParticleSystem"/> emit particles at once, on top of those that its effect emits.</summary>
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
    /// <summary>Each Emitter does as the effect says.</summary>
    Asset,
    /// <summary>Every Emitter starts over at its end.</summary>
    On,
    /// <summary>Every Emitter stops at its end.</summary>
    Off,
}

/// <summary>Plays a VFX Effect where its Entity is.</summary>
[IcicleComponent("icicle.ParticleSystem", Icon = "vfx", IconRank = 20, Track = true, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct ParticleSystem
{
    /// <summary>The VFX Effect to play; empty shows no particles.</summary>
    [IcicleField(AssetKind = "icicle.vfx")]
    public AssetHandle Effect;

    /// <summary>Off, time stands still for the effect and its particles stay where they are.</summary>
    [IcicleField(AsNumber = true)]
    public bool Playing = true;

    /// <summary>Whether Emitters start over at their end.</summary>
    public ParticleLoop Loop;

    /// <summary>How fast time passes for the effect: 2 is twice as fast, 0 stands still.</summary>
    [IcicleField(Min = 0, Max = 10)]
    public float PlaybackSpeed = 1f;

    /// <summary>Picks a random variation; the same one always looks the same. 0 takes one from the Entity.</summary>
    public uint Seed;

    /// <summary>Multiplies the steady rate at which Emitters emit; bursts stay as they are.</summary>
    [IcicleField(Min = 0, Max = 100)]
    public float EmissionScale = 1f;

    /// <summary>How long the effect has played, which the engine counts up each Step. To start over, set it to 0 and change <see cref="ResetNonce"/>.</summary>
    [IcicleField(Unit = "s")]
    public float Time;
    /// <summary>Steps the effect has played, counted by the engine. It varies the particles that other particles give off.</summary>
    public uint StepCount;
    /// <summary>Any change to this number removes all living particles. It leaves <see cref="Time"/> as it is.</summary>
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
