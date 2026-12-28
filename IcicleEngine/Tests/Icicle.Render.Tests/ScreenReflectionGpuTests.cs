using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class ScreenReflectionGpuTests
{
    private const int Size = 128;
    private static readonly Vector3 Eye = new(0f, 2f, 4f);
    private static readonly Quaternion Look = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.35f);
    private const float FovY = MathF.PI / 3f;

    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-ssr";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);

        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Images[path] = image;
            return Task.CompletedTask;
        };
    }

    /// <summary>A metal floor at y = 0 under a dim blue sky light, and a red panel 2 m high that stands on it, 4 m in front of the eye's foot.</summary>
    private sealed class Stage : IAsyncDisposable
    {
        private readonly IGpu _gpu;
        private readonly TestGpuHost _host;
        private readonly Entity _post;
        public App App { get; }

        private Stage(IGpu gpu, TestGpuHost host, App app)
        {
            (_gpu, _host, App) = (gpu, host, app);
            _post = app.World.Spawn(LightingComponents.PostProcess.Init());
        }

        public static async Task<Stage> CreateAsync(string path, float roughness, bool orthographic = false)
        {
            var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
            var host = new TestGpuHost(gpu);
            var app = App.Create(new AppOptions(
                Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
                Host: host));
            await app.StartAsync();
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = Size, ["height"] = Size });
            var stage = new Stage(gpu, host, app);
            app.World.Spawn(CoreComponents.Transform.Init(), LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"), ("horizonColor", new[] { 0f, 0f, 0.3f }), ("zenithColor", new[] { 0f, 0f, 0.3f }), ("groundColor", new[] { 0f, 0f, 0.3f })));
            stage.Box("floor", new(0f, -0.1f, -6f), new(12f, 0.1f, 14f), BuiltInShadingModels.Pbr, 1f, 1f, 1f, roughness);
            stage.Box("panel", new(0f, 1f, -4f), new(1f, 1f, 0.05f), BuiltInShadingModels.Unlit, 0.8f, 0.1f, 0.05f, 1f);
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { Eye.X, Eye.Y, Eye.Z }), ("rotation", new[] { Look.X, Look.Y, Look.Z, Look.W })),
                orthographic
                    ? CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 8f), ("near", 0.1f), ("far", 100f))
                    : CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", FovY), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", path), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            return stage;
        }

        private void Box(string name, Vector3 center, Vector3 halfExtents, ShadingModelDefinition model, float r, float g, float b, float roughness)
        {
            var parameters = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(r, g, b, 1.0) };
            if (model == BuiltInShadingModels.Pbr) (parameters["metallicFactor"], parameters["roughnessFactor"]) = (1.0, roughness);
            App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { center.X, center.Y, center.Z })),
                MeshRendererComponents.MeshRenderer.Init(
                    ("mesh", App.Assets.Create($"icicle.mesh:{name}", BakedMesh.FromMeshData(Primitives.CreateBox(halfExtents.X, halfExtents.Y, halfExtents.Z)))),
                    ("material", App.Assets.Create($"icicle.material:{name}", MaterialData.Create(model, parameters)))));
        }

        public void Set(params (string Name, object? Value)[] post) =>
            App.World.Insert(_post, LightingComponents.PostProcess.Init([("tonemap", "none"), ("exposure", 0f), .. post]));

        public async Task<RgbaImage> ShootAsync(params (string Name, object? Value)[] post)
        {
            Set(post);
            var device = Renderer.Of(App).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);
            App.Step(1.0 / 60.0);
            await CallRpcAsync(App, "render.ready");
            App.Step(1.0 / 60.0);
            var image = await ScreenshotAsync();
            var error = await device.PopErrorScopeAsync();
            Assert.True(error is null, $"WebGPU validation error: {error?.Message}");
            foreach (var (key, pipeline) in Renderer.Of(App).Session.Pipelines.Entries())
                Assert.True(pipeline.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipeline.Diagnostics.Select(d => d.Message))}");
            return image;
        }

        public async Task<RgbaImage> ScreenshotAsync()
        {
            await CallRpcAsync(App, "render.screenshot", new JsonObject { ["path"] = "shot.png" });
            return _host.Images["shot.png"];
        }

        public async Task<bool> HasPassAsync()
        {
            var snapshot = (JsonObject?)await CallRpcAsync(App, "render.graph_snapshot");
            return snapshot!["passes"]!.AsArray().Any(p => p!["id"]!.GetValue<string>().Contains("ssr", StringComparison.Ordinal));
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            _gpu.Dispose();
        }
    }

    private static Vector3 Pixel(RgbaImage image, (int X, int Y) at)
    {
        var i = (at.Y * image.Width + at.X) * 4;
        return new(image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]);
    }

    /// <summary>The pixel a point of the world is drawn at.</summary>
    private static (int X, int Y) PixelOf(Vector3 world, bool orthographic = false)
    {
        var p = Vector3.Transform(world - Eye, Quaternion.Conjugate(Look));
        var half = orthographic ? 4f : MathF.Tan(FovY / 2f) * -p.Z;
        return ((int)MathF.Floor((p.X / half * 0.5f + 0.5f) * Size), (int)MathF.Floor((0.5f - p.Y / half * 0.5f) * Size));
    }

    private static readonly (string, object?)[] On = [("ssrEnabled", 1u)];

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, false)]
    [InlineData(VisibilityBufferRenderer.PathId, false)]
    [InlineData(ForwardPlusRenderer.PathId, true)]
    public async Task AMirrorFloorShowsWhatStandsOnItInPlaceOfTheSkyLight(string path, bool orthographic)
    {
        await using var stage = await Stage.CreateAsync(path, roughness: 0.03f, orthographic);
        var off = await stage.ShootAsync();
        Assert.False(await stage.HasPassAsync());
        var on = await stage.ShootAsync(On);
        Assert.True(await stage.HasPassAsync());

        var panel = Pixel(on, PixelOf(new(0f, 1f, -3.95f), orthographic));
        Assert.True(panel.X > 200f && panel.Z < 70f, $"The panel is {panel}.");
        // A point of the panel is seen in the floor where the line to its mirror image below the floor goes.
        foreach (var (x, y) in new[] { (0f, 0.4f), (0f, 1f), (0.6f, 1.6f), (-0.7f, 0.8f) })
        {
            var at = PixelOf(new(x, -y, -3.95f), orthographic);
            Assert.True(Pixel(off, at).Z > 120f && Pixel(off, at).X < 20f, $"Without reflections the floor at {at} is {Pixel(off, at)}.");
            Assert.True(Vector3.Abs(Pixel(on, at) - panel) is { X: <= 6f, Y: <= 6f, Z: <= 6f }, $"[{path}] The floor at {at} is {Pixel(on, at)}, the panel {panel}.");
        }
        // Beside and above the mirror image the reflected ray meets nothing: the sky light stays as it was.
        foreach (var (x, y) in new[] { (1.5f, 1f), (-1.5f, 0.5f), (0f, 2.5f) })
        {
            var at = PixelOf(new(x, -y, -3.95f), orthographic);
            Assert.True(Vector3.Abs(Pixel(on, at) - Pixel(off, at)) is { X: <= 1f, Y: <= 1f, Z: <= 1f }, $"[{path}] The floor at {at} went from {Pixel(off, at)} to {Pixel(on, at)}.");
        }
    }

    [Fact]
    public async Task RoughFloorsBlurWhatTheyReflectAndTheRoughestReflectNothing()
    {
        async Task<(float Inside, float Outside)> RedAsync(float roughness)
        {
            await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId, roughness);
            var image = await stage.ShootAsync([.. On, ("ssrMaxRoughness", 0.8f)]);
            return (Pixel(image, PixelOf(new(0.85f, -1.6f, -3.95f))).X, Pixel(image, PixelOf(new(1.2f, -1.6f, -3.95f))).X);
        }

        var sharp = await RedAsync(0.03f);
        var blurred = await RedAsync(0.5f);
        var rough = await RedAsync(0.95f);
        Assert.True(sharp is { Inside: > 200f, Outside: < 20f }, $"{sharp}");
        Assert.True(blurred.Outside > sharp.Outside + 15f && blurred.Inside < sharp.Inside - 10f && blurred.Inside > blurred.Outside, $"{sharp} against {blurred}");
        Assert.True(rough is { Inside: < 20f, Outside: < 20f }, $"{rough}");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task TurningReflectionsOnNeverLeavesTheFloorUndrawn(string path)
    {
        await using var stage = await Stage.CreateAsync(path, roughness: 0.03f);
        var at = PixelOf(new(1.5f, -1f, -3.95f));
        var before = Pixel(await stage.ShootAsync(), at);
        stage.Set(On);
        for (var frame = 0; frame < 4; frame++)
        {
            stage.App.Step(1.0 / 60.0);
            var now = Pixel(await stage.ScreenshotAsync(), at);
            Assert.True(Vector3.Distance(before, now) <= 2f, $"Frame {frame}: the floor went from {before} to {now}.");
        }
    }
}
