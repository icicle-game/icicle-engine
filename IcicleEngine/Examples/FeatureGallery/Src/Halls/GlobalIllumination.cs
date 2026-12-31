using System;
using System.Numerics;
using Icicle.Core;

/// <summary>Slides its Entity back and forth along the world X axis, so that the light in the room keeps changing.</summary>
[IcicleComponent("gallery.Slide")]
public partial struct Slide
{
    public float OriginX;
    public float Amplitude = 1.35f;
    public float Speed = 0.9f;
}

/// <summary>A room whose red and green walls color everything in it. What bounces is set in the Scene, not here.</summary>
public static class GlobalIllumination
{
    public static IDefinedEntry[] Entries => [Slide.Definition, SlideSystem];

    private static readonly SystemDefinition SlideSystem = SystemDefinition.Define(
        "gallery.slide",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Slide, Mut<Transform>> sliding) =>
        {
            foreach (var (slide, at) in sliding)
                at.Value = at.Value with { Translation = at.Value.Translation with { X = slide.OriginX + SimMath.Sin(time.Elapsed * slide.Speed) * slide.Amplitude } };
        });
}
