using System.Runtime.CompilerServices;
using Icicle.Gpu;
using Icicle.Render.Fog;

namespace Icicle.Render.Features;

/// <summary>
/// What a View shows of the Scene besides its solid surfaces. It is decided once for each time the View is drawn, from its View Mode, its
/// Render Path and the settings of the Scene, so a Render Feature and those that prepare for it always agree on whether it runs.
/// </summary>
public sealed record ViewLook
{
    private static readonly ConditionalWeakTable<ViewContext, ViewLook> Decided = new();

    /// <summary>The settings of the Scene for the finished picture; null where there are none, and where the Render Path leaves them out.</summary>
    public PostProcessSettings? Post { get; private init; }

    public bool AmbientOcclusion { get; private init; }

    /// <summary>Reflections of what is in the picture.</summary>
    public bool Reflections { get; private init; }

    /// <summary>Light that what is in the picture throws on its surroundings.</summary>
    public bool IndirectLight { get; private init; }

    /// <summary>How many meters the froxels of the fog reach; 0 without any, also while their shader still compiles: the height fog alone then fills in.</summary>
    public float FogRange { get; private init; }

    public bool DepthOfField { get; private init; }

    public bool MotionBlur { get; private init; }

    /// <summary>Glass, water and particles.</summary>
    public bool SeeThrough { get; private init; }

    public static ViewLook Of(ViewContext context, IFrameInputs? frame, GpuSession session) =>
        Decided.TryGetValue(context, out var look) ? look : Decide(context, frame, session);

    // Apart, so that asking again allocates nothing.
    private static ViewLook Decide(ViewContext context, IFrameInputs? frame, GpuSession session) =>
        Decided.GetValue(context, _ =>
        {
            var look = Of(CameraView.FromContext(context), frame);
            return look.FogRange > 0f && !VolumetricFog.IsReady(session) ? look with { FogRange = 0f } : look;
        });

    /// <summary>The same as if every shader were ready.</summary>
    internal static ViewLook Of(CameraView view, IFrameInputs? frame)
    {
        var (mode, post) = (view.Mode, view.Path.Options?.GetValueOrDefault("postProcess") is false ? null : frame?.PostProcess);
        bool Runs(string feature) => view.Path.Features.Contains(feature, StringComparer.Ordinal);
        var isFinished = mode is ViewMode.Lit or ViewMode.LitWireframe;
        var isShaded = isFinished || mode is ViewMode.Lighting or ViewMode.GiProbes;
        return new()
        {
            Post = post,
            AmbientOcclusion = isShaded && post is { AoEnabled: true } && Runs(AoFeature.FeatureId),
            Reflections = isFinished && post is { SsrEnabled: true, SsrIntensity: > 0f, SsrMaxRoughness: > 0f } && Runs(ScreenReflections.FeatureId),
            IndirectLight = isFinished && post is { SsilEnabled: true, SsilIntensity: > 0f } && Runs(ScreenLight.FeatureId),
            FogRange = isShaded && post is { VolumetricFog: true } && (post.FogMode == FogMode.Height || frame!.FogVolumes.Length > 0) && Runs(VolumetricFog.FeatureId)
                ? post.VolumetricFogDistance
                : 0f,
            DepthOfField = isFinished && post is { DofEnabled: true, DofBlurScale: > 0f } && !view.IsOrthographic && Runs(Features.DepthOfField.FeatureId),
            MotionBlur = isFinished && post is { MotionBlurEnabled: true, MotionBlurShutter: > 0f } && frame!.DeltaTime > 0f && Runs(Features.MotionBlur.FeatureId),
            SeeThrough = isFinished || mode is ViewMode.Unlit or ViewMode.Lighting or ViewMode.ReactiveMask,
        };
    }
}
