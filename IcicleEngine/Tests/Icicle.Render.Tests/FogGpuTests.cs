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
public sealed class FogGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-fog";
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

    /// <summary>A 64 × 64 view of 60° from <see cref="Eye"/> along -Z, with colors shown as they are.</summary>
    private sealed class Stage : IAsyncDisposable
    {
        public const int Size = 64;
        public static readonly Vector3 Eye = new(0f, 3f, 0f);

        private readonly IGpu _gpu;
        private readonly TestGpuHost _host;
        private readonly Entity _post;

        public App App { get; }

        private Stage(IGpu gpu, TestGpuHost host, App app, string path, float? orthographicHeight)
        {
            (_gpu, _host, App) = (gpu, host, app);
            _post = app.World.Spawn(LightingComponents.PostProcess.Init());
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { Eye.X, Eye.Y, Eye.Z })),
                orthographicHeight is { } tall
                    ? CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", tall), ("near", 0.1f), ("far", 200f))
                    : CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 200f)),
                CameraComponents.Camera.Init(("path", path), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        }

        public static async Task<Stage> CreateAsync(string path, float? orthographicHeight = null)
        {
            var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
            var host = new TestGpuHost(gpu);
            var app = App.Create(new AppOptions(
                Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
                Host: host));
            await app.StartAsync();
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = Size, ["height"] = Size });
            return new Stage(gpu, host, app, path, orthographicHeight);
        }

        /// <summary>A direction in the world as the rotation that turns a light toward it.</summary>
        public void Sun(Vector3 toSun, float intensity, bool castShadows = false)
        {
            var axis = Vector3.Cross(Vector3.UnitZ, toSun);
            var rotation = axis.LengthSquared() < 1e-9f
                ? (toSun.Z > 0f ? Quaternion.Identity : Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI))
                : Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.UnitZ, Vector3.Normalize(toSun)), -1f, 1f)));
            App.World.Spawn(
                CoreComponents.Transform.Init(("rotation", new[] { rotation.X, rotation.Y, rotation.Z, rotation.W })),
                LightingComponents.DirectionalLight.Init(("intensity", intensity), ("castShadows", castShadows ? 1u : 0u)));
        }

        public void Sky(float[] color) =>
            App.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"), ("horizonColor", color), ("ambientIntensity", 0f)));

        public void Panel(Vector3 center, float width, float height, float[] color, bool translucent = false)
        {
            var mesh = App.Assets.Create($"icicle.mesh:panel_{center}", BakedMesh.FromMeshData(Primitives.CreateQuad(width, height)));
            var factor = new JsonArray();
            foreach (var c in color) factor.Add((JsonNode?)JsonValue.Create(c));
            var material = App.Assets.Create($"icicle.material:panel_{center}", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = factor },
                new RenderState { AlphaMode = translucent ? AlphaMode.Blend : AlphaMode.Opaque, DoubleSided = true }));
            App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { center.X, center.Y, center.Z })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        }

        public async Task<RgbaImage> ShootAsync(params (string Name, object? Value)[] post)
        {
            App.World.Insert(_post, LightingComponents.PostProcess.Init([("tonemap", "none"), ("exposure", 0f), .. post]));
            var device = Renderer.Of(App).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);
            App.Step(1.0 / 60.0);
            await CallRpcAsync(App, "render.ready");
            App.Step(1.0 / 60.0);
            await CallRpcAsync(App, "render.screenshot", new JsonObject { ["path"] = "shot.png" });
            var error = await device.PopErrorScopeAsync();
            Assert.True(error is null, $"WebGPU validation error: {error?.Message}");
            foreach (var (key, pipeline) in Renderer.Of(App).Session.Pipelines.Entries())
                Assert.True(pipeline.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipeline.Diagnostics.Select(d => d.Message))}");
            return _host.Images["shot.png"];
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            _gpu.Dispose();
        }
    }

    private static Vector3 Pixel(RgbaImage image, int x, int y)
    {
        var i = (y * image.Width + x) * 4;
        return new(image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]);
    }

    /// <summary>The direction in the world a pixel of the <see cref="Stage"/> looks along.</summary>
    private static Vector3 RayOf(int x, int y)
    {
        var tan = MathF.Tan(MathF.PI / 6f);
        return Vector3.Normalize(new(((x + 0.5f) / Stage.Size * 2f - 1f) * tan, (1f - (y + 0.5f) / Stage.Size * 2f) * tan, -1f));
    }

    private static double ToSrgbByte(double linear) =>
        255.0 * (linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055);

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task HeightFogHidesWhatTheDensityAlongTheRayHides(string path)
    {
        await using var stage = await Stage.CreateAsync(path);
        stage.Sun(Vector3.UnitY, 0f);
        stage.Sky([0.9f, 0.2f, 0.1f]);
        // A black wall 30 m away from y = -20 to y = 8; the sky above it.
        const float wall = 30f, wallTop = 8f, density = 0.05f, height = 1f, falloff = 0.25f;
        stage.Panel(new(0f, wallTop - 14f, -wall), 120f, 28f, [0f, 0f, 0f, 1f]);

        var image = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0.2f, 0.4f, 0.8f }), ("fogDensity", density),
            ("fogHeight", height), ("fogHeightFalloff", falloff), ("fogMaxOpacity", 1f), ("fogScattering", 0f));

        var sawWall = false;
        var sawSky = false;
        foreach (var (x, y) in new[] { (32, 60), (10, 48), (32, 40), (50, 33), (32, 27), (32, 18), (12, 10), (32, 3) })
        {
            var ray = RayOf(x, y);
            var toWall = wall / -ray.Z;
            var hitsWall = Stage.Eye.Y + ray.Y * toWall < wallTop;
            (sawWall, sawSky) = (sawWall || hitsWall, sawSky || !hitsWall);

            // The density summed in small steps, far past the point where the sky's ray leaves the fog.
            var distance = hitsWall ? toWall : 400.0;
            const int steps = 200_000;
            var depth = 0.0;
            for (var i = 0; i < steps; i++)
            {
                var at = Stage.Eye.Y + ray.Y * (i + 0.5) / steps * distance;
                depth += density * Math.Exp(-falloff * (at - height)) * distance / steps;
            }
            var seen = Math.Exp(-depth);
            var behind = hitsWall ? Vector3.Zero : new Vector3(0.9f, 0.2f, 0.1f);
            var fog = new Vector3(0.2f, 0.4f, 0.8f);
            var actual = Pixel(image, x, y);
            for (var c = 0; c < 3; c++)
            {
                var expected = ToSrgbByte(behind[c] * seen + fog[c] * (1.0 - seen));
                Assert.True(Math.Abs(expected - actual[c]) <= 2.0, $"[{path}] pixel ({x}, {y}) channel {c}: expected {expected:F1}, got {actual[c]} (seen {seen:F3}).");
            }
        }
        Assert.True(sawWall && sawSky);
    }

    [Fact]
    public async Task HeightFogGlowsAroundTheSunAndStopsAtItsMaxOpacity()
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId);
        stage.Sun(Vector3.Normalize(new(0.5f, 0.25f, -1f)), 2f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, -20f, -100f), 400f, 40f, [0f, 0f, 0f, 1f]);

        // So dense that nothing behind it is seen: what is left is the light of the fog.
        (string, object?)[] Fog(float scattering, float anisotropy, float maxOpacity) =>
        [
            ("fogMode", "height"), ("fogColor", new[] { 0.1f, 0.1f, 0.1f }), ("fogDensity", 1f), ("fogHeightFalloff", 0f),
            ("fogScattering", scattering), ("fogAnisotropy", anisotropy), ("fogMaxOpacity", maxOpacity),
        ];
        // The two pixels look 3.6° and 55° away from the sun.
        var (near, far) = ((46, 22), (8, 40));

        var ambient = await stage.ShootAsync(Fog(0f, 0.6f, 1f));
        var even = await stage.ShootAsync(Fog(1f, 0f, 1f));
        var forward = await stage.ShootAsync(Fog(1f, 0.6f, 1f));
        var half = await stage.ShootAsync(Fog(0f, 0.6f, 0.5f));

        foreach (var (x, y) in new[] { near, far })
        {
            Assert.Equal(ToSrgbByte(0.1), Pixel(ambient, x, y).X, 1.5);
            // Light scattered the same way in all directions: a 4π-th of what arrives.
            Assert.Equal(ToSrgbByte(0.1 + 2.0 / (4.0 * Math.PI)), Pixel(even, x, y).X, 1.5);
            Assert.Equal(ToSrgbByte(0.05), Pixel(half, x, y).X, 1.5);
        }
        Assert.Equal(255, Pixel(forward, near.Item1, near.Item2).X);
        Assert.InRange(Pixel(forward, far.Item1, far.Item2).X, ToSrgbByte(0.1) + 5, Pixel(even, far.Item1, far.Item2).X + 40);
    }

    [Fact]
    public async Task ATranslucentPanelStandsInTheSameFogAsAnOpaqueOne()
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId);
        stage.Sun(Vector3.Normalize(new(0.5f, 0.4f, -1f)), 2f);
        stage.Sky([0.3f, 0.5f, 0.9f]);
        // Side by side, and mirrored about the line of sight, so both pixels see the same fog.
        stage.Panel(new(-6f, 3f, -20f), 10f, 20f, [0.9f, 0.1f, 0f, 1f]);
        stage.Panel(new(6f, 3f, -20f), 10f, 20f, [0.9f, 0.1f, 0f, 1f], translucent: true);

        var image = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0.05f, 0.1f, 0.3f }), ("fogDensity", 0.08f),
            ("fogHeight", 2f), ("fogHeightFalloff", 0.3f), ("fogAnisotropy", 0f));

        foreach (var y in new[] { 20, 32, 46 })
        {
            var (opaque, translucent) = (Pixel(image, 15, y), Pixel(image, 48, y));
            Assert.True(Vector3.Abs(opaque - translucent) is { X: <= 2f, Y: <= 2f, Z: <= 2f }, $"Row {y}: opaque {opaque}, translucent {translucent}.");
            Assert.InRange(opaque.Z, 20f, 235f);
        }
    }

    [Fact]
    public async Task AnOrthographicViewLooksThroughTheFogAlongParallelRays()
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId, orthographicHeight: 16f);
        stage.Sun(Vector3.UnitY, 0f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(-4f, 3f, -30f), 8f, 12f, [0f, 0f, 0f, 1f]);
        stage.Panel(new(4f, 3f, -30f), 8f, 12f, [0f, 0f, 0f, 1f], translucent: true);

        const float density = 0.05f, falloff = 0.25f;
        var image = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0.5f, 0.5f, 0.5f }), ("fogDensity", density),
            ("fogHeightFalloff", falloff), ("fogScattering", 0f));

        foreach (var y in new[] { 12, 32, 52 })
        {
            // A level ray stays at one height, where the density is the same all the way.
            var height = Stage.Eye.Y + (0.5 - (y + 0.5) / Stage.Size) * 16.0;
            var expected = ToSrgbByte(0.5 * (1.0 - Math.Exp(-density * Math.Exp(-falloff * height) * 30.0)));
            Assert.Equal(expected, Pixel(image, 3, y).X, 2.0);
            Assert.Equal(expected, Pixel(image, 60, y).X, 2.0);
        }
    }
}
