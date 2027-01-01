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

/// <summary>
/// Send it to have a <see cref="ParticleSystem"/> emit particles at once, on top of those that its effect emits: the sparks of a hit,
/// a splash.
/// </summary>
[IcicleMessage("icicle.EmitParticles", Local = true)]
public partial struct EmitParticles
{
    /// <summary>The Entity with the <see cref="ParticleSystem"/>.</summary>
    public Entity System;

    /// <summary>The name of an Emitter in the effect; empty for every one.</summary>
    public FixedString64 Emitter;

    /// <summary>How many particles each Emitter adds.</summary>
    [IcicleField(Min = 0)]
    public int Count;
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

    /// <summary>How long the effect has played, which the engine counts up each Step. What is emitted follows from it. To start over, set it to 0 and change <see cref="ResetNonce"/>.</summary>
    [IcicleField(Unit = "s")]
    public float Time;
    /// <summary>Steps the effect has played, counted by the engine. It varies the particles that other particles give off.</summary>
    public uint StepCount;
    /// <summary>Any change to this number removes all living particles. It leaves <see cref="Time"/> as it is.</summary>
    public uint ResetNonce;

    /// <summary>How much of its time passes in a Step of <paramref name="dt"/> seconds.</summary>
    internal readonly float PlayedIn(float dt) => Playing ? MathF.Max(0f, dt) * MathF.Max(0f, PlaybackSpeed) : 0f;
}

/// <summary>
/// Registers <c>icicle.ParticleSystem</c>, <c>icicle.ParticleForceField</c>, <c>icicle.EmitParticles</c>,
/// and the deterministic <c>icicle.particles.step</c> update system.
/// </summary>
public static class ParticleEcsPlugin
{
    public static ComponentDefinition<ParticleSystem> ParticleSystem => global::Icicle.Particles.ParticleSystem.Definition;

    public static ComponentDefinition<ParticleForceField> ParticleForceField => global::Icicle.Particles.ParticleForceField.Definition;

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        "icicle.particles.step",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Mut<ParticleSystem>> systems) =>
        {
            foreach (Mut<ParticleSystem> system in systems)
            {
                var dt = system.Value.PlayedIn(time.Dt);
                if (dt > 0f) system.Value = system.Value with { Time = system.Value.Time + dt, StepCount = unchecked(system.Value.StepCount + 1u) };
            }
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.particleEcs",
        requires: [TransformPlugin.Instance, VisibilityPlugin.Plugin],
        register: [VfxAsset.Kind, ParticleSystem, ParticleForceField, EmitParticles.Definition, StepSystem]);
}
