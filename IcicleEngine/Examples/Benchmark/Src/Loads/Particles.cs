using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Particles;

/// <summary>Declarative VFX asset handles baked with the scene for all tiers.</summary>
[IcicleComponent("stress.particles.Assets")]
public partial struct ParticleAssetsComponent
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
public partial struct FieldSwayComponent
{
    public float OrbitRadius;
    public float BaseY;
    public float Phase;
    public float Speed;
    public float BaseStrength;
    public uint IsGlobal;
}

/// <summary>Up to a million and a half particles that are blown about by force fields and bounce off the pillars.</summary>
public static class ParticlesLoad
{
    private static readonly int[] SystemCounts = [1, 1, 2, 6];
    private static readonly int[] ParticleCapacities = [4_096, 131_072, 524_288, 1_572_864];
    private static readonly int[] ForceFieldCounts = [2, 16, 32, ParticleSimulator.MaxForceFields];
    private static readonly int[] BurstCounts = [512, 8_192, 16_384, 32_768];

    // Force-field enum indices matching ParticleEcsPlugin ("wind", "attractor", "repulsor", "vortex", "turbulence").
    private static readonly uint[] FieldKinds = [3u, 4u, 1u, 2u, 0u];

    public static ComponentDefinition<ParticleAssetsComponent> Assets => ParticleAssetsComponent.Definition;
    public static ComponentDefinition<FieldSwayComponent> FieldSway => FieldSwayComponent.Definition;
    public static ComponentDefinition Spawned { get; } = ComponentDefinition.DefineTag("stress.particles.Spawned");

    private sealed class State
    {
        public int BuiltTier = -1;
    }

    private static readonly ObjectResourceDefinition<State> StateRes =
        ResourceDefinition.DefineObject<State>("stress.particles.State", state: false);

    /// <summary>Lets every effect throw out a lot of particles at once.</summary>
    public static MessageDefinition Burst { get; } = MessageDefinition.Define("stress.particles.Burst", ComponentSchema.Empty);

    private static readonly SystemDefinition PopulateSystem = SystemDefinition.Define(
        "stress.particles.populate",
        on: CoreSchedules.Update,
        before: ["icicle.particles.step", "stress.particles.sway"],
        pinned: true,
        paramsMap: new()
        {
            ["state"] = SystemParam.Res(StateRes),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Game.Config), QueryTerm.Read(Assets)]),
            ["spawned"] = SystemParam.Query([QueryTerm.Read(Spawned)]),
            ["systems"] = SystemParam.Query([QueryTerm.Read(ParticlePlugin.ParticleSystem)]),
            ["bursts"] = SystemParam.ReadMessages(Burst),
            ["w"] = SystemParam.World(),
        },
        run: static ctx =>
        {
            var state = ctx.Resource<State>("state");
            var targetTier = -1;
            ParticleAssetsComponent handles = default;

            ctx.Query("configs").ForEach((_, row) =>
            {
                if (targetTier >= 0) return;
                targetTier = (int)row.Get(Game.Config).Tier;
                handles = row.Get(Assets);
            });
            if (targetTier < 0) return;

            var w = ctx.World;
            if (targetTier != state.BuiltTier)
            {
                var doomed = new List<Entity>();
                ctx.Query("spawned").ForEachChunk((chunk, from, to) =>
                {
                    var ents = chunk.Entities;
                    for (var i = from; i < to; i++) doomed.Add(ents[i]);
                });
                for (var i = 0; i < doomed.Count; i++)
                {
                    if (w.Alive(doomed[i])) w.Despawn(doomed[i]);
                }

                var sysCount = SystemCounts[targetTier];
                var effectHandle = targetTier switch
                {
                    0 => handles.Smoke.Value,
                    1 => handles.Medium.Value,
                    _ => handles.Unit.Value,
                };
                var ringRadius = sysCount == 1 ? 0f : sysCount == 2 ? 3.2f : 5.4f;
                for (var i = 0; i < sysCount; i++)
                {
                    var angle = (i / (float)sysCount) * MathF.Tau;
                    var pos = new Vector3(MathF.Cos(angle) * ringRadius, 0.35f, MathF.Sin(angle) * ringRadius);
                    w.Spawn(
                        Spawned.Init(),
                        CoreComponents.Transform.Init(TransformData.Identity with { Translation = pos }),
                        ParticlePlugin.ParticleSystem.Init(
                            ("effect", effectHandle),
                            ("playing", 1u),
                            ("seed", (uint)(1001 + targetTier * 100 + i))));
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
                        0u => 2.2f,  // wind
                        1u => 4.5f,  // attractor
                        2u => 3.8f,  // repulsor
                        3u => 5.2f,  // vortex
                        _ => 2.8f,   // turbulence
                    };
                    var ff = new ParticleForceFieldData
                    {
                        Kind = kind,
                        Shape = isGlobal ? 0u : 1u, // global : sphere
                        Strength = baseStrength,
                        Radius = 4.2f + band * 1.8f,
                        Falloff = 1.0f,
                        Direction = kind == 3u ? Vector3.UnitY : Vector3.Normalize(new Vector3(MathF.Cos(angle), 0.25f, MathF.Sin(angle))),
                        HalfExtents = new Vector3(2f),
                        Frequency = 0.6f + (i % 5) * 0.25f,
                        Enabled = 1u,
                    };
                    w.Spawn(
                        Spawned.Init(),
                        CoreComponents.Transform.Init(TransformData.Identity with
                        {
                            Translation = new Vector3(MathF.Cos(angle) * orbitR, baseY, MathF.Sin(angle) * orbitR),
                        }),
                        ParticleEcsPlugin.ParticleForceField.Init(in ff),
                        FieldSway.Init(new FieldSwayComponent
                        {
                            OrbitRadius = orbitR,
                            BaseY = baseY,
                            Phase = angle,
                            Speed = (i % 2 == 0 ? 1f : -1f) * (0.45f + (i % 6) * 0.14f),
                            BaseStrength = baseStrength,
                            IsGlobal = isGlobal ? 1u : 0u,
                        }));
                }

                state.BuiltTier = targetTier;
            }

            foreach (var _ in ctx.MessagesReader("bursts").Read())
            {
                var stepState = w.GetObjectResource<ParticleStepBuffer>(ParticleEcsPlugin.ParticleStepState);
                if (stepState is not null)
                {
                    var burst = BurstCounts[targetTier];
                    ctx.Query("systems").ForEach((entity, _) =>
                        stepState.QueueBurst(new PendingParticleBurst(entity, null, burst)));
                }
            }
        });

    private static readonly SystemDefinition SwaySystem = SystemDefinition.Define(
        "stress.particles.sway",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query(
                [QueryTerm.Read(FieldSway), QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(ParticlePlugin.ParticleForceField)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var t = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(FieldSway, out var swayCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol) ||
                    !chunk.TryGetColumn(ParticlePlugin.ParticleForceField, out var ffCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var sway = swayCol.Get<FieldSwayComponent>(i);
                    var angle = sway.Phase + t * sway.Speed;
                    if (sway.IsGlobal == 0u)
                    {
                        var tx = txCol.Get<TransformData>(i);
                        txCol.Set(i, tx with
                        {
                            Translation = new Vector3(
                                MathF.Cos(angle) * sway.OrbitRadius,
                                sway.BaseY + MathF.Sin(t * 1.1f + sway.Phase) * 0.9f,
                                MathF.Sin(angle) * sway.OrbitRadius),
                        });
                    }
                    var ff = ffCol.Get<ParticleForceFieldData>(i);
                    ff.Strength = sway.BaseStrength * (0.72f + 0.28f * MathF.Cos(t * 1.4f + sway.Phase));
                    if (ff.Kind != 3u)
                    {
                        ff.Direction = Vector3.Normalize(new Vector3(MathF.Cos(angle), 0.2f * MathF.Sin(angle * 0.7f), MathF.Sin(angle)));
                    }
                    ffCol.Set(i, in ff);
                }
            });
        });

    public static readonly Load Load = new()
    {
        Title = "Particles",
        Scene = "icicle.scene:gwcbhwj120",
        Light = new Lighting([0.55f, 1.0f, 0.45f], [2.4f, 2.25f, 2.05f], [0.20f, 0.26f, 0.38f], [0.08f, 0.08f, 0.09f]),
        Keys =
        [
            new("Space", "burst", Burst),
        ],
        Asks = static (_, tier) => $"{ParticleCapacities[tier]:N0} particles | {SystemCounts[tier]} effects ({SystemCounts[tier] * 2} emitters) | {ForceFieldCounts[tier]} force fields",
        Reset = static world => world.InsertObjectResource(StateRes, new State()),
        Entries = [Assets, FieldSway, Spawned, Burst, StateRes, PopulateSystem, SwaySystem],
    };
}
