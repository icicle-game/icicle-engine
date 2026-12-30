using System;
using Icicle.Core;
using Icicle.Render;

/// <summary>Turns the sky of its Entity, in radians per second.</summary>
[IcicleComponent("gallery.RotateSky")]
public partial struct RotateSky
{
    public float Speed = 0.28f;
}

/// <summary>Metals under an HDRI sky, and an alcove whose Reflection Probe shows its own walls instead.</summary>
public static class Reflections
{
    public static IDefinedEntry[] Entries => [RotateSky.Definition, RotateSkySystem];

    private static readonly SystemDefinition RotateSkySystem = SystemDefinition.Define(
        "gallery.rotateSky",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<RotateSky, Mut<SkyEnvironment>> skies) =>
        {
            foreach (var (turn, sky) in skies)
                sky.Value = sky.Value with { EnvRotation = MathF.IEEERemainder(time.Elapsed * turn.Speed, MathF.Tau) };
        });
}
