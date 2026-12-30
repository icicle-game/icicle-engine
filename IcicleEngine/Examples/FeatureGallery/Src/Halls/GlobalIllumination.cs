using System;
using System.Numerics;
using Icicle.Core;

/// <summary>Slides its Entity back and forth along the world X axis, so that the light in the room keeps changing.</summary>
[IcicleComponent("gallery.Slide")]
public partial struct SlideComponent
{
    public float OriginX;
    [IcicleField(Default = 1.35f)] public float Amplitude;
    [IcicleField(Default = 0.9f)] public float Speed;
}

/// <summary>A room whose red and green walls color everything in it. What bounces is set in the Scene, not here.</summary>
public static class GlobalIllumination
{
    public static IDefinedEntry[] Entries => [SlideComponent.Definition, SlideSystem];

    private static readonly SystemDefinition SlideSystem = SystemDefinition.Define(
        "gallery.slide",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["sliding"] = SystemParam.Query([QueryTerm.Read(SlideComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("sliding").ForEach((_, row) =>
            {
                var (slide, at) = (row.Get(SlideComponent.Definition), row.Get(CoreComponents.Transform));
                row.Set(CoreComponents.Transform, at with { Translation = at.Translation with { X = slide.OriginX + MathF.Sin(elapsed * slide.Speed) * slide.Amplitude } });
            });
        });
}
