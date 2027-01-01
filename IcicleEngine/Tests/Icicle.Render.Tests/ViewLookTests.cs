using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Deferred;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render.Tests;

/// <summary>What is drawn in a View, for each View Mode and Render Path, while the Scene asks for every effect.</summary>
public sealed class ViewLookTests
{
    private static readonly StaticFrameInputs Everything = new()
    {
        DeltaTime = 0.02f,
        PostProcess = new() { AoEnabled = true, SsrEnabled = true, SsilEnabled = true, DofEnabled = true, MotionBlurEnabled = true, FogMode = FogMode.Height, VolumetricFog = true, VolumetricFogDistance = 50f },
    };

    /// <summary>The Render Paths of an App, with all that they run.</summary>
    private static readonly Dictionary<string, RenderPath> Paths =
        RenderPathEntry.All(App.Assemble([RenderPlugins.Default, DeferredPlugin.Plugin]).Registry).ToDictionary(static path => path.Id);

    private static ViewLook LookOf(RenderPath path, ViewMode mode = ViewMode.Lit, string projection = "perspective", IFrameInputs? frame = null) => ViewLook.Of(
        new CameraView
        {
            Id = "view",
            Camera = Entity.None,
            Path = path,
            Target = null!,
            Viewport = (0, 0, 64, 64),
            Projection = CameraComponents.ProjectionMatrix(new ProjectionData { Kind = projection }, 64, 64),
            Transform = [.. ViewMath.Identity3x4],
            Mode = mode,
        },
        frame ?? Everything);

    private static string Drawn(ViewLook look) => string.Join(' ', new (string Name, bool Runs)[]
    {
        ("ssao", look.AmbientOcclusion), ("fog", look.FogRange == 50f), ("ssr", look.Reflections), ("ssil", look.IndirectLight),
        ("dof", look.DepthOfField), ("motionBlur", look.MotionBlur), ("seeThrough", look.SeeThrough),
    }.Where(static effect => effect.Runs).Select(static effect => effect.Name));

    [Fact]
    public void EachViewModeHasItsOwnEffectsOnBoth3DPaths()
    {
        foreach (var path in new[] { Paths[ForwardPlusRenderer.PathId], Paths[DeferredRenderer.PathId] })
        foreach (var mode in Enum.GetValues<ViewMode>())
        {
            var drawn = mode switch
            {
                ViewMode.Lit or ViewMode.LitWireframe => "ssao fog ssr ssil dof motionBlur seeThrough",
                ViewMode.Lighting => "ssao fog seeThrough",
                ViewMode.Unlit or ViewMode.ReactiveMask => "seeThrough",
                ViewMode.GiProbes => "ssao fog",
                _ => "",
            };
            Assert.Equal($"{path.Id} {mode}: {drawn}", $"{path.Id} {mode}: {Drawn(LookOf(path, mode))}");
        }
    }

    [Fact]
    public void WhatTheRenderPathTheLensOrTheSceneLeavesOutDoesNotRun()
    {
        var path = Paths[ForwardPlusRenderer.PathId];
        Assert.Equal("ssao fog ssr ssil motionBlur seeThrough", Drawn(LookOf(path, projection: "orthographic")));
        Assert.Equal("ssao fog ssr dof motionBlur seeThrough", Drawn(LookOf(path with { Features = [.. path.Features.Except(["icicle.ssil"])] })));
        Assert.Equal("seeThrough", Drawn(LookOf(path, frame: new StaticFrameInputs { DeltaTime = 0.02f })));
        // A paused App has no time in which anything could move.
        Assert.Equal("ssao fog ssr ssil dof seeThrough", Drawn(LookOf(path, frame: new StaticFrameInputs { PostProcess = Everything.PostProcess })));

        var withoutPost = LookOf(path with { Options = Path2dRenderer.DefaultPath.Options });
        Assert.Equal((null, "seeThrough"), (withoutPost.Post, Drawn(withoutPost)));
    }
}
