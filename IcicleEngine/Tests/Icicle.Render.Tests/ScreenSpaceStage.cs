using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Deferred;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

/// <summary>A white floor at y = 0 under a dim blue sky light, and an evenly glowing panel that stands on it, 4 m in front of the eye's foot.</summary>
internal sealed class ScreenSpaceStage : IAsyncDisposable
{
    public const int Size = 256;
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

    private readonly RecordingGpu _gpu;
    private readonly TestGpuHost _host;
    private readonly Entity _post;
    public Entity Sun { get; }
    private Entity _sky;
    private Entity _camera;
    private (Vector3 Eye, Quaternion Look) _view = (Eye, Look);
    public App App { get; }

    /// <summary>What the device allows; null for what it can.</summary>
    public GpuLimits? Limits { set => _gpu.LastDevice!.OverrideLimits = value; }

    private ScreenSpaceStage(RecordingGpu gpu, TestGpuHost host, App app)
    {
        (_gpu, _host, App) = (gpu, host, app);
        _post = app.World.Spawn(LightingComponents.PostProcess.Init());
        Sun = app.World.Spawn(CoreComponents.Transform.Init(), LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
    }

    /// <summary>An empty stage in white sunlight that casts shadows.</summary>
    public static Task<ScreenSpaceStage> SunlitAsync(string path, Vector3 toSun, params (string Name, object? Value)[] sun) => SunlitAsync(path, toSun, [], sun);

    /// <summary>An empty stage in white sunlight that casts shadows, with more Plugins.</summary>
    public static async Task<ScreenSpaceStage> SunlitAsync(string path, Vector3 toSun, PluginRef[] plugins, params (string Name, object? Value)[] sun)
    {
        var stage = await StartAsync(path, orthographic: false, plugins: plugins);
        var turn = LookRotation(-toSun);
        stage.App.World.Insert(stage.Sun, CoreComponents.Transform.Init(("rotation", new[] { turn.X, turn.Y, turn.Z, turn.W })));
        stage.App.World.Insert(stage.Sun, LightingComponents.DirectionalLight.Init([("intensity", 2f), ("castShadows", 1u), .. sun]));
        return stage;
    }

    /// <summary>The rotation that turns -Z to <paramref name="forward"/>.</summary>
    private static Quaternion LookRotation(Vector3 forward)
    {
        var back = -Vector3.Normalize(forward);
        var right = Vector3.Normalize(Vector3.Cross(MathF.Abs(back.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY, back));
        var up = Vector3.Cross(back, right);
        return Quaternion.CreateFromRotationMatrix(new Matrix4x4(right.X, right.Y, right.Z, 0, up.X, up.Y, up.Z, 0, back.X, back.Y, back.Z, 0, 0, 0, 0, 1));
    }

    public void LookFrom(Vector3 eye, Vector3 at)
    {
        _view = (eye, LookRotation(at - eye));
        App.World.Insert(_camera, CoreComponents.Transform.Init(
            ("translation", new[] { eye.X, eye.Y, eye.Z }), ("rotation", new[] { _view.Look.X, _view.Look.Y, _view.Look.Z, _view.Look.W })));
    }

    /// <summary>The pixel the camera sees a point of the world at.</summary>
    public (int X, int Y) At(Vector3 world) => PixelOf(world, _view.Eye, _view.Look, orthographic: false);

    /// <summary>The point at a height that the camera sees in the middle of a pixel.</summary>
    public Vector3 Seen((int X, int Y) pixel, float height)
    {
        var half = MathF.Tan(FovY / 2f);
        var way = Vector3.Transform(new((2f * (pixel.X + 0.5f) / Size - 1f) * half, (1f - 2f * (pixel.Y + 0.5f) / Size) * half, -1f), _view.Look);
        return _view.Eye + way * (height - _view.Eye.Y) / way.Y;
    }

    public static async Task<ScreenSpaceStage> CreateAsync(
        string path, (float White, float Metallic, float Roughness) floor, (Vector2 Size, Vector3 Color) panel, bool orthographic = false)
    {
        var stage = await StartAsync(path, orthographic);
        stage.Box("floor", new(0f, -0.1f, -6f), new(12f, 0.1f, 14f), BuiltInShadingModels.Pbr, new(floor.White), floor.Metallic, floor.Roughness);
        stage.Box("panel", new(0f, panel.Size.Y / 2f, PanelZ - 0.05f), new(panel.Size.X / 2f, panel.Size.Y / 2f, 0.05f), BuiltInShadingModels.Unlit, panel.Color);
        return stage;
    }

    /// <summary>An empty stage whose Textures may take that many bytes.</summary>
    public static Task<ScreenSpaceStage> WithTextureBudgetAsync(string path, ulong bytes) =>
        StartAsync(path, orthographic: false, new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            ["icicle.assetResidency"] = new() { ["budgets"] = new JsonObject { ["textures"] = bytes } },
        });

    /// <summary>An empty stage that a Render Path of the plugin <paramref name="game"/> draws.</summary>
    public static Task<ScreenSpaceStage> DrawnByAsync(string path, PluginDefinition game) => StartAsync(path, orthographic: false, plugins: game);

    private static async Task<ScreenSpaceStage> StartAsync(string path, bool orthographic, IReadOnlyDictionary<string, JsonObject>? configure = null, params PluginRef[] plugins)
    {
        var gpu = new RecordingGpu(NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software));
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, DeferredPlugin.Plugin, .. plugins],
            Host: host,
            Configure: configure));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = Size, ["height"] = Size });
        var stage = new ScreenSpaceStage(gpu, host, app);
        stage._sky = app.World.Spawn(EvenSky(new(0f, 0f, 0.3f)));
        stage._camera = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { Eye.X, Eye.Y, Eye.Z }), ("rotation", new[] { Look.X, Look.Y, Look.Z, Look.W })),
            orthographic
                ? CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 8f), ("near", 0.1f), ("far", 500f))
                : CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", FovY), ("near", 0.1f), ("far", 500f)),
            CameraComponents.Camera.Init(("path", path), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        return stage;
    }

    public Entity Box(string name, Vector3 center, Vector3 halfExtents, ShadingModelDefinition model, Vector3 color, float metallic = 0f, float roughness = 1f) =>
        Place(BakedMesh.FromMeshData(Primitives.CreateBox(halfExtents.X, halfExtents.Y, halfExtents.Z)), center, Quaternion.Identity, model, color, metallic, roughness, name);

    public Entity Place(
        BakedMesh mesh, Vector3 at, Quaternion turn, ShadingModelDefinition model, Vector3 color, float metallic = 0f, float roughness = 1f, string name = "thing",
        RenderState? state = null, params (string Name, JsonNode? Value)[] more)
    {
        var parameters = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(color.X, color.Y, color.Z, 1.0) };
        if (model == BuiltInShadingModels.Pbr) (parameters["metallicFactor"], parameters["roughnessFactor"]) = (metallic, roughness);
        foreach (var (key, value) in more) parameters[key] = value;
        return App.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { at.X, at.Y, at.Z }), ("rotation", new[] { turn.X, turn.Y, turn.Z, turn.W })),
            MeshRendererComponents.MeshRenderer.Init(
                ("mesh", App.Assets.Create($"icicle.mesh:{name}", mesh)),
                ("material", App.Assets.Create($"icicle.material:{name}", MaterialData.Create(model, parameters, state)))));
    }

    private static ComponentInit EvenSky(Vector3 light)
    {
        var color = new[] { light.X, light.Y, light.Z };
        return LightingComponents.SkyEnvironment.Init(("mode", "solid"), ("horizonColor", color), ("zenithColor", color), ("groundColor", color));
    }

    /// <summary>Makes the light from every side that color.</summary>
    public void LightEvenly(Vector3 light) => App.World.Insert(_sky, EvenSky(light));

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

    public async Task<RgbaImage> ScreenshotAsync(Entity? camera = null)
    {
        var options = new JsonObject { ["path"] = "shot.png" };
        if (camera is { } other) options["view"] = $"camera-{other.Raw}";
        await CallRpcAsync(App, "render.screenshot", options);
        return _host.Images["shot.png"];
    }

    public async Task<bool> HasPassAsync(string id)
    {
        var snapshot = (JsonObject?)await CallRpcAsync(App, "render.graph_snapshot");
        return snapshot!["passes"]!.AsArray().Any(p => p!["id"]!.GetValue<string>().Contains(id, StringComparison.Ordinal));
    }

    /// <summary>The Entity that is drawn at a pixel.</summary>
    public async Task<string?> PickAsync((int X, int Y) at) =>
        (await CallRpcAsync(App, "render.pick", new JsonObject { ["x"] = at.X, ["y"] = at.Y }))?["entity"]?.ToJsonString();

    public Task ShowAsync(ViewMode mode) =>
        CallRpcAsync(App, "render.set_view_mode", new JsonObject { ["camera"] = ValueCodec.EncodeEntityId(_camera), ["mode"] = mode.ToWireName() });

    /// <summary>What the pages of the sun's shadow did in the last frame: how many something looks at, were drawn, and are missing.</summary>
    public async Task<(uint Wanted, uint Drawn, uint Missing)> ShadowPagesAsync()
    {
        var pages = (await CallRpcAsync(App, "render.cluster_stats", new JsonObject { ["view"] = $"camera-{_camera.Raw}" }))!["shadowPages"];
        Assert.True(pages is not null, "The sun's shadow has no pages.");
        return (pages["wanted"]!.GetValue<uint>(), pages["drawn"]!.GetValue<uint>(), pages["missing"]!.GetValue<uint>());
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
    public static (int X, int Y) PixelOf(Vector3 world, bool orthographic = false) => PixelOf(world, Eye, Look, orthographic);

    private static (int X, int Y) PixelOf(Vector3 world, Vector3 eye, Quaternion look, bool orthographic)
    {
        var p = Vector3.Transform(world - eye, Quaternion.Conjugate(look));
        var half = orthographic ? 4f : MathF.Tan(FovY / 2f) * -p.Z;
        return ((int)MathF.Floor((p.X / half * 0.5f + 0.5f) * Size), (int)MathF.Floor((0.5f - p.Y / half * 0.5f) * Size));
    }
}
