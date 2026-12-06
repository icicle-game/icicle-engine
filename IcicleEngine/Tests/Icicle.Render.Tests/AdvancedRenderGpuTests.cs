using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.Upscale;
using Icicle.Render.VisibilityBuffer;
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

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    [Fact]
    public async Task VisibilityBufferRendersCubeMatchingForwardPlusCenterHit()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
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

            // Switch camera to icicle.visibilityBuffer.
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0.04f, 0.06f, 0.12f, 1.0f })));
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
    public async Task VisibilityBufferResolvesShadingBinWithMoreTilesThanOneDispatchDimension()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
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
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0.04f, 0.06f, 0.12f, 1.0f })));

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

    private sealed class FailingNativeUpscaler(bool failCreate) : INativeUpscaler, INativeUpscalerContext
    {
        public UpscaleKind Kind => UpscaleKind.Fsr3;
        public NativeUpscalerCapabilities Capabilities { get; } = new(true, true, true, true, true);
        public bool IsSupported(GpuAdapterInfo? adapterInfo = null) => true;
        public UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query) =>
            UpscaleMath.QueryDefaultResolution(query, Kind);
        public INativeUpscalerContext CreateContext(IGpuDevice device, NativeUpscalerConfig config) =>
            failCreate ? throw new InvalidOperationException("driver refused the context") : this;
        public bool Evaluate(NativeUpscalerDispatchInputs inputs) => false;
        public void Dispose() { }
    }

    [Theory]
    [InlineData(true, "driver refused the context")]
    [InlineData(false, "did not run")]
    public async Task NativeUpscalerFailureFailsTheFrameInsteadOfFallingBack(bool failCreate, string reason)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu) { Upscaler = new FailingNativeUpscaler(failCreate) };
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject
            {
                ["backend"] = "fsr3",
                ["renderScale"] = 0.5,
            });

            var error = Assert.Throws<IcicleError>(() => app.Step(1.0 / 60.0));
            Assert.Equal(IcicleErrorCodes.BadState, error.Code);
            Assert.Contains("Upscaler \"fsr3\" failed", error.Message);
            Assert.Contains(reason, error.Message);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task UpscaleTsrWgslFsrAndFsr1ReconstructLowResToHighResWithoutNaN()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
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
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default, GiPlugin.Plugin], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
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
                    ["projection"] = new JsonObject { ["kind"] = "perspective", ["fovY"] = MathF.PI / 4f },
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
    public async Task IdleEditModeViewWithTemporalUpscalingAsksForOneFullJitterCycleThenStops()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject { ["backend"] = "tsr", ["renderScale"] = 0.5 });
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            var redraw = new CountingRedraw();
            app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
            var view = Assert.Single(app.World.GetObjectResource<RenderViews>(RenderViews.Resource)!.Views);
            var phases = view.Upscaling!.JitterPhaseCount;

            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0.2f, 3f })));
            Assert.Equal(1 + phases, StepWhileRequested(app, redraw));
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject { ["backend"] = "none" });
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
            Plugins: [RenderPlugins.Default, GiPlugin.Plugin],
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
            Plugins: [RenderPlugins.Default],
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

            var probe = (JsonObject?)await CallRpcAsync(app, "lightmap.sample_probe", new JsonObject
            {
                ["position"] = new JsonArray { (JsonNode?)0.0, (JsonNode?)0.5, (JsonNode?)0.0 },
            });
            Assert.True(probe!["hasProbes"]!.GetValue<bool>());
            Assert.True(probe["insideBounds"]!.GetValue<bool>());

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            var shot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "lm.png" });
            Assert.False(shot!["likelyBlank"]!.GetValue<bool>());

            var cleared = (JsonObject?)await CallRpcAsync(app, "lightmap.clear");
            Assert.True(cleared!["cleared"]!.GetValue<bool>());
            Assert.Equal(2, cleared["clearedEntities"]!.GetValue<int>());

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
    public async Task ParticlePluginCompilesAllShadersSimulatesSortsRendersAndServesRpcs()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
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
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu), Mode: AppMode.Edit));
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
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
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
}
