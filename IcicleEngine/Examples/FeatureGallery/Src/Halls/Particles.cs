using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Particles;

/// <summary>Turns the wind of its Particle Force Field to and fro.</summary>
[IcicleComponent("gallery.WindSway")]
public partial struct WindSway
{
    public float Speed = 0.75f;
    public float Strength = 1.6f;
}

/// <summary>Eight effects that sparks, smoke, snow and debris are made of. All of it is in the <c>.vfx</c> files.</summary>
public static class Particles
{
    public static IDefinedEntry[] Entries => [WindSway.Definition, WindSwaySystem];

    private static readonly SystemDefinition WindSwaySystem = SystemDefinition.Define(
        "gallery.windSway",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<WindSway, Mut<ParticleForceField>> winds) =>
        {
            foreach (var (sway, field) in winds)
            {
                var angle = SimMath.Sin(time.Elapsed * sway.Speed) * 0.9f;
                field.Value = field.Value with
                {
                    Direction = new Vector3(SimMath.Cos(angle), 0.12f, SimMath.Sin(angle)),
                    Strength = sway.Strength * (0.7f + 0.3f * SimMath.Cos(time.Elapsed * sway.Speed * 1.5f)),
                };
            }
        });
}
