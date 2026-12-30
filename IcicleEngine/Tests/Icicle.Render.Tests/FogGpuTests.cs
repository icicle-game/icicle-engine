using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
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

    /// <summary>A square view of 60° from <see cref="Eye"/> along -Z, with colors shown as they are.</summary>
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

        public static async Task<Stage> CreateAsync(string path, float? orthographicHeight = null, int size = Size)
        {
            var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
            var host = new TestGpuHost(gpu);
            var app = App.Create(new AppOptions(
                Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
                Host: host));
            await app.StartAsync();
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });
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

        public void Lamp(Vector3 position, float intensity, float range, bool castShadows = false) =>
            App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { position.X, position.Y, position.Z })),
                LightingComponents.PointLight.Init(("intensity", intensity), ("range", range), ("castShadows", castShadows ? 1u : 0u)));

        /// <summary>A black box that takes no light and gives shadow.</summary>
        public void Block(Vector3 center, Vector3 halfExtents)
        {
            var mesh = App.Assets.Create($"icicle.mesh:block_{center}", BakedMesh.FromMeshData(Primitives.CreateBox(halfExtents.X, halfExtents.Y, halfExtents.Z)));
            var material = App.Assets.Create($"icicle.material:block_{center}", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(0.0, 0.0, 0.0, 1.0) }));
            App.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { center.X, center.Y, center.Z })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        }

        public async Task<string[]> PassesAsync()
        {
            var snapshot = (JsonObject?)await CallRpcAsync(App, "render.graph_snapshot");
            return [.. snapshot!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>())];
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
    private static Vector3 RayOf(int x, int y, int size = Stage.Size)
    {
        var tan = MathF.Tan(MathF.PI / 6f);
        return Vector3.Normalize(new(((x + 0.5f) / size * 2f - 1f) * tan, (1f - (y + 0.5f) / size * 2f) * tan, -1f));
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

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task VolumetricFogInOpenSunlightIsTheHeightFogNearAndFar(string path)
    {
        await using var stage = await Stage.CreateAsync(path);
        stage.Sun(Vector3.Normalize(new(0.5f, 0.6f, -1f)), 2f);
        stage.Sky([0.3f, 0.1f, 0f]);
        // One wall ends inside the froxels, one lies past them, and the sky is above both.
        stage.Panel(new(-6f, 0f, -10f), 12f, 12f, [0f, 0f, 0f, 1f]);
        stage.Panel(new(20f, 0f, -40f), 40f, 24f, [0f, 0f, 0f, 1f]);

        (string, object?)[] Fog(uint volumetric) =>
        [
            ("fogMode", "height"), ("fogColor", new[] { 0.05f, 0.1f, 0.2f }), ("fogDensity", 0.06f), ("fogHeight", 2f),
            ("fogHeightFalloff", 0.2f), ("fogMaxOpacity", 0.9f), ("volumetricFog", volumetric), ("volumetricFogDistance", 20f),
        ];
        var plain = await stage.ShootAsync(Fog(0u));
        Assert.DoesNotContain(await stage.PassesAsync(), id => id.Contains("volumetricFog", StringComparison.Ordinal));
        var volumetric = await stage.ShootAsync(Fog(1u));
        Assert.Contains(await stage.PassesAsync(), id => id.Contains("volumetricFog", StringComparison.Ordinal));

        for (var y = 2; y < Stage.Size; y += 5)
        {
            for (var x = 2; x < Stage.Size; x += 5)
            {
                var (expected, actual) = (Pixel(plain, x, y), Pixel(volumetric, x, y));
                Assert.True(Vector3.Abs(expected - actual) is { X: <= 2f, Y: <= 2f, Z: <= 2f }, $"[{path}] ({x}, {y}): height fog {expected}, volumetric {actual}.");
            }
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task FogInTheShadeOfARoofGetsNoSunlight(string path)
    {
        await using var stage = await Stage.CreateAsync(path);
        stage.Sun(Vector3.UnitY, 3f, castShadows: true);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, 3f, -30f), 80f, 60f, [0f, 0f, 0f, 1f]);
        // The roof covers the left half of what the camera sees, from right above the eye on.
        stage.Block(new(-20f, 25f, -15f), new(20f, 0.5f, 16f));

        (string, object?)[] Fog(float scattering, uint volumetric) =>
        [
            ("fogMode", "height"), ("fogColor", new[] { 0.02f, 0.02f, 0.02f }), ("fogDensity", 0.05f), ("fogHeightFalloff", 0f),
            ("fogScattering", scattering), ("fogAnisotropy", 0f), ("volumetricFog", volumetric),
        ];
        var unlit = await stage.ShootAsync(Fog(0f, 0u));
        var lit = await stage.ShootAsync(Fog(1f, 0u));
        var volumetric = await stage.ShootAsync(Fog(1f, 1u));

        foreach (var y in new[] { 20, 32, 44 })
        {
            Assert.Equal(Pixel(unlit, 12, y).X, Pixel(volumetric, 12, y).X, 3.0);
            Assert.Equal(Pixel(lit, 51, y).X, Pixel(volumetric, 51, y).X, 3.0);
            Assert.True(Pixel(volumetric, 51, y).X - Pixel(volumetric, 12, y).X > 60f);
        }
    }

    [Fact]
    public async Task ALampLightsTheFogAroundItAndABlockShadesTheFogBehindIt()
    {
        const int size = 256;
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId, size: size);
        stage.Sun(Vector3.UnitY, 0f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, 3f, -30f), 80f, 60f, [0f, 0f, 0f, 1f]);
        var lamp = new Vector3(1f, 4f, -10f);
        const float intensity = 60f, range = 8f, density = 0.05f, g = 0.4f;
        stage.Lamp(lamp, intensity, range, castShadows: true);

        var image = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0f, 0f, 0f }), ("fogDensity", density), ("fogHeightFalloff", 0f),
            ("fogAnisotropy", g), ("volumetricFog", 1u));

        // What one scattering sends to the eye, summed in small steps along each ray.
        double Expected(int x, int y)
        {
            var ray = RayOf(x, y, size);
            var sum = 0.0;
            const int steps = 20_000;
            const double step = 30.0 / steps;
            for (var i = 0; i < steps; i++)
            {
                var t = (i + 0.5) * step;
                var toLamp = lamp - (Stage.Eye + ray * (float)t);
                var distance = (double)toLamp.Length();
                if (distance >= range) continue;
                var window = 1.0 - Math.Pow(distance / range, 4.0);
                var cos = Vector3.Dot(ray, Vector3.Normalize(toLamp));
                var phase = (1.0 - g * g) / (4.0 * Math.PI * Math.Pow(1.0 + g * g - 2.0 * g * cos, 1.5));
                sum += intensity * window * window / (distance * distance + 0.01) * phase * density * Math.Exp(-density * t) * step;
            }
            return ToSrgbByte(sum);
        }
        foreach (var (x, y) in new[] { (175, 105), (120, 100), (150, 160), (200, 60), (90, 140) })
        {
            var expected = Expected(x, y);
            Assert.InRange(expected, 15.0, 250.0);
            Assert.True(Math.Abs(expected - Pixel(image, x, y).X) <= 0.06 * expected + 2.0, $"({x}, {y}): expected {expected:F1}, got {Pixel(image, x, y).X}.");
        }

        // A block left of the lamp, close to it: the fog further left lies in its shadow, the fog to the right stays lit.
        stage.Block(new(-1f, 4f, -10f), new(0.1f, 6f, 6f));
        var blocked = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0f, 0f, 0f }), ("fogDensity", density), ("fogHeightFalloff", 0f),
            ("fogAnisotropy", g), ("volumetricFog", 1u));
        Assert.True(Pixel(image, 60, 105).X > 25f && Pixel(blocked, 60, 105).X < 0.6f * Pixel(image, 60, 105).X,
            $"Behind the block the fog went from {Pixel(image, 60, 105).X} to {Pixel(blocked, 60, 105).X}.");
        Assert.Equal(Pixel(image, 200, 60).X, Pixel(blocked, 200, 60).X, 3.0);
    }

    /// <summary>A Volume of fog and where it is, with its fields as the CPU reads them.</summary>
    private static (Entity Entity, Volume Volume, float[] Matrix) FogVolume(
        Stage stage, Vector3 at, Quaternion rotation, Vector3 scale, float density, float[] color, params (string Name, object? Value)[] volume)
    {
        var entity = stage.App.World.Spawn(
            CoreComponents.Transform.Init(
                ("translation", new[] { at.X, at.Y, at.Z }),
                ("rotation", new[] { rotation.X, rotation.Y, rotation.Z, rotation.W }),
                ("scale", new[] { scale.X, scale.Y, scale.Z })),
            VolumeComponents.Volume.Init(volume),
            LightingComponents.FogVolume.Init(("density", density), ("color", color)));
        var m = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(at);
        return (entity, stage.App.World.Get<Volume>(entity),
            [m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43]);
    }

    [Theory]
    [InlineData("box", ForwardPlusRenderer.PathId)]
    [InlineData("sphere", VisibilityBufferRenderer.PathId)]
    [InlineData("capsule", ForwardPlusRenderer.PathId)]
    public async Task AFogVolumeFogsWhatItsVolumeWeighs(string shape, string path)
    {
        const int size = 128;
        await using var stage = await Stage.CreateAsync(path, size: size);
        stage.Sun(Vector3.UnitY, 6f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, 3f, -30f), 80f, 60f, [0f, 0f, 0f, 1f]);
        const float density = 0.3f;
        var rotation = Quaternion.CreateFromYawPitchRoll(0.5f, 0.3f, 0.2f);
        var (_, volume, matrix) = FogVolume(
            stage, new(0.5f, 3.5f, -10f), rotation, new(1.5f, 1f, 1.2f), density, [1f, 0.5f, 0.25f],
            ("shape", shape), ("halfExtents", new[] { 1.5f, 1f, 2f }), ("radius", 1.2f), ("halfHeight", 1f), ("blendRadius", 1f));

        var image = await stage.ShootAsync(("fogMode", "none"), ("fogAnisotropy", 0f), ("volumetricFog", 1u));

        double Hidden(int x, int y)
        {
            var ray = RayOf(x, y, size);
            var depth = 0.0;
            const double step = 0.02;
            for (var t = step / 2; t < 20.0; t += step)
                depth += density * VolumeMath.EvaluateVolumeWeight(Stage.Eye + ray * (float)t, matrix, volume) * step;
            return 1.0 - Math.Exp(-depth);
        }
        var (inside, outside) = (0, 0);
        for (var y = 8; y < size; y += 16)
        {
            for (var x = 8; x < size; x += 16)
            {
                // A froxel is 8 pixels wide: the picture is as sharp as that.
                var around = (from dx in new[] { -8, 0, 8 } from dy in new[] { -8, 0, 8 } select Hidden(x + dx, y + dy)).ToArray();
                if (around.Min() > 0.15) inside++;
                if (around.Max() == 0.0) outside++;
                var actual = Pixel(image, x, y);
                var arrives = 6.0 / (4.0 * Math.PI);
                foreach (var (channel, albedo) in new[] { (0, 1.0), (1, 0.5), (2, 0.25) })
                {
                    var (low, high) = (ToSrgbByte(albedo * arrives * around.Min()), ToSrgbByte(albedo * arrives * around.Max()));
                    Assert.True(actual[channel] >= low - 3.0 && actual[channel] <= high + 3.0, $"{shape} ({x}, {y}) channel {channel}: expected {low:F1} to {high:F1}, got {actual[channel]}.");
                }
            }
        }
        Assert.True(inside >= 2 && outside >= 10, $"{inside} pixels look through the fog, {outside} past it.");
    }

    [Fact]
    public async Task AFogVolumeOfNegativeDensityClearsTheHeightFogInside()
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId);
        stage.Sun(Vector3.UnitY, 0f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, 3f, -30f), 80f, 60f, [0f, 0f, 0f, 1f]);
        const float density = 0.04f;
        // From 5 m to 25 m in front of the eye there is no fog, in the left half of the picture.
        FogVolume(stage, new(-20f, 3f, -15f), Quaternion.Identity, Vector3.One, -10f, [1f, 1f, 1f],
            ("shape", "box"), ("halfExtents", new[] { 20f, 30f, 10f }), ("blendRadius", 0f));

        var image = await stage.ShootAsync(
            ("fogMode", "height"), ("fogColor", new[] { 0.4f, 0.4f, 0.4f }), ("fogDensity", density), ("fogHeightFalloff", 0f), ("volumetricFog", 1u));

        double Fogged(double meters) => ToSrgbByte(0.4 * (1.0 - Math.Exp(-density * meters)));
        var slant = 1.0 / -RayOf(12, 32).Z;
        Assert.Equal(Fogged(10.0 * slant), Pixel(image, 12, 32).X, 5.0);
        Assert.Equal(Fogged(30.0 * slant), Pixel(image, 51, 32).X, 2.0);
    }

    [Theory]
    [InlineData("linear")]
    [InlineData("exp2")]
    public async Task DistanceFogStartsAtTheEyeAlsoWhereAFogVolumeIsInTheScene(string mode)
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId);
        stage.Sun(Vector3.UnitY, 0f);
        stage.Sky([0f, 0f, 0f]);
        stage.Panel(new(0f, 3f, -30f), 80f, 60f, [0f, 0f, 0f, 1f]);
        // Behind the eye, where it fogs nothing that the picture shows.
        FogVolume(stage, new(0f, 3f, 20f), Quaternion.Identity, Vector3.One, 1f, [1f, 1f, 1f], ("shape", "sphere"), ("radius", 2f));

        var image = await stage.ShootAsync(
            ("fogMode", mode), ("fogColor", new[] { 0.4f, 0.4f, 0.4f }), ("fogStart", 0f), ("fogEnd", 60f), ("fogDensity", 0.02f),
            ("volumetricFog", 1u), ("volumetricFogDistance", 25f));

        var meters = 30.0 / -RayOf(32, 32).Z;
        var hidden = mode == "linear" ? meters / 60.0 : 1.0 - Math.Exp(-Math.Pow(0.02 * meters, 2.0));
        Assert.Equal(ToSrgbByte(0.4 * hidden), Pixel(image, 32, 32).X, 2.0);
    }

    [Fact]
    public async Task FogVolumesShowOnlyInVolumetricFogAndWhileTheyAreVisible()
    {
        await using var stage = await Stage.CreateAsync(ForwardPlusRenderer.PathId);
        stage.Sun(Vector3.UnitY, 6f);
        stage.Sky([0f, 0f, 0f]);

        async Task<bool> HasPassAsync(uint volumetric)
        {
            await stage.ShootAsync(("fogMode", "none"), ("volumetricFog", volumetric));
            return (await stage.PassesAsync()).Any(id => id.Contains("volumetricFog", StringComparison.Ordinal));
        }

        Assert.False(await HasPassAsync(1u));
        var (entity, _, _) = FogVolume(stage, new(0f, 3f, -10f), Quaternion.Identity, Vector3.One, 0.3f, [1f, 1f, 1f], ("radius", 2f), ("shape", "sphere"));
        Assert.False(await HasPassAsync(0u));
        Assert.True(await HasPassAsync(1u));
        stage.App.World.Insert(entity, VisibilityComponents.Visibility.Init(("mode", "hidden")));
        Assert.False(await HasPassAsync(1u));
    }
}
