using System.Runtime.InteropServices;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Particles;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.Upscale;
using Icicle.Render.Deferred;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class AdvancedRenderGpuTests
{
    private sealed class CountingRedraw : IRedrawRequest
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public void Request() => Interlocked.Increment(ref _requests);
    }

    // Steps once, then again for as long as the previous Step asked for another frame, like an on-demand Driver.
    private static int StepWhileRequested(App app, CountingRedraw redraw, int limit = 2000)
    {
        var steps = 0;
        int seen;
        do
        {
            seen = redraw.Requests;
            app.Step(1.0 / 60.0);
            steps++;
        }
        while (redraw.Requests != seen && steps < limit);
        return steps;
    }

    private static int FramesUntilBelow(double decay, double residual) =>
        (int)Math.Ceiling(Math.Log(residual) / Math.Log(decay));

    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-advanced";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public INativeUpscaler? Upscaler { get; init; }
        public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);

        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Images[path] = image;
            return Task.CompletedTask;
        };
    }

    [Fact]
    public async Task ForceFieldsPastTheLimitAreReportedOnceWithTheirNumber()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        void SpawnFields(int count, bool enabled = true)
        {
            for (var i = 0; i < count; i++) app.World.Spawn(ParticlePlugin.ParticleForceField.Init(("enabled", enabled ? 1u : 0u)));
        }
        string[] Warnings() => app.Log.Read(minLevel: LogLevel.Warn).Records.Select(static r => r.Message).ToArray();

        SpawnFields(64);
        SpawnFields(5, enabled: false);
        app.Step(1.0 / 60.0);
        Assert.Empty(Warnings());

        SpawnFields(3);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        SpawnFields(1);
        app.Step(1.0 / 60.0);
        Assert.Equal(["3 of 67 force fields push no particles: at most 64 count at once."], Warnings());
    }

    [Fact]
    public async Task DeferredRendersCubeMatchingForwardPlusCenterHit()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, DeferredPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var meshH = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var matH = app.Assets.Create("icicle.material:red", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(0.9),
                        (JsonNode?)JsonValue.Create(0.2),
                        (JsonNode?)JsonValue.Create(0.15),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                }));

            var cube = app.World.Spawn();
            app.World.Insert(cube, CoreComponents.Transform.Init());
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.04f, 0.06f, 0.12f, 1.0f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            var fpPick = (JsonObject?)await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 32, ["y"] = 32 });
            Assert.NotNull(fpPick);
            Assert.Equal(cube.Raw, fpPick!["entity"]!.GetValue<ulong>());

            // Switch camera to icicle.deferred.
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", DeferredRenderer.PathId), ("clearColor", new[] { 0.04f, 0.06f, 0.12f, 1.0f })));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vis.png" });
            Assert.NotNull(shot);
            Assert.False(shot!["likelyBlank"]!.GetValue<bool>());
            Assert.True(host.Images.TryGetValue("vis.png", out var img));
            var center = (32 * img!.Width + 32) * 4;
            Assert.True(img.Pixels[center] > img.Pixels[center + 2], $"Expected reddish center pixel, got ({img.Pixels[center]},{img.Pixels[center + 1]},{img.Pixels[center + 2]})");

            var vbPick = (JsonObject?)await CallRpcAsync(app, "render.pick", new JsonObject { ["x"] = 32, ["y"] = 32 });
            Assert.NotNull(vbPick);
            Assert.Equal(cube.Raw, vbPick!["entity"]!.GetValue<ulong>());

            // Assert zero failed pipelines on Naga.
            var renderer = Renderer.Of(app);
            foreach (var (key, pipe) in renderer.Session.Pipelines.Entries())
            {
                Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeferredResolvesShadingBinWithMoreTilesThanOneDispatchDimension()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, DeferredPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            // 512 x 130 = 66560 tiles of 8x8, all in one Shading Bin: more than 65535 workgroups in x.
            const int width = 4096, height = 1040;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = width, ["height"] = height });
            var meshH = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox(4f, 4f, 4f)));
            var matH = app.Assets.Create("icicle.material:red", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(0.9),
                        (JsonNode?)JsonValue.Create(0.2),
                        (JsonNode?)JsonValue.Create(0.15),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                }));

            var wall = app.World.Spawn();
            app.World.Insert(wall, CoreComponents.Transform.Init());
            app.World.Insert(wall, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", DeferredRenderer.PathId), ("clearColor", new[] { 0.04f, 0.06f, 0.12f, 1.0f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vis-4k.png" });
            Assert.True(host.Images.TryGetValue("vis-4k.png", out var img));
            Assert.Equal((width, height), (img!.Width, img.Height));
            foreach (var (x, y) in new[] { (0, 0), (width - 1, 0), (width / 2, height / 2), (0, height - 1), (width - 1, height - 1) })
            {
                var at = (y * img.Width + x) * 4;
                Assert.True(img.Pixels[at] > img.Pixels[at + 2], $"Expected reddish pixel at ({x},{y}), got ({img.Pixels[at]},{img.Pixels[at + 1]},{img.Pixels[at + 2]})");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private sealed class NativeUpscalerStub(bool failCreate = false, bool runs = false) : INativeUpscaler, INativeUpscalerContext
    {
        public UpscaleKind Kind => UpscaleKind.Fsr3;
        public NativeUpscalerCapabilities Capabilities { get; } = new(true, true, true, true, true);
        public bool IsSupported(GpuAdapterInfo? adapterInfo = null) => true;
        public UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query) =>
            UpscaleMath.QueryDefaultResolution(query, Kind);
        public INativeUpscalerContext CreateContext(IGpuDevice device, NativeUpscalerConfig config) =>
            failCreate ? throw new InvalidOperationException("driver refused the context") : this;
        public List<double> FrameMs { get; } = [];
        public bool Evaluate(NativeUpscalerDispatchInputs inputs)
        {
            FrameMs.Add(inputs.DeltaTimeMs);
            return runs;
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true, "driver refused the context")]
    [InlineData(false, "did not run")]
    public async Task NativeUpscalerFailureFailsTheFrameInsteadOfFallingBack(bool failCreate, string reason)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = await StartUpscaledAsync(gpu, new NativeUpscalerStub(failCreate));
        var error = Assert.Throws<IcicleError>(() => app.Step(0.04));
        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains("Upscaler \"fsr3\" failed", error.Message);
        Assert.Contains(reason, error.Message);
    }

    /// <summary>Makes no Step after the first, as a game does that waits for another player, whose picture still moves.</summary>
    private sealed class WaitingSource(App app) : IStepSource
    {
        private bool _begun;
        public bool StandsStill => _begun;

        public void Advance(double elapsed, MakeStep step)
        {
            if (!_begun) step(new(elapsed));
            else app.World.Spawn();
            _begun = true;
        }
    }

    [Theory]
    [InlineData(1.0, false, AppMode.Play, false)]
    [InlineData(0.25, false, AppMode.Play, false)]
    [InlineData(1.0, true, AppMode.Play, false)]
    [InlineData(1.0, false, AppMode.Edit, false)]
    [InlineData(1.0, false, AppMode.Play, true)]
    public async Task ANativeUpscalerIsToldTheRealTimeSinceTheLastPicture(double scale, bool paused, AppMode mode, bool waits)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var upscaler = new NativeUpscalerStub(runs: true);
        await using var app = await StartUpscaledAsync(gpu, upscaler, mode);
        (app.Clock.Scale, app.Clock.Paused) = (scale, paused);
        if (waits) app.World.InsertObjectResource<IStepSource>(CoreResources.StepSource, new WaitingSource(app));
        Action<double>? next = null;
        AppDriver.Start(app, frame => next = frame);
        foreach (var now in new[] { 1000.0, 1040.0, 1065.0 })
        {
            // A frame for which the GPU is not ready yet is asked for again.
            for (var pictures = upscaler.FrameMs.Count; upscaler.FrameMs.Count == pictures; await Task.Delay(1))
            {
                Assert.False(AppDriver.GetPaused(app), string.Join('\n', app.Log.Read().Records.Select(static record => record.Message)));
                next!(now);
            }
        }
        Assert.Equal([0.0, 40.0, 25.0], upscaler.FrameMs.Select(static ms => Math.Round(ms, 3)));
    }

    /// <summary>An App with a Camera whose picture the upscaler of a vendor makes larger.</summary>
    private static async Task<App> StartUpscaledAsync(IGpu gpu, NativeUpscalerStub upscaler, AppMode mode = AppMode.Play)
    {
        var host = new TestGpuHost(gpu) { Upscaler = upscaler };
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host, Mode: mode));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        var cam = app.World.Spawn();
        app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })));
        app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
        app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
        await CallRpcAsync(app, "render.set_upscaling", new JsonObject
        {
            ["enabled"] = true,
            ["backend"] = "fsr3",
            ["renderScale"] = 0.5,
        });
        return app;
    }

    [Fact]
    public async Task UpscaleTsrWgslFsrAndFsr1ReconstructLowResToHighResWithoutNaN()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var meshH = app.Assets.Create("icicle.mesh:upbox", BakedMesh.FromMeshData(Primitives.CreateBox(0.6f, 0.6f, 0.6f)));
            var matH = app.Assets.Create("icicle.material:upblue", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(0.2),
                        (JsonNode?)JsonValue.Create(0.55),
                        (JsonNode?)JsonValue.Create(0.95),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                }));

            var cube = app.World.Spawn();
            app.World.Insert(cube, CoreComponents.Transform.Init());
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 2.8f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.02f, 0.02f, 0.04f, 1.0f })));

            foreach (var backend in new[] { "auto", "wgsl-fsr", "wgsl-fsr1" })
            {
                await CallRpcAsync(app, "render.set_upscaling", new JsonObject
                {
                    ["enabled"] = true,
                    ["backend"] = backend,
                    ["renderScale"] = 0.5,
                    ["sharpness"] = 0.4,
                });
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                app.Step(1.0 / 60.0);
                app.Step(1.0 / 60.0);

                var shotName = $"up-{backend}.png";
                var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = shotName });
                Assert.NotNull(shot);
                Assert.False(shot!["likelyBlank"]!.GetValue<bool>(), $"Upscale backend {backend} produced blank frame");
                var img = host.Images[shotName];
                Assert.Equal(64, img.Width);
                Assert.Equal(64, img.Height);
                var center = (32 * img.Width + 32) * 4;
                Assert.True(img.Pixels[center + 2] > img.Pixels[center], $"Expected bluish center pixel for {backend}");
            }

            var session = Renderer.Of(app).Session;
            foreach (var (key, pipe) in session.Pipelines.Entries())
            {
                Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task IdleEditModeGiSceneAsksForFramesUntilDdgiHistoryConvergesThenStops_AndAnyChangeRestartsTheCount()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, GiPlugin.Plugin], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var meshH = app.Assets.Create("icicle.mesh:tailbox", BakedMesh.FromMeshData(Primitives.CreateBox(0.8f, 0.8f, 0.8f)));
            var matH = app.Assets.Create("icicle.material:tailmat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)0.9, (JsonNode?)0.9, (JsonNode?)0.9, (JsonNode?)1.0 },
                }));
            var floor = app.World.Spawn();
            app.World.Insert(floor, CoreComponents.Transform.Init(("translation", new[] { 0f, -0.6f, 0f }), ("scale", new[] { 5f, 0.2f, 5f })));
            app.World.Insert(floor, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            var cube = app.World.Spawn();
            app.World.Insert(cube, CoreComponents.Transform.Init());
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0.5f, 3.2f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.05f, 0.07f, 0.12f, 1.0f })));
            const float hysteresis = 0.8f;
            app.World.InsertResource(GiPlugin.GlobalIllumination, ("enabled", 1u), ("preset", "test"), ("hysteresis", hysteresis), ("bounceIntensity", 4f));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            var tail = FramesUntilBelow(hysteresis, 0.005);

            app.World.Insert(cube, CoreComponents.Transform.Init(("translation", new[] { 0.3f, 0f, 0f })));
            Assert.Equal(1 + tail, StepWhileRequested(app, redraw));
            var settled = ((JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "tail-settled.png" }))!["meanColor"]!.AsArray();

            var idle = redraw.Requests;
            for (var i = 0; i < 2 * tail; i++) app.Step(1.0 / 60.0);
            Assert.Equal(idle, redraw.Requests);
            var continuous = ((JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "tail-continuous.png" }))!["meanColor"]!.AsArray();
            for (var c = 0; c < 3; c++)
                Assert.InRange(settled[c]!.GetValue<int>(), continuous[c]!.GetValue<int>() - 1, continuous[c]!.GetValue<int>() + 1);

            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 24, ["height"] = 24 });
            Assert.Equal(1 + tail, StepWhileRequested(app, redraw));

            await CallRpcAsync(app, "render.set_view_override", new JsonObject
            {
                ["override"] = new JsonObject
                {
                    ["transform"] = new JsonObject
                    {
                        ["translation"] = new JsonArray { (JsonNode?)0.2, (JsonNode?)0.6, (JsonNode?)3.0 },
                        ["rotation"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)0.0, (JsonNode?)0.0, (JsonNode?)1.0 },
                    },
                    ["projection"] = new JsonObject { ["kind"] = "perspective", ["fovY"] = MathF.PI / 4f, ["near"] = 0.1, ["far"] = 1000.0 },
                },
            });
            Assert.Equal(1 + tail, StepWhileRequested(app, redraw));

            app.Assets.Replace("icicle.material:tailmat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)0.9, (JsonNode?)0.2, (JsonNode?)0.2, (JsonNode?)1.0 },
                }));
            Assert.Equal(1 + tail, StepWhileRequested(app, redraw));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ThePictureOfAGameIsScaledUpAsItsProjectSays()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default],
            Host: new TestGpuHost(gpu),
            Configure: new Dictionary<string, JsonObject> { ["icicle.render"] = new() { ["upscaler"] = "tsr", ["quality"] = "performance", ["width"] = 64, ["height"] = 32 } }));
        await app.StartAsync();
        var cam = app.World.Spawn();
        app.World.Insert(cam, CoreComponents.Transform.Init());
        app.World.Insert(cam, CameraComponents.Projection.Init());
        app.World.Insert(cam, CameraComponents.Camera.Init());
        app.Step(1.0 / 60.0);
        var view = Assert.Single(app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Views);
        Assert.Equal((UpscaleKind.Tsr, UpscaleQuality.Performance, (32u, 16u)), (view.Upscaling?.Backend, view.Upscaling?.Quality, view.RenderSize));
    }

    [Fact]
    public async Task IdleEditModeViewWithTemporalUpscalingAsksForOneFullJitterCycleThenStops()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject { ["enabled"] = true, ["backend"] = "tsr", ["renderScale"] = 0.5 });
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            var view = Assert.Single(app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Views);
            var phases = view.Upscaling!.JitterPhaseCount;

            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0.2f, 3f })));
            Assert.Equal(1 + phases, StepWhileRequested(app, redraw));
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject { ["enabled"] = false });
            Assert.Equal(1, StepWhileRequested(app, redraw));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task GiPluginAdvancesGlobalSdfAndDdgiWithoutValidationErrors()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, GiPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });
            var meshH = app.Assets.Create("icicle.mesh:gibox", BakedMesh.FromMeshData(Primitives.CreateBox(0.8f, 0.8f, 0.8f)));
            var matH = app.Assets.Create("icicle.material:gimat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(0.8),
                        (JsonNode?)JsonValue.Create(0.35),
                        (JsonNode?)JsonValue.Create(0.2),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                }));

            var cube = app.World.Spawn();
            app.World.Insert(cube, CoreComponents.Transform.Init());
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0.5f, 3.2f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.05f, 0.07f, 0.12f, 1.0f })));

            app.World.InsertResource(GiPlugin.GlobalIllumination, ("enabled", 1u), ("preset", "test"));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error during GlobalSdf+DDGI: {err?.Message}");

            var stats = (JsonObject?)await CallRpcAsync(app, "gi.stats");
            Assert.NotNull(stats);
            Assert.True(stats!["enabled"]!.GetValue<bool>());
            Assert.Equal("test", stats["preset"]!.GetValue<string>());
            Assert.Equal(256, stats["totalProbes"]!.GetValue<int>());
            Assert.True(stats["frameIndex"]!.GetValue<int>() >= 1, $"Expected DDGI frameIndex >= 1, got {stats["frameIndex"]}");
            Assert.True(stats["meshSdf"]!["descriptorsUsed"]!.GetValue<int>() >= 1);

            var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "gi.png" });
            Assert.NotNull(shot);
            Assert.False(shot!["likelyBlank"]!.GetValue<bool>());

            foreach (var (key, pipe) in Renderer.Of(app).Session.Pipelines.Entries())
            {
                Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task LightmapPluginBakesRgbMAtlasAndClearsCleanly()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });
            var meshH = app.Assets.Create("icicle.mesh:lmbox", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var matH = app.Assets.Create("icicle.material:lmmat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray
                    {
                        (JsonNode?)JsonValue.Create(0.8),
                        (JsonNode?)JsonValue.Create(0.75),
                        (JsonNode?)JsonValue.Create(0.7),
                        (JsonNode?)JsonValue.Create(1.0),
                    },
                }));

            var floor = app.World.Spawn();
            app.World.Insert(floor, CoreComponents.Transform.Init(("translation", new[] { 0f, -0.5f, 0f }), ("scale", new[] { 4f, 0.2f, 4f })));
            app.World.Insert(floor, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            app.World.Insert(floor, LightmapPlugin.LightmapStatic.Init());

            var box = app.World.Spawn();
            app.World.Insert(box, CoreComponents.Transform.Init(("translation", new[] { 0f, 0.25f, 0f })));
            app.World.Insert(box, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            app.World.Insert(box, LightmapPlugin.LightmapStatic.Init());

            var dynamicBox = app.World.Spawn();
            app.World.Insert(dynamicBox, CoreComponents.Transform.Init(("translation", new[] { 1.0f, 0.25f, 0f })));
            app.World.Insert(dynamicBox, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 1.0f, 4.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.05f, 0.05f, 0.08f, 1.0f })));

            // Flush created mesh/material commits to Ready and propagate GlobalTransform before baking.
            app.Step(1.0 / 60.0);

            var baked = (JsonObject?)await CallRpcAsync(app, "lightmap.bake", new JsonObject
            {
                ["atlasSize"] = 64,
                ["samples"] = 8,
                ["bounces"] = 1,
                ["texelsPerUnit"] = 4,
                ["probeSpacing"] = 2,
                ["bakeDirect"] = true,
            });
            Assert.NotNull(baked);
            Assert.True(baked!["atlasCount"]!.GetValue<int>() >= 1);
            Assert.Equal(2, baked["bakedEntities"]!.GetValue<int>());
            Assert.True(baked["probeCount"]!.GetValue<int>() >= 8);
            Assert.True(baked["bakedTexels"]!.GetValue<int>() > 0);
            Assert.True(baked["averageIrradiance"]!.GetValue<double>() > 0);

            app.Step(1.0 / 60.0);
            var probe = (JsonObject?)await CallRpcAsync(app, "lightmap.sample_probe", new JsonObject
            {
                ["position"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)0.5, (JsonNode?)0.0 },
            });
            Assert.True(probe!["hasProbes"]!.GetValue<bool>());
            Assert.True(probe["insideBounds"]!.GetValue<bool>());

            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "lm.png" });
            Assert.False(shot!["likelyBlank"]!.GetValue<bool>());

            var renderer = app.World.GetObjectResource<Renderer>(Renderer.Resource)!;
            var atlasHandle = app.World.GetObjectResource<LightmapRuntimeStore>(LightmapPlugin.RuntimeResource)!.HandleOf(app.World.Get<BakedLightmap>(box).Atlas);
            Assert.NotEqual(0u, atlasHandle);

            var cleared = (JsonObject?)await CallRpcAsync(app, "lightmap.clear");
            Assert.True(cleared!["cleared"]!.GetValue<bool>());
            Assert.Equal(2, cleared["clearedEntities"]!.GetValue<int>());
            app.Step(1.0 / 60.0);

            // The cleared atlas's Texture Handle falls back to white instead of pointing at its freed Texture Page.
            var table = renderer.Textures;
            uint[] Slot(uint h) => table.Words.Slice((int)h * TextureTable.WordsPerEntry, TextureTable.WordsPerEntry).ToArray();
            table.Place("expected", renderer.Pages.White);
            Assert.Equal(Slot(table.HandleOf("expected")), Slot(atlasHandle));

            var after = (JsonObject?)await CallRpcAsync(app, "lightmap.stats");
            Assert.Equal(0, after!["atlasCount"]!.GetValue<int>());
            Assert.Equal(0, after["bakedEntities"]!.GetValue<int>());
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ALightmapLooksTheSameWhateverTheBrightestLightThatItsBakeCouldKeep()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, LightmapBakePlugin.Plugin],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        // Light of 0.5 from every side falls on a white floor that fills the picture: it shows 0.5.
        app.World.Spawn(new SkyEnvironment { Mode = SkyMode.Solid, ZenithColor = new(0.5f), HorizonColor = new(0.5f), GroundColor = new(0.5f) });
        app.World.Spawn(new DirectionalLight { Intensity = 0f });
        app.World.Spawn(new PostProcess { Tonemap = TonemapOperator.None, Exposure = 0f });
        app.World.Spawn(
            new Transform(new(0f, 3f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
        var mesh = app.Assets.Create("icicle.mesh:range_floor", BakedMesh.FromMeshData(Primitives.CreateBox(5f, 0.1f, 5f)));
        var white = app.Assets.Create("icicle.material:range_white", MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(1.0, 1.0, 1.0, 1.0), ["metallicFactor"] = 0.0, ["roughnessFactor"] = 1.0 }));
        app.World.Spawn(new Transform(), MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", white)), new LightmapStatic());

        async Task<byte> FloorAsync(float maxRange)
        {
            app.World.SetResource(new LightmapGI { MaxRange = maxRange, AtlasSize = 64, TexelsPerUnit = 1f, Samples = 8, Bounces = 0 });
            app.Step(1.0 / 60.0);
            LightmapPlugin.Bake(app);
            // The setting of the next bake does not change what the last one made.
            app.World.SetResource(app.World.Resource<LightmapGI>() with { MaxRange = 16f });
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "range.png" });
            return host.Images["range.png"].Pixels[(16 * 32 + 16) * 4];
        }

        // 0.5 is 188 in sRGB; what a rough white surface reflects of a sky is a little off that.
        var usual = await FloorAsync(16f);
        Assert.InRange(usual, 175, 195);
        Assert.InRange(await FloorAsync(4f), usual - 2, usual + 2);
        Assert.InRange(await FloorAsync(64f), usual - 4, usual + 4);
    }

    [Fact]
    public async Task ParticlesOfThePresentStandStillWhileAPastStepIsShownAndGoOnAfterIt()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin],
            Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
        app.World.Spawn(CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })), CameraComponents.Projection.Init(), CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
        var history = app.KeepHistory();
        app.Step(1.0 / 60.0);

        // 60 a second that live for longer than the test.
        app.World.Spawn(CoreComponents.Transform.Init(), ParticlePlugin.ParticleSystem.Init(("effect", app.Assets.Create("icicle.vfx:steady", VfxAsset.ParseToml("""
            format = "icicle.vfx@1"
            boundsHalfExtent = [4.0, 4.0, 4.0]
            [[emitters]]
            name = "steady"
            capacity = 128
            duration = 100.0
            looping = true
            [emitters.spawn]
            rate = 60.0
            [emitters.init]
            lifetime = [50.0, 50.0]
            """)))));
        await app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!.ReadyAsync();
        async Task<uint> AliveAsync() =>
            (await CallRpcAsync(app, "particles.stats", new JsonObject { ["readback"] = true }))!["details"]![0]!["emitters"]![0]!["alive"]!.GetValue<uint>();
        for (var i = 0; i < 30; i++) app.Step(1.0 / 60.0);
        var alive = await AliveAsync();
        Assert.InRange(alive, 28u, 31u);

        history.Show(history.First);
        for (var i = 0; i < 5; i++) app.Redraw();
        history.Show(null);
        app.Redraw();
        Assert.Equal(alive, await AliveAsync());
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        Assert.Equal(alive + 10u, await AliveAsync());
    }

    [Fact]
    public async Task ParticlePluginCompilesAllShadersSimulatesSortsRendersAndServesRpcs()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            const string vfxToml = """
                format = "icicle.vfx@1"
                boundsHalfExtent = [4.0, 4.0, 4.0]

                [[emitters]]
                name = "core"
                capacity = 128
                duration = 2.0
                looping = true
                [emitters.spawn]
                rate = 120.0
                [[emitters.spawn.bursts]]
                time = 0.0
                count = 32
                cycles = 1
                interval = 2.0
                [emitters.shape]
                kind = "sphere"
                radius = 0.25
                [emitters.init]
                lifetime = [1.0, 1.5]
                speed = [0.1, 0.4]
                size = [0.6, 0.9]
                color = [1.0, 0.55, 0.15, 1.0]
                [emitters.update]
                gravity = [0.0, 0.5, 0.0]
                [emitters.render]
                mode = "billboard"
                blend = "additive"
                lit = false
                sortMode = "none"

                [[emitters]]
                name = "smoke"
                capacity = 64
                duration = 2.0
                looping = true
                [emitters.spawn]
                rate = 60.0
                [emitters.shape]
                kind = "circle"
                radius = 0.2
                [emitters.init]
                lifetime = [1.0, 1.5]
                speed = [0.1, 0.3]
                size = [0.5, 0.7]
                color = [0.4, 0.7, 1.0, 0.85]
                [emitters.render]
                mode = "billboard"
                blend = "alpha"
                lit = true
                sortMode = "byDistance"
                """;
            var vfxH = app.Assets.Create("icicle.vfx:test_fx", VfxAsset.ParseToml(vfxToml));

            var ps = app.World.Spawn();
            app.World.Insert(ps, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
            app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", vfxH), ("seed", 42u)));

            var ff = app.World.Spawn();
            app.World.Insert(ff, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
            app.World.Insert(ff, ParticlePlugin.ParticleForceField.Init(("kind", "wind"), ("shape", "global"), ("strength", 1.5f)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.0f, 0.0f, 0.0f, 1.0f })));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource);
            Assert.NotNull(rt);
            // Request all shader kinds (billboard, ribbon, mesh) x (standard, reactive MRT) and assert 0 Naga errors.
            rt!.Renderer.WarmAllPipelines();
            await rt.ReadyAsync();

            var errors = new List<string>();
            var session = Renderer.Of(app).Session;
            session.Device.PushErrorScope(GpuErrorFilter.Validation);
            try
            {
                for (var i = 0; i < 6; i++)
                {
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                }

                var burst = (JsonObject?)await CallRpcAsync(app, "particles.burst", new JsonObject
                {
                    ["entity"] = ps.Raw,
                    ["emitter"] = "core",
                    ["count"] = 16,
                });
                Assert.Equal(16, burst!["queued"]!.GetValue<int>());

                app.Step(1.0 / 30.0);
                await CallRpcAsync(app, "render.ready");

                var stats = (JsonObject?)await CallRpcAsync(app, "particles.stats", new JsonObject { ["readback"] = true });
                Assert.NotNull(stats);
                Assert.Equal(1, stats!["systems"]!.GetValue<int>());
                Assert.Equal(2, stats["emitters"]!.GetValue<int>());
                Assert.Equal(192, stats["totalCapacity"]!.GetValue<int>());
                Assert.Equal(1, stats["forceFields"]!.GetValue<int>());
                Assert.True(stats["spawnedLastStep"]!.GetValue<int>() >= 16);
                var details = (JsonArray)stats["details"]!;
                var emitters = (JsonArray)details[0]!["emitters"]!;
                Assert.True(emitters[0]!["alive"]!.GetValue<uint>() > 0u);
                Assert.True(emitters[1]!["alive"]!.GetValue<uint>() > 0u);

                var preview = (JsonObject?)await CallRpcAsync(app, "particles.preview", new JsonObject
                {
                    ["entity"] = ps.Raw,
                    ["time"] = 0.5,
                    ["playing"] = false,
                });
                Assert.True(preview!["active"]!.GetValue<bool>());
                Assert.Equal(0.5, preview["time"]!.GetValue<double>(), precision: 4);

                var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "particles.png" });
                Assert.False(shot!["likelyBlank"]!.GetValue<bool>());
            }
            finally
            {
                var err = await session.Device.PopErrorScopeAsync();
                if (err is not null) errors.Add(err.Message);
            }
            Assert.Empty(errors);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task PlayingParticlePreviewInEditModeAsksForTheNextFrameOnEveryFrame()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var effect = app.Assets.Create("icicle.vfx:preview_fx", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "core"
                capacity = 32
                looping = true
                [emitters.spawn]
                rate = 30.0
                [emitters.render]
                mode = "billboard"
                sortMode = "none"
                """));
            var ps = app.World.Spawn();
            app.World.Insert(ps, CoreComponents.Transform.Init());
            app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", effect)));
            app.Step(0.0);

            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            await CallRpcAsync(app, "particles.preview", new JsonObject { ["entity"] = ps.Raw, ["playing"] = true });
            var playing = redraw.Requests;
            app.Step(0.0);
            app.Step(0.0);
            Assert.Equal(playing + 2, redraw.Requests);

            await CallRpcAsync(app, "particles.preview", new JsonObject { ["playing"] = false });
            var paused = redraw.Requests;
            app.Step(0.0);
            Assert.Equal(paused, redraw.Requests);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ParticleEffectSwitchFromRibbonToBillboardOfSameCapacityRestartsEmitterCounters()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            static string Effect(string mode) => $$"""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "trail"
                capacity = 128
                looping = true
                [emitters.spawn]
                rate = 120.0
                [emitters.init]
                lifetime = [5.0, 5.0]
                [emitters.render]
                mode = "{{mode}}"
                sortMode = "none"
                """;
            var ribbonH = app.Assets.Create("icicle.vfx:ribbon_fx", VfxAsset.ParseToml(Effect("ribbon")));
            var billboardH = app.Assets.Create("icicle.vfx:billboard_fx", VfxAsset.ParseToml(Effect("billboard")));

            var ps = app.World.Spawn();
            app.World.Insert(ps, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
            app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", ribbonH), ("seed", 7u)));
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            await rt.ReadyAsync();
            for (var i = 0; i < 6; i++)
            {
                app.Step(1.0 / 30.0);
                await CallRpcAsync(app, "render.ready");
            }
            // The only emitter in the arena owns slot 0.
            var handle = new ParticleEmitterHandle(0, 0, 128);
            Assert.True((await rt.Simulator.ReadCountersAsync(handle)).Alive > 0u);

            app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", billboardH), ("seed", 7u)));
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.ready");

            var c = await rt.Simulator.ReadCountersAsync(handle);
            Assert.Equal(128u, c.Alive + c.DeadTop);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private sealed class ActionViewFeature(string id, Action<IGraphBuilder, ViewContext> setup, IReadOnlyList<string>? after = null) : IViewFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After { get; } = after;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    private static void WriteRgba16Float(IGpuDevice device, IGpuTexture tex, uint w, uint h, Func<int, int, (float R, float G, float B, float A)> pixel)
    {
        var data = new Half[w * h * 4];
        for (var y = 0; y < (int)h; y++)
        {
            for (var x = 0; x < (int)w; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                var i = (y * (int)w + x) * 4;
                data[i + 0] = (Half)r;
                data[i + 1] = (Half)g;
                data[i + 2] = (Half)b;
                data[i + 3] = (Half)a;
            }
        }
        device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = tex },
            MemoryMarshal.AsBytes(data.AsSpan()),
            new GpuTexelCopyBufferLayout { BytesPerRow = w * 8u, RowsPerImage = h },
            new GpuExtent3D(w, h, 1));
    }

    private static void WriteRg16Float(IGpuDevice device, IGpuTexture tex, uint w, uint h, float xVal, float yVal)
    {
        var data = new Half[w * h * 2];
        var hx = (Half)xVal;
        var hy = (Half)yVal;
        for (var i = 0; i < data.Length; i += 2)
        {
            data[i] = hx;
            data[i + 1] = hy;
        }
        device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = tex },
            MemoryMarshal.AsBytes(data.AsSpan()),
            new GpuTexelCopyBufferLayout { BytesPerRow = w * 4u, RowsPerImage = h },
            new GpuExtent3D(w, h, 1));
    }

    private static void WriteR8Unorm(IGpuDevice device, IGpuTexture tex, uint w, uint h, byte value)
    {
        var data = new byte[w * h];
        Array.Fill(data, value);
        device.Queue.WriteTexture(
            new GpuTexelCopyTextureInfo { Texture = tex },
            data,
            new GpuTexelCopyBufferLayout { BytesPerRow = w, RowsPerImage = h },
            new GpuExtent3D(w, h, 1));
    }

    // Only a render pass can write a depth texture. Reads the depth back: left at 0 it turns the upscalers' disocclusion test off.
    private static async Task WriteDepth32FloatAsync(GpuSession session, IGpuTexture tex, float depth)
    {
        var bytesPerRow = (tex.Width * 4u + 255u) / 256u * 256u;
        using var copy = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "test.depthCopy",
            Size = bytesPerRow * tex.Height,
            Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc,
        });
        using var encoder = session.Device.CreateCommandEncoder();
        using (var pass = encoder.BeginRenderPass(new GpuRenderPassDescriptor
        {
            ColorAttachments = [],
            DepthStencilAttachment = new GpuRenderPassDepthStencilAttachment
            {
                View = tex.CreateView(),
                DepthLoadOp = GpuLoadOp.Clear,
                DepthStoreOp = GpuStoreOp.Store,
                DepthClearValue = depth,
            },
        }))
        {
            pass.End();
        }
        encoder.CopyTextureToBuffer(
            new GpuTexelCopyTextureInfo { Texture = tex },
            new GpuTexelCopyBufferInfo { Buffer = copy, BytesPerRow = bytesPerRow },
            new GpuExtent3D(tex.Width, tex.Height, 1));
        using var commands = encoder.Finish();
        session.Device.Queue.Submit([commands]);

        var bytes = await session.ReadBufferAsync(copy);
        for (var y = 0; y < (int)tex.Height; y++)
        {
            foreach (var texel in MemoryMarshal.Cast<byte, float>(bytes.AsSpan(y * (int)bytesPerRow, (int)tex.Width * 4)))
                Assert.Equal(depth, texel);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpscaleFullReactiveWeightEliminatesHistoryBleedInTsrAndFsr(bool useFsr)
    {
        const uint size = 16u;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        using var srcColor = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.srcColor",
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        using var srcDepth = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.srcDepth",
            Format = GpuTextureFormat.Depth32Float,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        using var srcMotion = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.srcMotion",
            Format = GpuTextureFormat.Rg16Float,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        using var srcReactive = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.srcReactive",
            Format = GpuTextureFormat.R8Unorm,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
        });
        using var readback = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.upscaleOut",
            Format = GpuTextureFormat.Rgba16Float,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });
        using var dummyTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "test.target",
            Format = GpuTextureFormat.Rgba8Unorm,
            Size = new GpuExtent3D(size, size, 1),
            Usage = GpuTextureUsage.RenderAttachment,
        });

        await WriteDepth32FloatAsync(session, srcDepth, 0.5f);
        WriteRg16Float(device, srcMotion, size, size, 0f, 0f);
        WriteR8Unorm(device, srcReactive, size, size, 255);

        var tsr = useFsr ? null : new WgslTsr(session);
        var fsr = useFsr ? new WgslFsr(session) : null;
        tsr?.WarmUp();
        fsr?.WarmUp();
        await session.Pipelines.ReadyAsync();

        var reset = true;
        var path = new RenderPath("test.upscale", ["test.run"]);
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new ActionViewFeature("test.run", (g, _) =>
                {
                    var dispatch = new TemporalUpscaleDispatch(
                        g.ImportTexture("c", srcColor),
                        g.ImportTexture("d", srcDepth),
                        g.ImportTexture("m", srcMotion),
                        g.ImportTexture("r", srcReactive),
                        (size, size),
                        (size, size),
                        (0f, 0f),
                        reset,
                        Sharpness: 0f);
                    var outTex = useFsr ? fsr!.Encode(g, in dispatch) : tsr!.Encode(g, in dispatch);
                    var dst = g.ImportTexture("rb", readback);
                    g.CopyPass(
                        "copy-out",
                        new PassDeclaration
                        {
                            Reads = [GraphAccess.Read(outTex, GraphTextureUsage.CopySrc)],
                            Writes = [GraphAccess.Write(dst, GraphTextureUsage.CopyDst)],
                        },
                        (enc, r) => enc.CopyTextureToTexture(
                            new GpuTexelCopyTextureInfo { Texture = r.Texture(outTex) },
                            new GpuTexelCopyTextureInfo { Texture = r.Texture(dst) },
                            new GpuExtent3D(size, size, 1)));
                    g.Output(dst);
                }),
            ],
        });
        var view = new RenderView("v", path, dummyTarget);

        // Frame 1: sharp edge at x <= 8 red, x > 8 blue so (8, 8) history is pure red.
        WriteRgba16Float(device, srcColor, size, size, (x, _) => x <= 8 ? (1f, 0f, 0f, 1f) : (0f, 0f, 1f, 1f));
        reset = true;
        graph.Render([view]);

        // Frame 2: edge shifts left to x <= 7 red, x >= 8 blue. Red remains inside the 3x3 hull at (8, 8),
        // so reactive == 1.0 alone must reject history completely.
        WriteRgba16Float(device, srcColor, size, size, (x, _) => x <= 7 ? (1f, 0f, 0f, 1f) : (0f, 0f, 1f, 1f));
        reset = false;
        graph.Render([view]);
        var reactiveBytes = await session.ReadTextureAsync(readback);
        var reactiveHalf = MemoryMarshal.Cast<byte, Half>(reactiveBytes.AsSpan());
        var idx = (8 * (int)size + 8) * 4;
        var reactiveR = (float)reactiveHalf[idx + 0];
        var reactiveB = (float)reactiveHalf[idx + 2];

        // Ground truth: exact same Frame 2 input with history reset (0% history).
        reset = true;
        graph.Render([view]);
        var baselineBytes = await session.ReadTextureAsync(readback);
        var baselineHalf = MemoryMarshal.Cast<byte, Half>(baselineBytes.AsSpan());
        var baselineR = (float)baselineHalf[idx + 0];
        var baselineB = (float)baselineHalf[idx + 2];

        Assert.True(baselineB > 0.7f, $"Expected strong blue center pixel in baseline (got {baselineB:F4}).");
        Assert.InRange(MathF.Abs(reactiveR - baselineR), 0f, 0.002f);
        Assert.InRange(MathF.Abs(reactiveB - baselineB), 0f, 0.002f);
    }

    [Fact]
    public async Task TsrVarianceClippingTightensUnderHighMotionInsteadOfClampingOutwardToHull()
    {
        const uint size = 32u;
        const int probeX = 4;
        const int probeY = 16;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var device = session.Device;

        async Task<float> RunCenterRedAsync(float mvX)
        {
            using var srcColor = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.color",
                Format = GpuTextureFormat.Rgba16Float,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
            });
            using var srcDepth = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.depth",
                Format = GpuTextureFormat.Depth32Float,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
            });
            using var srcMotion = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.motion",
                Format = GpuTextureFormat.Rg16Float,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
            });
            using var srcReactive = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.reactive",
                Format = GpuTextureFormat.R8Unorm,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
            });
            using var readback = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.out",
                Format = GpuTextureFormat.Rgba16Float,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
            });
            using var dummyTarget = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "test.var.target",
                Format = GpuTextureFormat.Rgba8Unorm,
                Size = new GpuExtent3D(size, size, 1),
                Usage = GpuTextureUsage.RenderAttachment,
            });

            await WriteDepth32FloatAsync(session, srcDepth, 0.5f);
            WriteRg16Float(device, srcMotion, size, size, mvX, 0f);
            WriteR8Unorm(device, srcReactive, size, size, 0);

            var tsr = new WgslTsr(session);
            tsr.WarmUp();
            await session.Pipelines.ReadyAsync();

            var reset = true;
            var path = new RenderPath("test.tsrVar", ["test.run"]);
            using var graph = new RenderGraph(session, new RenderGraphOptions
            {
                Features =
                [
                    new ActionViewFeature("test.run", (g, _) =>
                    {
                        var dispatch = new TemporalUpscaleDispatch(
                            g.ImportTexture("c", srcColor),
                            g.ImportTexture("d", srcDepth),
                            g.ImportTexture("m", srcMotion),
                            g.ImportTexture("r", srcReactive),
                            (size, size),
                            (size, size),
                            (0f, 0f),
                            reset,
                            Sharpness: 0f);
                        var outTex = tsr.Encode(g, in dispatch);
                        var dst = g.ImportTexture("rb", readback);
                        g.CopyPass(
                            "copy-out",
                            new PassDeclaration
                            {
                                Reads = [GraphAccess.Read(outTex, GraphTextureUsage.CopySrc)],
                                Writes = [GraphAccess.Write(dst, GraphTextureUsage.CopyDst)],
                            },
                            (enc, r) => enc.CopyTextureToTexture(
                                new GpuTexelCopyTextureInfo { Texture = r.Texture(outTex) },
                                new GpuTexelCopyTextureInfo { Texture = r.Texture(dst) },
                                new GpuExtent3D(size, size, 1)));
                        g.Output(dst);
                    }),
                ],
            });
            var view = new RenderView("v", path, dummyTarget);

            // Accumulate 6 steady frames of history at (0.96, 0.96, 0.96) -> Karis Y = 0.4898.
            // Reprojection chain from (4, 16) with mvX = 4 stays inside [0, 32) for all 6 frames.
            WriteRgba16Float(device, srcColor, size, size, static (_, _) => (0.96f, 0.96f, 0.96f, 1f));
            for (var f = 0; f < 6; f++)
            {
                reset = f == 0;
                graph.Render([view]);
            }

            // On the probe frame, (4, 16)'s cross is 0.1 (Karis Y = 0.0909) and its 4 corners are 10.0 (Karis Y = 0.9091).
            // Thus mu = 0.2727, sigma = 0.2033, hull_max = 0.5000, and mu + 0.65 * sigma = 0.4048.
            // History Y = 0.4898 sits strictly between mu + 0.65 * sigma and hull_max, so high motion must clip it.
            WriteRgba16Float(device, srcColor, size, size, static (x, y) =>
            {
                var dx = Math.Abs(x - probeX);
                var dy = Math.Abs(y - probeY);
                if (dx == 1 && dy == 1) return (10f, 10f, 10f, 1f);
                return (0.1f, 0.1f, 0.1f, 1f);
            });
            reset = false;
            graph.Render([view]);

            var outBytes = await session.ReadTextureAsync(readback);
            var outHalf = MemoryMarshal.Cast<byte, Half>(outBytes.AsSpan());
            return (float)outHalf[(probeY * (int)size + probeX) * 4];
        }

        var staticR = await RunCenterRedAsync(mvX: 0f);
        var movingR = await RunCenterRedAsync(mvX: 4f);

        Assert.True(staticR > 0.65f, $"Static frame should retain unclipped history inside hull (got {staticR:F4}).");
        Assert.InRange(movingR, 0.34f, 0.52f);
        Assert.True(movingR < staticR - 0.15f, $"High-motion TSR must clip tighter than hull_max (moving={movingR:F4}, static={staticR:F4}).");
    }

    private sealed class MotionCaptureHolder
    {
        public IGpuTexture? Motion;
        public IGpuTexture? Reactive;
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task DeformedMeshOutputsPerVertexMotionVectorsAndZeroReactiveOnBothPathsAndPreservesOnRedraw(string pathId)
    {
        const int size = 64;
        var capture = new MotionCaptureHolder();
        const string captureFeatureId = "test.capture_motion";
        var capturePlugin = new PluginDefinition(
            "test.motionCapture",
            requires: [RenderPlugin.Plugin, ForwardPlusPlugin.Plugin, DeferredPlugin.Plugin],
            register:
            [
                RenderFeatureEntry.Define(
                    captureFeatureId,
                    ctx => new ActionViewFeature(
                        captureFeatureId,
                        (g, _) =>
                        {
                            var mv = g.TryPublished<GraphTexture>(PublishedResources.MotionVectors);
                            var rm = g.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);
                            if (mv is null || rm is null || capture.Motion is null || capture.Reactive is null) return;
                            var dstMv = g.ImportTexture("capture.mv", capture.Motion);
                            var dstRm = g.ImportTexture("capture.rm", capture.Reactive);
                            g.CopyPass(
                                "capture-motion",
                                new PassDeclaration
                                {
                                    Reads =
                                    [
                                        GraphAccess.Read(mv.Value, GraphTextureUsage.CopySrc),
                                        GraphAccess.Read(rm.Value, GraphTextureUsage.CopySrc),
                                    ],
                                    Writes =
                                    [
                                        GraphAccess.Write(dstMv, GraphTextureUsage.CopyDst),
                                        GraphAccess.Write(dstRm, GraphTextureUsage.CopyDst),
                                    ],
                                },
                                (enc, r) =>
                                {
                                    var ext = new GpuExtent3D((uint)size, (uint)size, 1);
                                    enc.CopyTextureToTexture(
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(mv.Value) },
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(dstMv) },
                                        ext);
                                    enc.CopyTextureToTexture(
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(rm.Value) },
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(dstRm) },
                                        ext);
                                });
                            g.Output(dstMv);
                            g.Output(dstRm);
                        },
                        after: [MotionVectorsFeature.FeatureId]),
                    runsIn: RenderPathKind.Scene3D),
            ],
            start: async (ctx, _, _) =>
            {
                var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
                if (renderer is null) return;
                await renderer.OnSession(r =>
                {
                    capture.Motion = r.Session.CreateTexture(new GpuTextureDescriptor
                    {
                        Label = "test.capture.mv",
                        Format = GpuTextureFormat.Rg16Float,
                        Size = new GpuExtent3D((uint)size, (uint)size, 1),
                        Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
                    });
                    capture.Reactive = r.Session.CreateTexture(new GpuTextureDescriptor
                    {
                        Label = "test.capture.rm",
                        Format = GpuTextureFormat.R8Unorm,
                        Size = new GpuExtent3D((uint)size, (uint)size, 1),
                        Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
                    });
                }).ConfigureAwait(false);
            });

        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, capturePlugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject
            {
                ["enabled"] = true,
                ["backend"] = "tsr",
                ["renderScale"] = 1.0,
                ["sharpness"] = 0.0,
            });

            var quad = Primitives.CreateQuad(2.5f, 2.5f);
            var vCount = quad.Positions.Length / 3;
            var ibm = new float[16];
            ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
            var joints = new ushort[vCount * 4];
            var weights = new ushort[vCount * 4];
            for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;
            var offsets = new uint[vCount + 1];
            for (var v = 0; v <= vCount; v++) offsets[v] = (uint)v;
            var morphTargets = new byte[vCount];
            var morphPos = new float[vCount * 3];
            var morphNorm = new float[vCount * 3];
            for (var v = 0; v < vCount; v++) morphPos[v * 3 + 1] = 1.0f; // +1Y per unit morph weight

            var baked = BakedMesh.FromMeshData(quad) with
            {
                Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
                Joints = joints,
                Weights = weights,
                MorphDeltas = new BakedMorphDeltas
                {
                    Offsets = offsets,
                    Targets = morphTargets,
                    Positions = morphPos,
                    Normals = morphNorm,
                },
            };
            var meshH = app.Assets.Create("icicle.mesh:deform_mv_quad", baked);
            var matH = app.Assets.Create("icicle.material:deform_mv_mat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)0.7, (JsonNode?)0.7, (JsonNode?)0.7, (JsonNode?)1.0 },
                }));

            var skeleton = app.World.Spawn();
            app.World.Insert(skeleton, RigComponents.Skeleton.Init());
            app.World.Insert(skeleton, CoreComponents.Transform.Init());

            var joint = app.World.Spawn();
            app.World.Insert(joint, RigComponents.Joint.Init(("skeleton", skeleton), ("index", 0u)));
            app.World.Insert(joint, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));

            var morphWeights0 = new float[RigComponents.MaxMorphWeights];
            var meshEntity = app.World.Spawn();
            app.World.Insert(meshEntity, CoreComponents.Transform.Init()); // rigid root stays at Identity
            app.World.Insert(meshEntity, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            app.World.Insert(meshEntity, RigComponents.SkinnedMesh.Init(("skeleton", skeleton)));
            app.World.Insert(meshEntity, RigComponents.MorphWeights.Init(("weights", morphWeights0)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            // Warm up pipelines and establish Frame 1 deformed pose at (0, 0, 0).
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Frame 2: rigid root stays Identity; joint shifts +0.4X and morph target shifts +0.25Y.
            const float dx = 0.4f;
            const float dy = 0.25f;
            app.World.Insert(joint, CoreComponents.Transform.Init(("translation", new[] { dx, 0f, 0f })));
            var morphWeights1 = new float[RigComponents.MaxMorphWeights];
            morphWeights1[0] = dy;
            app.World.Insert(meshEntity, RigComponents.MorphWeights.Init(("weights", morphWeights1)));
            app.Step(1.0 / 60.0);

            var session = Renderer.Of(app).Session;
            async Task<(float MvX, float MvY, byte Reactive)> ReadCenterAsync()
            {
                var mvBytes = await session.ReadTextureAsync(capture.Motion!);
                var rmBytes = await session.ReadTextureAsync(capture.Reactive!);
                var mvHalf = MemoryMarshal.Cast<byte, Half>(mvBytes.AsSpan());
                var p = (size / 2) * size + (size / 2);
                return ((float)mvHalf[p * 2], (float)mvHalf[p * 2 + 1], rmBytes[p]);
            }

            // Analytical expected motion in render pixels: prevPx - currPx at z=0, distance=4, fovY=pi/4, height=64.
            var pxPerUnit = size / (2f * 4f * MathF.Tan(MathF.PI / 8f));
            var expectedMvX = -dx * pxPerUnit;
            var expectedMvY = dy * pxPerUnit;

            var (mvX, mvY, reactive) = await ReadCenterAsync();
            Assert.InRange(mvX, expectedMvX - 0.15f, expectedMvX + 0.15f);
            Assert.InRange(mvY, expectedMvY - 0.15f, expectedMvY + 0.15f);
            Assert.Equal((byte)0, reactive);

            // Redraw (Advances = false) must preserve identical motion vectors and reactive mask without overwriting prev positions.
            Assert.True(app.Redraw());
            var (mvXRedraw, mvYRedraw, reactiveRedraw) = await ReadCenterAsync();
            Assert.InRange(mvXRedraw, expectedMvX - 0.15f, expectedMvX + 0.15f);
            Assert.InRange(mvYRedraw, expectedMvY - 0.15f, expectedMvY + 0.15f);
            Assert.Equal((byte)0, reactiveRedraw);

            foreach (var (key, pipe) in session.Pipelines.Entries())
            {
                Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            }
        }
        finally
        {
            capture.Motion?.Destroy();
            capture.Motion?.Dispose();
            capture.Reactive?.Destroy();
            capture.Reactive?.Dispose();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeformedMeshMovingFromBehindCameraRejectsHistoryWithFullReactiveAndZeroInvertedMotion()
    {
        const int size = 64;
        var capture = new MotionCaptureHolder();
        const string captureFeatureId = "test.capture_motion_behind";
        var capturePlugin = new PluginDefinition(
            "test.motionCaptureBehind",
            requires: [RenderPlugin.Plugin, ForwardPlusPlugin.Plugin],
            register:
            [
                RenderFeatureEntry.Define(
                    captureFeatureId,
                    _ => new ActionViewFeature(
                        captureFeatureId,
                        (g, _) =>
                        {
                            var mv = g.TryPublished<GraphTexture>(PublishedResources.MotionVectors);
                            var rm = g.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);
                            if (mv is null || rm is null || capture.Motion is null || capture.Reactive is null) return;
                            var dstMv = g.ImportTexture("capture.behind.mv", capture.Motion);
                            var dstRm = g.ImportTexture("capture.behind.rm", capture.Reactive);
                            g.CopyPass(
                                "capture-motion-behind",
                                new PassDeclaration
                                {
                                    Reads =
                                    [
                                        GraphAccess.Read(mv.Value, GraphTextureUsage.CopySrc),
                                        GraphAccess.Read(rm.Value, GraphTextureUsage.CopySrc),
                                    ],
                                    Writes =
                                    [
                                        GraphAccess.Write(dstMv, GraphTextureUsage.CopyDst),
                                        GraphAccess.Write(dstRm, GraphTextureUsage.CopyDst),
                                    ],
                                },
                                (enc, r) =>
                                {
                                    var ext = new GpuExtent3D((uint)size, (uint)size, 1);
                                    enc.CopyTextureToTexture(
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(mv.Value) },
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(dstMv) },
                                        ext);
                                    enc.CopyTextureToTexture(
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(rm.Value) },
                                        new GpuTexelCopyTextureInfo { Texture = r.Texture(dstRm) },
                                        ext);
                                });
                            g.Output(dstMv);
                            g.Output(dstRm);
                        },
                        after: [MotionVectorsFeature.FeatureId]),
                    runsIn: RenderPathKind.Scene3D),
            ],
            start: async (ctx, _, _) =>
            {
                var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
                if (renderer is null) return;
                await renderer.OnSession(r =>
                {
                    capture.Motion = r.Session.CreateTexture(new GpuTextureDescriptor
                    {
                        Label = "test.capture.behind.mv",
                        Format = GpuTextureFormat.Rg16Float,
                        Size = new GpuExtent3D((uint)size, (uint)size, 1),
                        Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
                    });
                    capture.Reactive = r.Session.CreateTexture(new GpuTextureDescriptor
                    {
                        Label = "test.capture.behind.rm",
                        Format = GpuTextureFormat.R8Unorm,
                        Size = new GpuExtent3D((uint)size, (uint)size, 1),
                        Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
                    });
                }).ConfigureAwait(false);
            });

        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, capturePlugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject
            {
                ["enabled"] = true,
                ["backend"] = "tsr",
                ["renderScale"] = 1.0,
                ["sharpness"] = 0.0,
            });

            var quad = Primitives.CreateQuad(2.5f, 2.5f);
            var vCount = quad.Positions.Length / 3;
            var ibm = new float[16];
            ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
            var joints = new ushort[vCount * 4];
            var weights = new ushort[vCount * 4];
            for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;

            var baked = BakedMesh.FromMeshData(quad) with
            {
                Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
                Joints = joints,
                Weights = weights,
            };
            var meshH = app.Assets.Create("icicle.mesh:deform_behind_quad", baked);
            var matH = app.Assets.Create("icicle.material:deform_behind_mat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = new JsonArray { (JsonNode?)0.7, (JsonNode?)0.7, (JsonNode?)0.7, (JsonNode?)1.0 },
                }));

            var skeleton = app.World.Spawn();
            app.World.Insert(skeleton, RigComponents.Skeleton.Init());
            app.World.Insert(skeleton, CoreComponents.Transform.Init());

            // Place the deformed quad BEHIND the camera (camera is at z = +4 looking -Z; joint at z = +6 -> prev_clip.w = -2 < 0).
            var joint = app.World.Spawn();
            app.World.Insert(joint, RigComponents.Joint.Init(("skeleton", skeleton), ("index", 0u)));
            app.World.Insert(joint, CoreComponents.Transform.Init(("translation", new[] { 0.5f, 0f, 6.0f })));

            var meshEntity = app.World.Spawn();
            app.World.Insert(meshEntity, CoreComponents.Transform.Init());
            app.World.Insert(meshEntity, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            app.World.Insert(meshEntity, RigComponents.SkinnedMesh.Init(("skeleton", skeleton)));

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            // Warm up pipelines and establish previous deformed pose behind the camera (has_prev = 1, prev_clip.w < 0).
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Move the deformed quad into view right in front of the camera at (0, 0, 0).
            app.World.Insert(joint, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            var session = Renderer.Of(app).Session;
            var mvBytes = await session.ReadTextureAsync(capture.Motion!);
            var rmBytes = await session.ReadTextureAsync(capture.Reactive!);
            var mvHalf = MemoryMarshal.Cast<byte, Half>(mvBytes.AsSpan());
            var p = (size / 2) * size + (size / 2);
            var mvX = (float)mvHalf[p * 2];
            var mvY = (float)mvHalf[p * 2 + 1];
            var reactive = rmBytes[p];

            Assert.Equal((byte)255, reactive);
            Assert.Equal(0f, mvX);
            Assert.Equal(0f, mvY);
        }
        finally
        {
            capture.Motion?.Destroy();
            capture.Motion?.Dispose();
            capture.Reactive?.Destroy();
            capture.Reactive?.Dispose();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task RigidOnlySceneWithUpscalingEmitsZeroDeformMotionPasses()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject
            {
                ["enabled"] = true,
                ["backend"] = "tsr",
                ["renderScale"] = 0.5,
            });
            var meshH = app.Assets.Create("icicle.mesh:rigid_mv_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.6f, 0.6f, 0.6f)));
            var matH = app.Assets.Create("icicle.material:rigid_mv_mat", MaterialData.Create(BuiltInShadingModels.Pbr));
            var box = app.World.Spawn();
            app.World.Insert(box, CoreComponents.Transform.Init());
            app.World.Insert(box, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var snap = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            Assert.NotNull(snap);
            var passIds = snap!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            Assert.Contains(passIds, id => id.EndsWith("/motionVectors", StringComparison.Ordinal));
            Assert.DoesNotContain(passIds, id => id.Contains("deform", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
