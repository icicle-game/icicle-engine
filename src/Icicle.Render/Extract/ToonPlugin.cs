using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Materials;

namespace Icicle.Render.Extract;

/// <summary>Toon shading components (<c>icicle.ToonFace</c> and <c>icicle.ToonLight</c>).</summary>
public static class ToonComponents
{
    /// <summary>Where a toon character's face points, for face shading: its head Joint and the head's own axes.</summary>
    public static ComponentDefinition ToonFace { get; } = ComponentDefinition.Define(
        "icicle.ToonFace",
        ComponentSchema.Create(
            ("head", FieldSchema.EntityRef),
            ("forward", FieldSchema.Vec3f.Default(new[] { 0f, 0f, 1f })),
            ("right", FieldSchema.Vec3f.Default(new[] { -1f, 0f, 0f }))));

    /// <summary>A light direction that overrides the scene's for one toon character, e.g. per shot.</summary>
    public static ComponentDefinition ToonLight { get; } = ComponentDefinition.Define(
        "icicle.ToonLight",
        ComponentSchema.Create(
            ("direction", FieldSchema.Vec3f.Default(new[] { 0f, 1f, 0f }).Animatable()),
            ("weight", FieldSchema.F32.Bounds(0f, 1f).Slider(0f, 1f).Animatable())));
}

/// <summary>
/// Registers the Shading Model <c>icicle.toon</c>, its components (<c>icicle.ToonFace</c>, <c>icicle.ToonLight</c>),
/// and the optional <c>icicle.screen_space_lines</c> contour feature.
/// </summary>
public static class ToonPlugin
{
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
