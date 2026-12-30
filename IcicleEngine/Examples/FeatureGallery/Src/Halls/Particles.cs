using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Particles;

/// <summary>Turns the wind of its Particle Force Field to and fro.</summary>
[IcicleComponent("gallery.WindSway")]
public partial struct WindSwayComponent
{
    [IcicleField(Default = 0.75f)] public float Speed;
    [IcicleField(Default = 1.6f)] public float Strength;
}

/// <summary>Eight effects that sparks, smoke, snow and debris are made of. All of it is in the <c>.vfx</c> files.</summary>
public static class Particles
{
    public static IDefinedEntry[] Entries => [WindSwayComponent.Definition, WindSwaySystem];

    private static readonly SystemDefinition WindSwaySystem = SystemDefinition.Define(
        "gallery.windSway",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["winds"] = SystemParam.Query([QueryTerm.Read(WindSwayComponent.Definition), QueryTerm.Write(ParticleEcsPlugin.ParticleForceField)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("winds").ForEach((_, row) =>
            {
                var (sway, wind) = (row.Get(WindSwayComponent.Definition), row.Get(ParticleEcsPlugin.ParticleForceField));
                var angle = MathF.Sin(elapsed * sway.Speed) * 0.9f;
                wind.Direction = new Vector3(MathF.Cos(angle), 0.12f, MathF.Sin(angle));
                wind.Strength = sway.Strength * (0.7f + 0.3f * MathF.Cos(elapsed * sway.Speed * 1.5f));
                row.Set(ParticleEcsPlugin.ParticleForceField, wind);
            });
        });
}
