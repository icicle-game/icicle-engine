using System.Numerics;
using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Materials;

namespace Icicle.Render;

/// <summary>Where a toon character's face points: its head Joint and the head's own axes. No Shading Model reads it, so it does not change the picture.</summary>
[IcicleComponent("icicle.ToonFace")]
public partial struct ToonFace
{
    /// <summary>The head Joint. It has no effect on the picture.</summary>
    public Entity Head;
    /// <summary>The way the face looks, in the axes of the head Joint. It has no effect on the picture.</summary>
    public Vector3 Forward = new(0f, 0f, 1f);
    /// <summary>The right of the face, in the axes of the head Joint. It has no effect on the picture.</summary>
    public Vector3 Right = new(-1f, 0f, 0f);
}

/// <summary>A light direction of its own for one toon character. No Shading Model reads it, so it does not change the picture.</summary>
[IcicleComponent("icicle.ToonLight")]
public partial struct ToonLight
{
    /// <summary>The direction of the light. It has no effect on the picture.</summary>
    [IcicleField(Animatable = true)]
    public Vector3 Direction = new(0f, 1f, 0f);

    /// <summary>How much <see cref="Direction"/> takes the place of the Scene's light. It has no effect on the picture.</summary>
    [IcicleField(Min = 0f, Max = 1f, Slider = [0f, 1f], Animatable = true)]
    public float Weight;
}

/// <summary>Toon shading components (<c>icicle.ToonFace</c> and <c>icicle.ToonLight</c>).</summary>
public static class ToonComponents
{
    public static ComponentDefinition<ToonFace> ToonFace => global::Icicle.Render.ToonFace.Definition;

    public static ComponentDefinition<ToonLight> ToonLight => global::Icicle.Render.ToonLight.Definition;
}

/// <summary>
/// Registers the Shading Model <c>icicle.toon</c>, its components (<c>icicle.ToonFace</c>, <c>icicle.ToonLight</c>),
/// and the optional <c>icicle.screen_space_lines</c> contour feature.
/// </summary>
public static class ToonPlugin
{
    /// <summary>Draws Materials with toon shading; every game has it without asking.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.toon",
        requires: [ForwardPlusPlugin.Plugin],
        register:
        [
            BuiltInShadingModels.Toon,
            ToonComponents.ToonFace,
            ToonComponents.ToonLight,
            ScreenSpaceLineFeature.SettingsResource,
            RenderFeatureEntry.Define(
                ScreenSpaceLineFeature.FeatureId,
                ctx => ScreenSpaceLineFeature.Create(ctx.Session, ctx.World)),
        ]);
}
