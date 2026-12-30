using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Materials;

namespace Icicle.Render;

/// <summary>Registers the Shading Model <c>icicle.toon</c> and the optional <c>icicle.screen_space_lines</c> contour feature.</summary>
public static class ToonPlugin
{
    /// <summary>Draws Materials with toon shading; every game has it without asking.</summary>
    public static PluginDefinition Plugin { get; } = new(
        "icicle.toon",
        requires: [ForwardPlusPlugin.Plugin],
        register:
        [
            BuiltInShadingModels.Toon,
            ScreenSpaceLineFeature.SettingsResource,
            RenderFeatureEntry.Define(
                ScreenSpaceLineFeature.FeatureId,
                ctx => ScreenSpaceLineFeature.Create(ctx.Session, ctx.World)),
        ]);
}
