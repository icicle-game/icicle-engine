using System.Numerics;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Nature;

namespace Icicle.Render.Tests;

/// <summary>Which View shows the Scene, and that all that goes by the player's eye takes that one, on an App whose pictures exist without a GPU.</summary>
public sealed class SceneViewTests
{
    private const float Apart = 1000f;

    private static readonly RenderPath[] Paths =
        [new("icicle.forwardPlus", []), new("icicle.deferred", []), new("game.path", []), new("icicle.2d", [], Kind: RenderPathKind.Scene2D), new("icicle.ui", [], Kind: RenderPathKind.Interface)];

    private static async Task<(App App, RenderViews Views, Entity[] Cameras)> StartAsync(FaultingGpuDevice device, string cameras)
    {
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default, PlantsPlugin.Instance, new PluginDefinition("game", register: [new RenderPathEntry(Paths[2])]), new PluginDefinition("icicle.testPaths", register: [new RenderPathEntry(Paths[4])])]));
        await app.StartAsync();
        var views = app.World.Resource<RenderViews>();
        DrawTo(views, device, "main");
        views.SetUpscaling("main", new UpscalingSettings("tsr"));
        var entities = new List<Entity>();
        foreach (var camera in cameras.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var (at, isImage) = (Apart * entities.Count, camera.StartsWith("image:", StringComparison.Ordinal));
            Surround(app.World, at, entities.Count + 1f);
            entities.Add(app.World.Spawn(new Transform(new(at, 0f, 0f)), new Projection(), new Camera
            {
                Path = isImage ? camera["image:".Length..] : camera,
                Target = isImage ? CameraTarget.Image : CameraTarget.Window,
                Order = entities.Count,
            }));
        }
        return (app, views, [.. entities]);
    }

    private static void DrawTo(RenderViews views, FaultingGpuDevice device, string window)
    {
        IGpuTexture Picture() => device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(320, 180), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment });
        views.Targets = new ViewTargets(new Dictionary<string, IGpuTexture>(StringComparer.Ordinal) { [window] = Picture() }, Paths, new Dictionary<int, IGpuTexture> { [0] = Picture() });
    }

    private static ResolvedViewOverride LookingFrom(float x) =>
        new(new ViewOverrideTransform([x, 0f, 0f], [0f, 0f, 0f, 1f]), new ViewOverrideProjection("perspective", 0.1f, 100f, 1f, null), Camera: null);

    /// <summary>Puts a Volume of that exposure at a place, and as many who push grass aside as may.</summary>
    private static void Surround(World world, float at, float exposure)
    {
        world.Spawn(new Transform(new(at, 0f, 0f)), new Volume(), new PostProcess { Exposure = exposure });
        for (var i = 0; i < MovingAir.MostPushers; i++) world.Spawn(new Transform(new(at, 0f, 0f)), new PlantPusher());
    }

    /// <summary>The Cameras in the order in which they draw, each with the Render Path and "image:" where it draws no window, and which of them shows the Scene.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus", 0)]
    [InlineData("image:icicle.forwardPlus icicle.forwardPlus", 1)]
    [InlineData("icicle.ui icicle.forwardPlus", 1)]
    [InlineData("icicle.2d icicle.deferred", 1)]
    [InlineData("icicle.2d game.path", 1)]
    [InlineData("image:icicle.forwardPlus icicle.ui game.path icicle.forwardPlus", 2)]
    public async Task WhatIsAroundThePlayerGoesByTheViewThatShowsTheScene(string cameras, int scene)
    {
        using var device = new FaultingGpuDevice();
        var (app, views, entities) = await StartAsync(device, cameras);
        await using var _ = app;

        app.Step(1.0 / 60.0);

        var exposure = app.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!.PostProcess!.Exposure;
        var pushers = string.Join(' ', app.World.Resource<MovingAir>().Pushers.Take(MovingAir.MostPushers).Select(static pusher => pusher.X / Apart).Distinct());
        var upscaled = string.Join(' ', views.Views.Where(static view => view.Upscaling is not null).Select(view => Array.IndexOf(entities, view.Camera)));
        Assert.Equal($"Volume {scene}, grass {scene}, upscaling {scene}", $"Volume {exposure - 1f}, grass {pushers}, upscaling {upscaled}");
        // Also what goes by the World alone, such as the ears, takes its Camera.
        Assert.True(WindowCamera.TryFind(app.World, 1, out var main));
        Assert.Equal(entities[scene], main);
    }

    /// <summary>None where there is no number.</summary>
    [Theory]
    [InlineData("icicle.2d icicle.ui", 0)]
    [InlineData("image:icicle.forwardPlus icicle.ui", 0)]
    [InlineData("icicle.2d image:icicle.forwardPlus", 1)]
    [InlineData("icicle.ui", null)]
    [InlineData("", null)]
    public async Task TheSceneMayShowIn2DOrOnlyInAnImageOrNowhere(string cameras, int? scene)
    {
        using var device = new FaultingGpuDevice();
        var (app, views, entities) = await StartAsync(device, cameras);
        await using var _ = app;

        app.Step(1.0 / 60.0);

        Assert.Equal(scene is { } at ? entities[at] : null, views.SceneView?.Camera);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("viewport")]
    public async Task AViewOverrideShowsTheSceneInPlaceOfTheCameraAndWhileTheMainWindowIsHidden(string window)
    {
        using var device = new FaultingGpuDevice();
        var (app, views, _) = await StartAsync(device, "image:icicle.forwardPlus icicle.ui game.path");
        await using var __ = app;
        DrawTo(views, device, window);
        views.SetOverride(window, LookingFrom(5f * Apart));

        app.Step(1.0 / 60.0);

        Assert.Equal((window, "game.path", 5f * Apart), (views.SceneView!.Window, views.SceneView.Path.Id, views.SceneView.Eye.X));
        Assert.Same(views.SceneView, views.SceneViewOf(window));
    }
}
