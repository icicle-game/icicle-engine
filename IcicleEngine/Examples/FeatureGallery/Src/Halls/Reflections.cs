using System;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Turns the sky of its Entity, in radians per second.</summary>
[IcicleComponent("gallery.RotateSky")]
public partial struct RotateSkyComponent
{
    [IcicleField(Default = 0.28f)] public float Speed;
}

/// <summary>Metals under an HDRI sky, and an alcove whose Reflection Probe shows its own walls instead.</summary>
public static class Reflections
{
    public static IDefinedEntry[] Entries => [RotateSkyComponent.Definition, RotateSkySystem];

    private static readonly SystemDefinition RotateSkySystem = SystemDefinition.Define(
        "gallery.rotateSky",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["skies"] = SystemParam.Query([QueryTerm.Read(RotateSkyComponent.Definition), QueryTerm.Write(LightingComponents.SkyEnvironment)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("skies").ForEach((_, row) => row.SetField(LightingComponents.SkyEnvironment, "envRotation",
                MathF.IEEERemainder(elapsed * row.Get(RotateSkyComponent.Definition).Speed, MathF.Tau)));
        });
}
