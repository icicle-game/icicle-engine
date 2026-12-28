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

/// <summary>A white floor at y = 0 under a dim blue sky light, and an evenly glowing panel that stands on it, 4 m in front of the eye's foot.</summary>
internal sealed class ScreenSpaceStage : IAsyncDisposable
{
    private const int Size = 128;
    private static readonly Vector3 Eye = new(0f, 2f, 4f);
    private static readonly Quaternion Look = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.35f);
    private const float FovY = MathF.PI / 3f;

    /// <summary>Where the front of the panel is.</summary>
    public const float PanelZ = -3.95f;

    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-screen-space";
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

    private readonly IGpu _gpu;
    private readonly TestGpuHost _host;
    private readonly Entity _post;
    public App App { get; }

    private ScreenSpaceStage(IGpu gpu, TestGpuHost host, App app)
    {
        (_gpu, _host, App) = (gpu, host, app);
        _post = app.World.Spawn(LightingComponents.PostProcess.Init());
    }

    public static async Task<ScreenSpaceStage> CreateAsync(
        string path, (float White, float Metallic, float Roughness) floor, (Vector2 Size, Vector3 Color) panel, bool orthographic = false)
    {
        var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = Size, ["height"] = Size });
        var stage = new ScreenSpaceStage(gpu, host, app);
        app.World.Spawn(CoreComponents.Transform.Init(), LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
        app.World.Spawn(LightingComponents.SkyEnvironment.Init(
            ("mode", "solid"), ("horizonColor", new[] { 0f, 0f, 0.3f }), ("zenithColor", new[] { 0f, 0f, 0.3f }), ("groundColor", new[] { 0f, 0f, 0.3f })));
        stage.Box("floor", new(0f, -0.1f, -6f), new(12f, 0.1f, 14f), BuiltInShadingModels.Pbr, new(floor.White), floor.Metallic, floor.Roughness);
        stage.Box("panel", new(0f, panel.Size.Y / 2f, PanelZ - 0.05f), new(panel.Size.X / 2f, panel.Size.Y / 2f, 0.05f), BuiltInShadingModels.Unlit, panel.Color);
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { Eye.X, Eye.Y, Eye.Z }), ("rotation", new[] { Look.X, Look.Y, Look.Z, Look.W })),
            orthographic
                ? CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 8f), ("near", 0.1f), ("far", 100f))
                : CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", FovY), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", path), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        return stage;
    }

    private void Box(string name, Vector3 center, Vector3 halfExtents, ShadingModelDefinition model, Vector3 color, float metallic = 0f, float roughness = 1f)
    {
        var parameters = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(color.X, color.Y, color.Z, 1.0) };
        if (model == BuiltInShadingModels.Pbr) (parameters["metallicFactor"], parameters["roughnessFactor"]) = (metallic, roughness);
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

    public async Task<bool> HasPassAsync(string id)
    {
        var snapshot = (JsonObject?)await CallRpcAsync(App, "render.graph_snapshot");
        return snapshot!["passes"]!.AsArray().Any(p => p!["id"]!.GetValue<string>().Contains(id, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        _gpu.Dispose();
    }

    public static Vector3 Pixel(RgbaImage image, (int X, int Y) at)
    {
        var i = (at.Y * image.Width + at.X) * 4;
        return new(image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]);
    }

    /// <summary>The pixel a point of the world is drawn at.</summary>
    public static (int X, int Y) PixelOf(Vector3 world, bool orthographic = false)
    {
        var p = Vector3.Transform(world - Eye, Quaternion.Conjugate(Look));
        var half = orthographic ? 4f : MathF.Tan(FovY / 2f) * -p.Z;
        return ((int)MathF.Floor((p.X / half * 0.5f + 0.5f) * Size), (int)MathF.Floor((0.5f - p.Y / half * 0.5f) * Size));
    }
}
