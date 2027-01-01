using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;

namespace Icicle.Render.Tests;

/// <summary>The Window and View methods over the protocol, on an App whose Windows exist without a GPU.</summary>
public sealed class ViewMethodTests
{
    /// <summary>Params, with POSE and LENS standing for a valid transform and projection.</summary>
    private static JsonObject Params(string json) => JsonNode.Parse(json
        .Replace("POSE", """{"translation":[0,0,5],"rotation":[0,0,0,1]}""", StringComparison.Ordinal)
        .Replace("LENS", """{"kind":"perspective","fovY":1.0,"near":0.1,"far":100}""", StringComparison.Ordinal))!.AsObject();

    private static async Task<(App App, ProtocolClient Client)> StartAsync(AppMode mode = AppMode.Play)
    {
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderViewsPlugin.Plugin], Mode: mode));
        await app.StartAsync();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.WindowSummariesProvider = static () =>
            new Dictionary<string, WindowSummary>(StringComparer.Ordinal)
            {
                ["main"] = new(320, 180, true, false),
                ["viewport"] = new(320, 180, true, false),
            };
        app.World.Spawn([
            new ComponentInit(CoreComponents.SceneId, "eye"),
            .. CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = "icicle.forwardPlus" }),
        ]);
        app.World.Spawn(new ComponentInit(CoreComponents.SceneId, "rock"));
        return (app, new ProtocolClient(app.Inspection.CreateHandler()));
    }

    private static async Task<JsonObject> WindowAsync(ProtocolClient client, string id) =>
        (await client.CallAsync("render.view_info"))!["windows"]!.AsArray().Single(w => w!["id"]!.GetValue<string>() == id)!.AsObject();

    [Theory]
    [InlineData("render.set_view_override", """{"override":{"transform":POSE,"projection":{"kind":"perspective","fovY":1.0,"far":100}}}""", "override.projection.near")]
    [InlineData("render.set_view_override", """{"override":{"transform":POSE,"projection":{"kind":"perspective","fovY":1.0,"near":0.1}}}""", "override.projection.far")]
    [InlineData("render.set_view_override", """{"override":{"transform":POSE,"projection":{"kind":"perspective","near":5,"far":5}}}""", "override.projection.far")]
    [InlineData("render.set_view_override", """{"override":{"transform":POSE,"projection":{"kind":"fisheye","near":0.1,"far":100}}}""", "override.projection.kind")]
    [InlineData("render.set_view_override", """{"override":{"transform":{"translation":[0,0],"rotation":[0,0,0,1]},"projection":LENS}}""", "override.transform.translation")]
    [InlineData("render.set_view_override", """{"override":{"camera":"rock","transform":POSE,"projection":LENS}}""", "override.camera")]
    [InlineData("render.set_view_override", """{"window":"viewport","override":{"camera":"eye","transform":POSE,"projection":LENS}}""", "override.camera")]
    [InlineData("render.set_view_override", "{}", "override")]
    [InlineData("render.set_view_mode", """{"mode":"depth","camera":"rock"}""", "camera")]
    [InlineData("render.set_view_mode", """{"mode":"depth","window":"viewport","camera":"eye"}""", "camera")]
    [InlineData("render.set_upscaling", """{"enabled":true,"camera":"rock"}""", "camera")]
    [InlineData("render.set_upscaling", """{"enabled":true,"window":"viewport","camera":"eye"}""", "camera")]
    [InlineData("render.set_upscaling", """{"enabled":true,"quality":"ultra"}""", "quality")]
    [InlineData("render.set_upscaling", """{"enabled":true,"backend":"dsls"}""", "backend")]
    [InlineData("render.set_upscaling", """{"backend":"tsr"}""", "enabled")]
    [InlineData("render.set_grid", """{"grid":{"plane":"zz"}}""", "grid.plane")]
    [InlineData("render.set_grid", """{"grid":{"plane":"xz","cell":0}}""", "grid.cell")]
    [InlineData("render.set_grid", """{"grid":{"plane":"xz","subdivisions":1}}""", "grid.subdivisions")]
    [InlineData("render.set_grid", """{"grid":{"plane":"xz","spacing":2}}""", "grid.spacing")]
    [InlineData("render.set_grid", "{}", "grid")]
    public async Task AWrongParamIsRefusedByItsPathAndChangesNothing(string method, string parameters, string path)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        var before = (await client.CallAsync("render.view_info"))!.ToJsonString();

        var refused = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, Params(parameters)));

        Assert.Equal(IcicleErrorCodes.InvalidParams, refused.Code);
        Assert.Contains($"\"{path}\"", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, (await client.CallAsync("render.view_info"))!.ToJsonString());
    }

    [Fact]
    public async Task TheGridIsReportedAsItWasAskedForWithItsDefaultsFilledIn()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        Assert.Null((await WindowAsync(client, "main"))["grid"]);

        await client.CallAsync("render.set_grid", Params("""{"grid":{"plane":"xy"}}"""));
        await client.CallAsync("render.set_grid", Params("""{"window":"viewport","grid":{"plane":"yz","cell":0.5,"subdivisions":4}}"""));
        Assert.Equal("""{"plane":"xy","cell":1,"subdivisions":10}""", (await WindowAsync(client, "main"))["grid"]!.ToJsonString());
        Assert.Equal("""{"plane":"yz","cell":0.5,"subdivisions":4}""", (await WindowAsync(client, "viewport"))["grid"]!.ToJsonString());

        await client.CallAsync("render.set_grid", new JsonObject { ["grid"] = null });
        Assert.True((await WindowAsync(client, "main")).TryGetPropertyValue("grid", out var cleared));
        Assert.Null(cleared);
    }

    [Fact]
    public async Task EachWindowReportsTheUpscalingAskedOfItAndIsOffUntilThen()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        const string off = """{"enabled":false,"backend":"auto","quality":"quality","sharpness":0}""";
        Assert.Equal(off, (await WindowAsync(client, "main"))["upscaling"]!.ToJsonString());

        await client.CallAsync("render.set_upscaling", Params(
            """{"enabled":true,"backend":"tsr","quality":"ultraPerformance","renderScale":0.5,"sharpness":0.25}"""));
        Assert.Equal(
            """{"enabled":true,"backend":"tsr","quality":"ultraPerformance","sharpness":0.25,"renderScale":0.5}""",
            (await WindowAsync(client, "main"))["upscaling"]!.ToJsonString());
        Assert.Equal(off, (await WindowAsync(client, "viewport"))["upscaling"]!.ToJsonString());

        await client.CallAsync("render.set_upscaling", new JsonObject { ["enabled"] = false });
        Assert.Equal(off, (await WindowAsync(client, "main"))["upscaling"]!.ToJsonString());
    }

    [Fact]
    public async Task ACameraOfTheMainWindowTakesAModeAndAnOverride()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        await client.CallAsync("render.set_view_mode", Params("""{"mode":"depth","camera":"eye"}"""));
        await client.CallAsync("render.set_view_override", Params(
            """{"override":{"camera":"eye","transform":POSE,"projection":LENS}}"""));
        Assert.True((await WindowAsync(client, "main"))["overridden"]!.GetValue<bool>());
        await client.CallAsync("render.set_view_override", new JsonObject { ["override"] = null });
        Assert.False((await WindowAsync(client, "main"))["overridden"]!.GetValue<bool>());
    }

    [Fact]
    public async Task WhatIsSetForACameraGoesWithItSoAnEntityGivenACameraAgainStartsFresh()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var device = new FaultingGpuDevice();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Targets = new ViewTargets(
            new Dictionary<string, IGpuTexture>(StringComparer.Ordinal)
            {
                ["main"] = device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(320, 180), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment }),
            },
            [new RenderPath("icicle.forwardPlus", [])]);
        async Task<string> MainAsync()
        {
            app.Step(0);
            var view = Assert.Single((await client.CallAsync("render.view_info"))!["views"]!.AsArray())!;
            return $"{view["mode"]} {view["upscaler"]?["backend"]} {(await WindowAsync(client, "main"))["overridden"]}";
        }
        var eye = ValueCodec.ResolveEntity(app.World, "eye", "camera");
        await client.CallAsync("render.set_view_mode", Params("""{"mode":"depth","camera":"eye"}"""));
        await client.CallAsync("render.set_upscaling", Params("""{"enabled":true,"backend":"tsr","camera":"eye"}"""));
        await client.CallAsync("render.set_view_override", Params("""{"override":{"camera":"eye","transform":POSE,"projection":LENS}}"""));
        Assert.Equal("depth tsr true", await MainAsync());

        var camera = app.World.Get(eye, CameraComponents.Camera);
        app.World.Remove(eye, CameraComponents.Camera);
        app.Step(0);
        app.World.Insert(eye, CameraComponents.Camera, camera);

        Assert.Equal("lit  false", await MainAsync());
    }

    [Fact]
    public async Task ACameraThatNamesNoRenderPathDrawsIn3D()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var device = new FaultingGpuDevice();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Targets = new ViewTargets(
            new Dictionary<string, IGpuTexture>(StringComparer.Ordinal)
            {
                ["main"] = device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(320, 180), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment }),
            },
            [new RenderPath("icicle.2d", [], Kind: RenderPathKind.Scene2D), new RenderPath("icicle.forwardPlus", [])]);
        app.World.Set(ValueCodec.ResolveEntity(app.World, "eye", "camera"), new Camera());

        app.Step(0);

        var view = Assert.Single((await client.CallAsync("render.view_info"))!["views"]!.AsArray())!;
        Assert.Equal("icicle.forwardPlus", view["path"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("icicle.forwardPlus", "icicle.deferred")]
    [InlineData("game.path", "icicle.deferred")]
    [InlineData("game.triangles", "game.triangles")]
    [InlineData("icicle.2d", "icicle.2d")]
    public async Task AViewOfTheTrianglesIsDrawnByAPathThatKnowsThem(string path, string drawn)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var device = new FaultingGpuDevice();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Targets = new ViewTargets(
            new Dictionary<string, IGpuTexture>(StringComparer.Ordinal)
            {
                ["main"] = device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(320, 180), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment }),
            },
            [
                new RenderPath("icicle.forwardPlus", []), new RenderPath("icicle.deferred", ["icicle.visRaster"]), new RenderPath("game.path", []),
                new RenderPath("game.triangles", ["icicle.visRaster"]), new RenderPath("icicle.2d", [], Kind: RenderPathKind.Scene2D),
            ]);
        app.World.Set(ValueCodec.ResolveEntity(app.World, "eye", "camera"), new Camera { Path = path });

        await client.CallAsync("render.set_view_mode", Params("""{"mode":"triangles"}"""));
        app.Step(0);

        var view = Assert.Single((await client.CallAsync("render.view_info"))!["views"]!.AsArray())!;
        Assert.Equal(drawn, view["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACameraOfOnePlayerDrawsOnlyWhereThatPlayerIs()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var device = new FaultingGpuDevice();
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Targets = new ViewTargets(
            new Dictionary<string, IGpuTexture>(StringComparer.Ordinal)
            {
                ["main"] = device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(320, 180), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment }),
            },
            [new RenderPath("icicle.forwardPlus", [])]);
        var forAll = ValueCodec.ResolveEntity(app.World, "eye", "camera");
        var (one, two) = (app.World.Spawn(new Transform(), new Projection(), new Camera { Player = 1 }), app.World.Spawn(new Transform(), new Projection(), new Camera { Player = 2 }));
        async Task<ulong[]> DrawnAsync(uint player)
        {
            app.World.Resource<LocalPlayer>().Number = player;
            app.Step(0);
            return [.. (await client.CallAsync("render.view_info"))!["views"]!.AsArray().Select(static view => ValueCodec.TryDecodeEntityId(view!["camera"], out var entity) ? entity.Raw : 0).Order()];
        }

        Assert.Equal([forAll.Raw, one.Raw], await DrawnAsync(1));
        Assert.Equal([forAll.Raw, two.Raw], await DrawnAsync(2));
        app.World.Despawn(forAll);
        Assert.True(WindowCamera.TryFind(app.World, app.World.Resource<LocalPlayer>(), out var mine, out var _));
        Assert.Equal(two, mine);
        // What all machines work out in the same way does not go by who sits here.
        Assert.True(WindowCamera.TryFind(app.World, null, out var same, out var _));
        Assert.Equal(one, same);
    }

    [Fact]
    public async Task EveryWindowIsScaledUpAsTheProjectSaysUntilItIsAskedOtherwise()
    {
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default],
            Configure: new Dictionary<string, JsonObject> { ["icicle.render"] = new() { ["upscaler"] = "tsr", ["quality"] = "performance", ["sharpness"] = 0.25 } }));
        await app.StartAsync();
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        var projects = new UpscalingSettings("tsr", UpscaleQuality.Performance, 0.25f);
        Assert.Equal((projects, projects), (views.UpscalingSetting("main"), views.UpscalingSetting("viewport")));

        views.SetUpscaling("main", null);
        Assert.Equal((null, projects), (views.UpscalingSetting("main"), views.UpscalingSetting("viewport")));

        // One that only some GPUs have would end the Game on the others.
        var refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var other = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Configure: new Dictionary<string, JsonObject> { ["icicle.render"] = new() { ["upscaler"] = "dlss" } }));
            await other.StartAsync();
        });
        Assert.Contains("upscaler", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGameThatAsksForAnUpscalerTheGpuLacksOrForACameraOfAnotherWindowIsTold()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        var before = (await client.CallAsync("render.view_info"))!.ToJsonString();
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        var eye = ValueCodec.ResolveEntity(app.World, "eye", "camera");

        var lacking = Assert.Throws<IcicleError>(() => views.SetUpscaling("main", new UpscalingSettings("dlss")));
        Assert.Contains("Upscaler \"dlss\" is unavailable", lacking.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => views.SetUpscaling("viewport", new UpscalingSettings("tsr"), eye));
        Assert.Throws<ArgumentException>(() => views.SetMode("viewport", ViewMode.Depth, eye));

        Assert.Equal(before, (await client.CallAsync("render.view_info"))!.ToJsonString());
    }

    [Theory]
    [InlineData("icicle.2d", "icicle.2d")]
    [InlineData("icicle.2d icicle.ui", "icicle.2d icicle.ui")]
    [InlineData("icicle.ui icicle.2d", "icicle.2d")]
    [InlineData("icicle.2d icicle.forwardPlus", "icicle.forwardPlus")]
    [InlineData("icicle.deferred", "icicle.deferred")]
    [InlineData("game.path icicle.ui", "game.path icicle.ui")]
    [InlineData("icicle.ui", "icicle.forwardPlus icicle.ui")]
    [InlineData("", "icicle.forwardPlus")]
    public async Task AWindowWithoutACameraIsDrawnTheWayTheSceneIsWhileTheMainWindowIsHidden(string cameras, string paths)
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        using var device = new FaultingGpuDevice();
        var views = WithoutACamera(app, device, null, (320, 180), cameras);

        app.Step(0);

        Assert.Equal(paths.Split(' '), views.Views.Select(static view => view.Path.Id));
        Assert.All(views.Views, static view => Assert.Equal(("viewport", (0, 0, 320, 180)), (view.Window!, view.Viewport)));
        Assert.Equal([true, .. Enumerable.Repeat(false, views.Views.Count - 1)], views.Views.Select(view => views.IsOverridden(view.Id)));
    }

    [Fact]
    public async Task AWindowWithoutACameraHasTheBackgroundOfTheScene()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        using var device = new FaultingGpuDevice();
        var views = WithoutACamera(app, device, (320, 180), (320, 180), "");
        float[] Background() => views.Views.Single(static view => view.Window == "viewport").ClearColor!;

        var camera = app.World.Spawn(new Transform(), new Projection(), new Camera { Clear = CameraClear.Color, ClearColor = new(0.1f, 0.2f, 0.3f, 1f) });
        app.Step(0);
        Assert.Equal([0.1f, 0.2f, 0.3f, 1f], Background());

        app.World.Set(camera, new Camera { Clear = CameraClear.None, ClearColor = new(0.1f, 0.2f, 0.3f, 1f) });
        app.Step(0);
        Assert.Equal([0f, 0f, 0f, 1f], Background());
    }

    [Fact]
    public async Task TheInterfaceOfAGameFitsIntoAnotherWindowTheWayTheMainOneLaysItOut()
    {
        var (app, _) = await StartAsync();
        await using var __ = app;
        using var device = new FaultingGpuDevice();
        var views = WithoutACamera(app, device, (320, 160), (160, 160), "icicle.forwardPlus");
        app.World.Spawn(CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = "icicle.ui", ["order"] = 1, ["viewport"] = new[] { 0.5f, 0f, 0.5f, 1f } }));
        app.Step(0);

        var shown = views.Views.Where(static view => view.Path.Id == "icicle.ui").ToArray();
        Assert.Equal(["main", "viewport"], shown.Select(static view => view.Window));
        Assert.Equal([(160, 0, 160, 160), (80, 40, 80, 80)], shown.Select(static view => view.Viewport));
        Assert.Equal([null, (160, 160)], shown.Select(static view => view.LaidOutFor));
    }

    [Fact]
    public async Task EachViewTellsWhatItDrawsAndWhetherItShowsTheSceneInItsWindow()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var device = new FaultingGpuDevice();
        WithoutACamera(app, device, (320, 180), (320, 180), "icicle.2d game.path icicle.ui");

        app.Step(0);

        Assert.Equal(
            ["main 2d false", "main 3d true", "main interface false", "viewport 3d true", "viewport interface false"],
            (await client.CallAsync("render.view_info"))!["views"]!.AsArray().Select(static view => $"{view!["window"]} {view["kind"]} {view["showsScene"]}"));
    }

    [Fact]
    public async Task OnlyTheMainWindowShowsTheInterfaceWhileAGameIsEdited()
    {
        var (app, _) = await StartAsync(AppMode.Edit);
        await using var __ = app;
        using var device = new FaultingGpuDevice();
        var views = WithoutACamera(app, device, (320, 180), (320, 180), "icicle.2d icicle.ui");

        app.Step(0);

        Assert.Equal([("main", "icicle.2d"), ("main", "icicle.ui"), ("viewport", "icicle.2d")], views.Views.Select(static view => (view.Window!, view.Path.Id)));
    }

    /// <summary>Gives the Window "viewport" a View Override; the main Window is hidden without a size. The Scene has <paramref name="cameras"/>, in the order in which they draw.</summary>
    private static RenderViews WithoutACamera(App app, FaultingGpuDevice device, (uint Width, uint Height)? main, (uint Width, uint Height) viewport, string cameras)
    {
        IGpuTexture Picture((uint Width, uint Height) size) =>
            device.CreateTexture(new GpuTextureDescriptor { Size = new GpuExtent3D(size.Width, size.Height), Format = GpuTextureFormat.Rgba8Unorm, Usage = GpuTextureUsage.RenderAttachment });
        var windows = new Dictionary<string, IGpuTexture>(StringComparer.Ordinal);
        if (main is { } shown) windows["main"] = Picture(shown);
        windows["viewport"] = Picture(viewport);
        var views = app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        views.Targets = new ViewTargets(windows, [new RenderPath("icicle.ui", [], Kind: RenderPathKind.Interface), new RenderPath("icicle.2d", [], Kind: RenderPathKind.Scene2D), new RenderPath("icicle.forwardPlus", []), new RenderPath("icicle.deferred", []), new RenderPath("game.path", [])]);
        views.SetOverride("viewport", new ResolvedViewOverride(
            new ViewOverrideTransform([0f, 0f, 5f], [0f, 0f, 0f, 1f]), new ViewOverrideProjection("perspective", 0.1f, 100f, 1f, null), Camera: null));
        app.World.Despawn(ValueCodec.ResolveEntity(app.World, "eye", "camera"));
        var order = 0;
        foreach (var path in cameras.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            app.World.Spawn(CameraComponents.Camera2d(new Dictionary<string, object?> { ["path"] = path, ["order"] = order++ }));
        return views;
    }
}
