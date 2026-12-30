using System.Numerics;
using Icicle.Core;

namespace Icicle.Render.Tests;

public sealed class ConsoleRenderVariablesTests
{
    private static async Task<App> StartAsync()
    {
        var app = App.Create(new AppOptions([RenderPlugins.Default, DevConsolePlugin.Instance]));
        await app.StartAsync();
        return app;
    }

    private static string Run(App app, string line) =>
        string.Join("\n", app.World.GetObjectResource(DevConsole.Resource)!.Run(line).Select(static l => (l.IsError ? "! " : "") + l.Text));

    private static Entity Spawn(App app, ComponentDefinition component, params (string, object?)[] fields)
    {
        var entity = app.World.Spawn();
        app.World.Insert(entity, component.Init(fields));
        return entity;
    }

    [Fact]
    public async Task WhatIsSetLiesOverThePostProcessOfTheSceneAndNotInIt()
    {
        await using var app = await StartAsync();
        var post = Spawn(app, LightingComponents.PostProcess, ("exposure", 0.5f), ("bloomEnabled", 1u), ("tonemap", "aces"));
        var hash = WorldHasher.Compute(app.World).Hash;
        Assert.Equal("render.exposure = 0.5\n  a number from -10 to 10, default 0\n  Brightness of the picture in stops: each 1 more doubles it. It also applies on top of AutoExposure.", Run(app, "render.exposure"));
        Assert.Equal("render.exposure = 2\nrender.bloomEnabled = 0\nrender.gradeShadows = 1 0.5 0.25", Run(app, "render.exposure 2; render.bloomEnabled off; render.gradeShadows 1 0.5 0.25"));

        var drawn = LightingComponents.ExtractFromWorld(app.World).PostProcess!;
        Assert.Equal((2f, false, new Vector3(1f, 0.5f, 0.25f)), (drawn.Exposure, drawn.BloomEnabled, drawn.GradeShadows));
        // What is not set here still comes from the Scene.
        Assert.Equal(TonemapOperator.Aces, drawn.Tonemap);
        Assert.Equal(0.5f, app.World.Get(post, LightingComponents.PostProcess)!["exposure"]);
        Assert.Equal(hash, WorldHasher.Compute(app.World).Hash);

        Assert.Equal("render.exposure = 0.5", Run(app, "reset render.exposure"));
        Assert.Equal(0.5f, LightingComponents.ExtractFromWorld(app.World).PostProcess!.Exposure);
    }

    [Fact]
    public async Task AVolumeIsUnderWhatIsSet()
    {
        await using var app = await StartAsync();
        Spawn(app, LightingComponents.PostProcess, ("exposure", 0.5f));
        var volume = Spawn(app, LightingComponents.PostProcess, ("exposure", 3f), ("vignetteIntensity", 0.4f));
        app.World.Insert(volume, VolumeComponents.Volume.Init(("priority", 1)));
        Assert.StartsWith("render.exposure = 3", Run(app, "render.exposure"), StringComparison.Ordinal);
        Run(app, "render.exposure -1");
        var drawn = LightingComponents.ExtractFromWorld(app.World).PostProcess!;
        Assert.Equal((-1f, 0.4f), (drawn.Exposure, drawn.VignetteIntensity));
    }

    [Fact]
    public async Task ASceneWithoutPostProcessTakesTheDefaultsUnderWhatIsSet()
    {
        await using var app = await StartAsync();
        Assert.Null(LightingComponents.ExtractFromWorld(app.World).PostProcess);
        Assert.StartsWith("render.bloomIntensity = 0.35", Run(app, "render.bloomIntensity"), StringComparison.Ordinal);
        Run(app, "render.bloomEnabled 1");
        Assert.Equal((true, 0.35f), (LightingComponents.ExtractFromWorld(app.World).PostProcess!.BloomEnabled, LightingComponents.ExtractFromWorld(app.World).PostProcess!.BloomIntensity));
        Run(app, "reset all");
        Assert.Null(LightingComponents.ExtractFromWorld(app.World).PostProcess);
    }

    [Fact]
    public async Task TheSkyAndTheSunAreSetForDrawingButNotForALightmapBake()
    {
        await using var app = await StartAsync();
        Spawn(app, LightingComponents.SkyEnvironment, ("ambientIntensity", 2f));
        Spawn(app, LightingComponents.DirectionalLight, ("intensity", 4f), ("shadowDistance", 80f));
        Spawn(app, LightingComponents.DirectionalLight, ("intensity", 1f));
        app.Step(0.01);
        Assert.Equal(
            "render.sky.ambientIntensity = 0.5\nrender.sun.intensity = 10\nrender.sun.shadowDistance = 30\nrender.sun.virtualShadows = 1",
            Run(app, "render.sky.ambientIntensity 0.5; render.sun.intensity 10; render.sun.shadowDistance 30; render.sun.virtualShadows on"));

        var drawn = LightingComponents.ReadIllumination(app.World, static () => Vector3.Zero);
        Assert.Equal(0.5f, drawn.Sky!.AmbientIntensity);
        Assert.Equal((new Vector3(10f), 30f, true), (drawn.Lights[0].Color, drawn.Lights[0].SunShadow!.Distance, drawn.Lights[0].SunShadow!.Virtual));
        // Another directional light is not the sun.
        Assert.Equal(new Vector3(1f), drawn.Lights[1].Color);

        var baked = LightingComponents.ReadIllumination(app.World, viewpoint: null);
        Assert.Equal((2f, new Vector3(4f)), (baked.Sky!.AmbientIntensity, baked.Lights[0].Color));

        Assert.Equal("render.sun.intensity = 4", Run(app, "reset render.sun.intensity"));
    }

    [Fact]
    public async Task GlobalIlluminationIsSetWithoutChangingTheResourceOfTheScene()
    {
        await using var app = await StartAsync();
        Assert.StartsWith("gi.enabled = false", Run(app, "gi.enabled"), StringComparison.Ordinal);
        Run(app, "gi.enabled on; gi.preset high; gi.bounceIntensity 0.25");
        var used = GiResources.Read(app.World);
        Assert.Equal((true, GiPreset.High, 0.25f), (used.Enabled, used.Preset, used.BounceIntensity));
        Assert.False(app.World.Resource<GlobalIllumination>().Enabled);
    }

    [Fact]
    public async Task TheViewModeAndTheUpscalerOfTheWindowAreSet()
    {
        await using var app = await StartAsync();
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        Assert.Equal("render.viewMode = unlit", Run(app, "render.viewMode unlit"));
        Assert.Equal(ViewMode.Unlit, views.WindowMode("main"));
        Assert.Equal("render.viewMode = lit", Run(app, "reset render.viewMode"));

        var own = new UpscalingSettings("tsr", UpscaleQuality.Balanced, 0.4f, 0.7f);
        views.SetUpscaling("main", own);
        app.Step(0.01);
        Assert.StartsWith("render.upscaler = tsr\n  auto, none, tsr, ", Run(app, "render.upscaler"), StringComparison.Ordinal);
        // The scale of a quality, until another is set.
        Assert.StartsWith("render.renderScale = 0.5\n", Run(app, "render.upscaleQuality performance; reset render.upscaleQuality; render.upscaleQuality performance; render.renderScale").Split('\n', 4)[3], StringComparison.Ordinal);
        Assert.Equal("render.renderScale = 0.6", Run(app, "render.renderScale 0.6"));
        Assert.Equal(own with { Quality = UpscaleQuality.Performance, RenderScale = 0.6f }, views.UpscalingOf("main"));
        Run(app, "render.upscaler none");
        Assert.Null(views.UpscalingOf("main"));
        Assert.StartsWith("! Upscaler \"dlss\" is unavailable.", Run(app, "render.upscaler dlss"), StringComparison.Ordinal);
        Assert.DoesNotContain("!", Run(app, "reset all"), StringComparison.Ordinal);
        Assert.Equal(own, views.UpscalingOf("main"));
        Assert.Equal(own, views.UpscalingSetting("main"));
    }

    [Fact]
    public async Task AChangeBringsTheFramesThatEffectsNeedToSettleAgain()
    {
        await using var app = await StartAsync();
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        app.Step(0);
        bool Frame()
        {
            views.StepStarted(app.World);
            views.NeedsFramesToConverge(4);
            return views.FrameRendered(app.World);
        }
        for (var i = 0; i < 20 && Frame(); i++) { }
        Assert.False(Frame());
        Run(app, "render.sun.intensity 0");
        Assert.True(Frame());
        for (var i = 0; i < 20 && Frame(); i++) { }
        Run(app, "reset all");
        Assert.True(Frame());
    }
}
