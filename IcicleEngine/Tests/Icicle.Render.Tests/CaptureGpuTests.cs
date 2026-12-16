using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Tests;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class CaptureGpuTests
{
    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    // A thumbnail of another size draws again instead of answering from its cache.
    private static Task<JsonNode?> CaptureAsync(App app, string capture, int thumbnailSize = 32) => capture switch
    {
        "screenshot" => CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "capture.png" }),
        "pick" => CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 16, ["y"] = 16 }),
        "thumbnail" => CallRpcAsync(app, "render.thumbnail", new JsonObject
        {
            ["ref"] = "icicle.material:capture/red.mat", ["size"] = thumbnailSize, ["inline"] = "preview", ["file"] = false,
        }),
        "shared thumbnail" => CallRpcAsync(app, "render.thumbnail", new JsonObject
        {
            ["ref"] = "icicle.material:capture/red.mat", ["size"] = thumbnailSize, ["skipPng"] = true, ["file"] = false,
        }),
        "probe bake" => CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["faceSize"] = 16 }),
        _ => throw new ArgumentOutOfRangeException(nameof(capture)),
    };

    // A forward+ camera at z = 3 looking at a half-unit cube at the origin, with a scene-baked reflection probe.
    private static async Task<(App App, Entity Cube)> StartSceneAsync(IRenderHost host, PluginDefinition? extra = null)
    {
        var app = App.Create(new AppOptions(
            Plugins: extra is null ? [RenderPlugins.Default] : [RenderPlugins.Default, extra],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        var mesh = app.Assets.Create("icicle.mesh:capture/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var material = app.Assets.Create("icicle.material:capture/red.mat", MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(0.9, 0.2, 0.1, 1.0) }));
        var cube = app.World.Spawn(
            CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        return (app, cube);
    }

    private sealed record ImageScene(App App, Entity RedCube, Entity Screen, string ImageView);

    // An order -1 camera draws a red cube on blue into 16x16 image 1; the main camera looks at a unit box showing that image.
    private static async Task<ImageScene> StartImageSceneAsync(IRenderHost host)
    {
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        var mesh = app.Assets.Create("icicle.mesh:capture/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var red = app.Assets.Create("icicle.material:capture/red.mat", MaterialData.Create(
            BuiltInShadingModels.Unlit,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(1.0, 0.0, 0.0, 1.0) }));
        var shown = app.Assets.Create("icicle.material:capture/image.mat", MaterialData.Create(
            BuiltInShadingModels.Unlit,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorTexture"] = JsonValue.Create("icicle.image:1") }));
        var redCube = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", red)));
        var screen = app.World.Spawn(
            CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", shown)));
        var imageCamera = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(
                ("path", ForwardPlusRenderer.PathId),
                ("order", -1),
                ("target", "image"),
                ("image", 1u),
                ("width", 16u),
                ("height", 16u),
                ("clearColor", new[] { 0f, 0f, 1f, 1f })));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        return new ImageScene(app, redCube, screen, $"camera-{imageCamera.Raw}");
    }

    private static void AssertMostly(string channel, ReadOnlySpan<byte> rgba, int pixel)
    {
        var (r, g, b) = (rgba[pixel * 4], rgba[pixel * 4 + 1], rgba[pixel * 4 + 2]);
        var (want, other1, other2) = channel == "red" ? (r, g, b) : (b, r, g);
        Assert.True(want > other1 + 80 && want > other2 + 80, $"Expected a {channel} pixel, got ({r}, {g}, {b}).");
    }

    [Theory]
    [InlineData("screenshot")]
    [InlineData("pick")]
    [InlineData("image view screenshot")]
    [InlineData("image view pick")]
    public async Task ACaptureLeavesImageTargetsAndTheirPagesAsTheLastWindowFrameLeftThem(string capture)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var scene = await StartImageSceneAsync(host);
        var app = scene.App;
        try
        {
            var state = Renderer.StateOf(app);
            var image = state.Images[1];
            var revision = state.Pages.Revision;
            var pixels = await state.Session.ReadTextureAsync(image);

            await (capture switch
            {
                "image view screenshot" => CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "image.png", ["view"] = scene.ImageView }),
                "image view pick" => CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 8, ["y"] = 8, ["view"] = scene.ImageView }),
                _ => CaptureAsync(app, capture),
            });

            Assert.Equal(revision, state.Pages.Revision);
            Assert.Equal(pixels, await state.Session.ReadTextureAsync(image));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AScreenshotShowsTheImageTheLastWindowFrameSampled()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var scene = await StartImageSceneAsync(host);
        var app = scene.App;
        try
        {
            var state = Renderer.StateOf(app);
            var frame = await state.Session.ReadTextureAsync(state.Windows.GetOrThrow("main").LastTarget!);

            await CaptureAsync(app, "screenshot");

            var shot = host.Images["capture.png"].Pixels;
            AssertMostly("red", shot, 16 * 32 + 16);
            Assert.Equal(frame, shot);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AScreenshotOfAnImageViewReadsWhatThatViewDrew()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var scene = await StartImageSceneAsync(host);
        var app = scene.App;
        try
        {
            var res = (await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "image.png", ["view"] = scene.ImageView }))!;

            Assert.Equal(16, res["width"]!.GetValue<int>());
            var shot = host.Images["image.png"].Pixels;
            AssertMostly("red", shot, 8 * 16 + 8);
            AssertMostly("blue", shot, 0);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task APickOnAnImageViewStillHitsWhatThatViewDrew()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var scene = await StartImageSceneAsync(host);
        var app = scene.App;
        try
        {
            var onImage = (await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 8, ["y"] = 8, ["view"] = scene.ImageView }))!;
            var onWindow = (await CaptureAsync(app, "pick"))!;

            Assert.Equal(scene.RedCube.Raw, onImage["entity"]!.GetValue<ulong>());
            Assert.Equal(scene.Screen.Raw, onWindow["entity"]!.GetValue<ulong>());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("screenshot", false)]
    [InlineData("thumbnail", true)]
    [InlineData("probe bake", false)]
    public async Task ACaptureCalledOffTheSteppingThreadDrawsOnlyBetweenSteps(string capture, bool addsGeometry)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var hold = false;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new PluginDefinition(
            "test.hold",
            register:
            [
                SystemDefinition.Define("test.hold", on: CoreSchedules.Update, run: _ =>
                {
                    if (!Volatile.Read(ref hold)) return;
                    entered.Set();
                    release.Wait();
                }),
            ]);
        var (app, _) = await StartSceneAsync(host, holder);
        try
        {
            var geometry = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!.Geometry;
            var before = geometry.Stats().Bytes.Used;

            Volatile.Write(ref hold, true);
            var step = Task.Factory.StartNew(() => app.Step(1.0 / 60.0), TaskCreationOptions.LongRunning);
            entered.Wait();
            var drawing = Task.Run(() => CaptureAsync(app, capture));
            var finishedInsideStep = await Task.WhenAny(drawing, Task.Delay(TimeSpan.FromSeconds(2))) == drawing;
            var duringStep = geometry.Stats().Bytes.Used;
            Volatile.Write(ref hold, false);
            release.Set();
            await step;
            await drawing;

            Assert.False(finishedInsideStep, $"the {capture} drew while a Step on another thread was running");
            Assert.Equal(before, duringStep);
            Assert.Equal(addsGeometry, geometry.Stats().Bytes.Used > before);
        }
        finally
        {
            release.Set();
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("screenshot")]
    [InlineData("pick")]
    [InlineData("thumbnail")]
    [InlineData("shared thumbnail")]
    [InlineData("probe bake")]
    public async Task ACaptureWhoseDeviceIsLostMidDrawFailsBusy(string capture)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (app, _) = await StartSceneAsync(host);
        try
        {
            // A first capture settles its pipelines, so the second draws once and only the check after the draw sees the loss.
            await CaptureAsync(app, capture);
            var device = host.CurrentDevice!;
            device.OnCreateCommandEncoder = _ => device.TriggerLost();

            var ex = await Assert.ThrowsAsync<IcicleError>(() => CaptureAsync(app, capture, thumbnailSize: 48));
            Assert.Equal(IcicleErrorCodes.Busy, ex.Code);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task APickWhoseAppStartsDisposingDuringItsReadbackFailsBadStateInsteadOfReadingTheWorld()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (held, release) = HeldDisposal();
        var (app, _) = await StartSceneAsync(host, held);
        Task? disposing = null;
        try
        {
            Assert.NotNull(await CaptureAsync(app, "pick"));
            host.CurrentDevice!.OnCreateCommandEncoder = label =>
            {
                if (label == "pick readback") disposing ??= app.DisposeAsync().AsTask();
            };

            var err = await Assert.ThrowsAsync<IcicleError>(() => CaptureAsync(app, "pick"));

            Assert.Equal(IcicleErrorCodes.BadState, err.Code);
            Assert.NotNull(disposing);
        }
        finally
        {
            host.CurrentDevice!.OnCreateCommandEncoder = null;
            release.TrySetResult();
            await (disposing ?? app.DisposeAsync().AsTask());
        }
    }

    // Disposal has begun but released nothing while this Plugin's dispose waits.
    private static (PluginDefinition Plugin, TaskCompletionSource Release) HeldDisposal()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (new PluginDefinition("test.held", requires: [RenderPlugins.Default], dispose: (_, _) => new ValueTask(release.Task)), release);
    }

    [Theory]
    [InlineData("pick")]
    [InlineData("probe bake")]
    public async Task AFirstCaptureWhoseAppStartsDisposingDuringItsFirstDrawFailsBadStateInsteadOfDrawingAgain(string capture)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (held, release) = HeldDisposal();
        var (app, _) = await StartSceneAsync(host, held);
        Task? disposing = null;
        try
        {
            // The first draw of a capture uses pipelines that had not settled before it began, so it draws again.
            host.CurrentDevice!.OnCreateCommandEncoder = _ => disposing ??= app.DisposeAsync().AsTask();

            var err = await Assert.ThrowsAsync<IcicleError>(() => CaptureAsync(app, capture));

            Assert.Equal(IcicleErrorCodes.BadState, err.Code);
        }
        finally
        {
            host.CurrentDevice!.OnCreateCommandEncoder = null;
            release.TrySetResult();
            await (disposing ?? app.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData("screenshot")]
    [InlineData("pick")]
    [InlineData("thumbnail")]
    [InlineData("probe bake")]
    public async Task ACaptureWhoseAppStartsDisposingDuringItsDrawFailsBadStateWithoutReadingBack(string capture)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (held, release) = HeldDisposal();
        var (app, _) = await StartSceneAsync(host, held);
        Task? disposing = null;
        var readAfter = false;
        try
        {
            // A first capture settles its pipelines, so the second draws once and then reads back.
            await CaptureAsync(app, capture);
            host.CurrentDevice!.OnCreateCommandEncoder = label =>
            {
                if (label?.EndsWith(" readback", StringComparison.Ordinal) == true) readAfter |= disposing is not null;
                else disposing ??= app.DisposeAsync().AsTask();
            };

            var err = await Assert.ThrowsAsync<IcicleError>(() => CaptureAsync(app, capture, thumbnailSize: 48));

            Assert.Equal(IcicleErrorCodes.BadState, err.Code);
            Assert.NotNull(disposing);
            Assert.False(readAfter, $"the {capture} read back after its App's disposal began");
        }
        finally
        {
            host.CurrentDevice!.OnCreateCommandEncoder = null;
            release.TrySetResult();
            await (disposing ?? app.DisposeAsync().AsTask());
        }
    }

    [Theory]
    [InlineData("screenshot")]
    [InlineData("pick")]
    [InlineData("probe bake")]
    public async Task ACaptureLeavesTheGraphSnapshotOfTheLastFrameAsItWas(string capture)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (app, _) = await StartSceneAsync(host);
        try
        {
            static string WithoutPipelines(JsonNode? snapshot)
            {
                var copy = snapshot!.DeepClone().AsObject();
                copy.Remove("pipelines");
                return copy.ToJsonString();
            }

            var before = WithoutPipelines(await CallRpcAsync(app, "render.graph_snapshot"));
            await CaptureAsync(app, capture);
            Assert.Equal(before, WithoutPipelines(await CallRpcAsync(app, "render.graph_snapshot")));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task APickBetweenOtherCapturesHitsWhatTheLastFrameDrew()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var (app, cube) = await StartSceneAsync(host);
        try
        {
            async Task AssertPickHitsCubeFrontAsync()
            {
                var hit = (await CaptureAsync(app, "pick"))!.AsObject();
                Assert.Equal(cube.Raw, hit["entity"]!.GetValue<ulong>());
                Assert.InRange(hit["point"]![2]!.GetValue<double>(), 0.45, 0.55);
            }

            await CaptureAsync(app, "screenshot");
            await CaptureAsync(app, "probe bake");
            await AssertPickHitsCubeFrontAsync();
            app.Step(1.0 / 60.0);
            await AssertPickHitsCubeFrontAsync();
            await AssertPickHitsCubeFrontAsync();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
