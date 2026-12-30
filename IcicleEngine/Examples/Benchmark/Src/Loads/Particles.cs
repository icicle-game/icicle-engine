using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Particles;
using Icicle.Render;

/// <summary>Declarative VFX asset handles baked with the scene for all tiers.</summary>
[IcicleComponent("stress.particles.Assets")]
public partial struct ParticleAssets
{
    [IcicleField(AssetKind = "icicle.vfx")]
    public AssetHandle Smoke;

    [IcicleField(AssetKind = "icicle.vfx")]
    public AssetHandle Medium;

    [IcicleField(AssetKind = "icicle.vfx")]
    public AssetHandle Unit;
}

/// <summary>Oscillates a particle force field's orbit, direction, and strength.</summary>
[IcicleComponent("stress.particles.FieldSway")]
public partial struct FieldSway
{
    public float OrbitRadius;
    public float BaseY;
    public float Phase;
    public float Speed;
    public float BaseStrength;
    public uint IsGlobal;
}

/// <summary>Marks what a tier has spawned, to clear it away for the next.</summary>
[IcicleComponent("stress.particles.Spawned")]
public partial struct ParticlesSpawned;

/// <summary>Lets every effect throw out a lot of particles at once.</summary>
[IcicleMessage("stress.particles.Burst")]
public partial struct ParticlesBurst;

/// <summary>Up to a million and a half particles that are blown about by force fields and bounce off the pillars.</summary>
public static class ParticlesLoad
{
    private static readonly int[] SystemCounts = [1, 1, 2, 6];
    private static readonly int[] ParticleCapacities = [4_096, 131_072, 524_288, 1_572_864];
    private static readonly int[] ForceFieldCounts = [2, 16, 32, ParticleSimulator.MaxForceFields];
    private static readonly int[] BurstCounts = [512, 8_192, 16_384, 32_768];

    private static readonly ForceFieldKind[] FieldKinds =
        [ForceFieldKind.Vortex, ForceFieldKind.Turbulence, ForceFieldKind.Attractor, ForceFieldKind.Repulsor, ForceFieldKind.Wind];

    private sealed class State : IResource<State>
    {
        public static ResourceDefinition<State> Definition { get; } = ResourceDefinition.DefineObject<State>("stress.particles.State", state: false);

        public int BuiltTier = -1;
    }

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.particles.populate",
        on: CoreSchedules.Update,
        before: ["icicle.particles.step", "stress.particles.sway"],
        pinned: true,
        run: static (World world, State state, ParticleStepBuffer particles, Query<StressConfig, ParticleAssets> configs,
            Query<With<ParticlesSpawned>> spawned, Query<With<ParticleSystem>> systems, MessageReader<ParticlesBurst> bursts) =>
        {
            if (!configs.TryFirst(out var config, out var handles)) return;
            var targetTier = (int)config.Tier;

            if (targetTier != state.BuiltTier)
            {
                var doomed = new List<Entity>();
                foreach (var (entity, _) in spawned) doomed.Add(entity);
                foreach (var entity in doomed)
                {
                    if (world.Alive(entity)) world.Despawn(entity);
                }

                var sysCount = SystemCounts[targetTier];
                var effectHandle = targetTier switch
                {
                    0 => handles.Smoke,
                    1 => handles.Medium,
                    _ => handles.Unit,
                };
                var ringRadius = sysCount == 1 ? 0f : sysCount == 2 ? 3.2f : 5.4f;
                for (var i = 0; i < sysCount; i++)
                {
                    var angle = (i / (float)sysCount) * MathF.Tau;
                    var pos = new Vector3(MathF.Cos(angle) * ringRadius, 0.35f, MathF.Sin(angle) * ringRadius);
                    world.Spawn(
                        new ParticlesSpawned(),
                        new Transform(pos),
                        new ParticleSystem { Effect = effectHandle, Seed = (uint)(1001 + targetTier * 100 + i) });
                }

                var ffCount = ForceFieldCounts[targetTier];
                for (var i = 0; i < ffCount; i++)
                {
                    var kind = FieldKinds[i % FieldKinds.Length];
                    var isGlobal = i == 0;
                    var angle = (i / (float)Math.Max(1, ffCount)) * MathF.Tau;
                    var band = i % 3;
                    var orbitR = isGlobal ? 0f : 2.6f + band * 2.8f;
                    var baseY = isGlobal ? 2.5f : 1.4f + (i % 4) * 1.4f;
                    var baseStrength = kind switch
                    {
                        ForceFieldKind.Wind => 2.2f,
                        ForceFieldKind.Attractor => 4.5f,
                        ForceFieldKind.Repulsor => 3.8f,
                        ForceFieldKind.Vortex => 5.2f,
                        _ => 2.8f,
                    };
                    world.Spawn(
                        new ParticlesSpawned(),
                        new Transform(new Vector3(MathF.Cos(angle) * orbitR, baseY, MathF.Sin(angle) * orbitR)),
                        new ParticleForceField
                        {
                            Kind = kind,
                            Shape = isGlobal ? ForceFieldShape.Global : ForceFieldShape.Sphere,
                            Strength = baseStrength,
                            Radius = 4.2f + band * 1.8f,
                            Direction = kind == ForceFieldKind.Vortex ? Vector3.UnitY : Vector3.Normalize(new Vector3(MathF.Cos(angle), 0.25f, MathF.Sin(angle))),
                            HalfExtents = new Vector3(2f),
                            Frequency = 0.6f + (i % 5) * 0.25f,
                        },
                        new FieldSway
                        {
                            OrbitRadius = orbitR,
                            BaseY = baseY,
                            Phase = angle,
                            Speed = (i % 2 == 0 ? 1f : -1f) * (0.45f + (i % 6) * 0.14f),
                            BaseStrength = baseStrength,
                            IsGlobal = isGlobal ? 1u : 0u,
                        });
                }

                state.BuiltTier = targetTier;
            }

            foreach (var _ in bursts)
            {
                foreach (var (entity, _) in systems) particles.QueueBurst(new PendingParticleBurst(entity, null, BurstCounts[targetTier]));
            }
        });

    private static readonly SystemDefinition SwaySystem = SystemDefinition.Define(
        "stress.particles.sway",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<FieldSway, Mut<Transform>, Mut<ParticleForceField>> fields) =>
        {
            var t = time.Elapsed;
            foreach (var (sway, transform, field) in fields)
            {
                var angle = sway.Phase + t * sway.Speed;
                if (sway.IsGlobal == 0u)
                {
                    transform.Value = transform.Value with
                    {
                        Translation = new Vector3(
                            MathF.Cos(angle) * sway.OrbitRadius,
                            sway.BaseY + MathF.Sin(t * 1.1f + sway.Phase) * 0.9f,
                            MathF.Sin(angle) * sway.OrbitRadius),
                    };
                }
                var force = field.Value;
                force.Strength = sway.BaseStrength * (0.72f + 0.28f * MathF.Cos(t * 1.4f + sway.Phase));
                if (force.Kind != ForceFieldKind.Vortex)
                {
                    force.Direction = Vector3.Normalize(new Vector3(MathF.Cos(angle), 0.2f * MathF.Sin(angle * 0.7f), MathF.Sin(angle)));
                }
                field.Value = force;
            }
        });

    public static readonly Load Load = new()
    {
        Title = "Particles",
        Scene = "icicle.scene:gwcbhwj120",
        Light = new Lighting([0.55f, 1.0f, 0.45f], [2.4f, 2.25f, 2.05f], [0.20f, 0.26f, 0.38f], [0.08f, 0.08f, 0.09f]),
        Keys =
        [
            new("Space", "burst", static world => world.Send(new ParticlesBurst())),
        ],
        Asks = static (_, tier) => $"{ParticleCapacities[tier]:N0} particles | {SystemCounts[tier]} effects ({SystemCounts[tier] * 2} emitters) | {ForceFieldCounts[tier]} force fields",
        Reset = static world => world.SetResource(new State()),
        Entries = [ParticleAssets.Definition, FieldSway.Definition, ParticlesSpawned.Definition, ParticlesBurst.Definition, State.Definition, PopulateSystem, SwaySystem],
    };
}
