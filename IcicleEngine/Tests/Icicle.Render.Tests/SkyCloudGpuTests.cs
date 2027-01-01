using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class SkyCloudGpuTests
{
    private const int Size = 64;
    private static readonly Vector3 Green = new(0f, 1f, 0f);
    private static readonly Vector3 Red = new(0.3f, 0f, 0f);

    private sealed class Host(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-clouds";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public RgbaImage? Shot { get; private set; }

        public Func<string, RgbaImage, Task> WriteImageAsync => (_, image) =>
        {
            Shot = image;
            return Task.CompletedTask;
        };
    }

    /// <summary>What a Camera that looks up by <paramref name="pitch"/>, with a view 60° high, sees of <paramref name="sky"/> after <paramref name="seconds"/>.</summary>
    private static async Task<RgbaImage> ShootAsync(SkyEnvironment sky, double seconds = 0, float pitch = 0.8f, Vector3? sun = null)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new Host(gpu);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default], Host: host));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        await client.CallAsync("render.set_window_size", new JsonObject { ["width"] = Size, ["height"] = Size });
        app.World.Spawn(sky);
        app.World.Spawn(new PostProcess { Tonemap = TonemapOperator.None });
        app.World.Spawn(
            new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch)),
            new Projection { Kind = ProjectionKind.Perspective, FovY = MathF.PI / 3f, Near = 0.1f, Far = 100f },
            new Camera());
        // The sun stands where the Camera looks.
        app.World.Spawn(
            new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitX, pitch) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI)),
            new DirectionalLight { Color = sun ?? Vector3.Zero, Intensity = 1f });
        app.Step(seconds);
        await client.CallAsync("render.ready");
        app.Step(0);
        await client.CallAsync("render.screenshot", new JsonObject { ["path"] = "shot.png" });
        return host.Shot!;
    }

    private static SkyEnvironment Sky(float cover, SkyMode mode = SkyMode.Gradient) => new()
    {
        Mode = mode, ZenithColor = Red, HorizonColor = Red, GroundColor = Red, CloudCover = cover, CloudColor = Green, CloudSize = 400f, CloudDrift = new(40f, 0f),
    };

    private static (int R, int G, int B) Pixel(RgbaImage image, int x, int y)
    {
        var i = (y * image.Width + x) * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]);
    }

    private static double ShareWithClouds(RgbaImage image)
    {
        const int clear = 149; // Red as sRGB.
        var count = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
                if (Pixel(image, x, y) is var (r, g, _) && (g > 20 || r < clear - 8)) count++;
        return count / (double)(Size * Size);
    }

    [Fact]
    public async Task CloudsCoverAboutAsMuchOfTheSkyAsAsked()
    {
        Assert.Equal(0.0, ShareWithClouds(await ShootAsync(Sky(0f))));
        Assert.InRange(ShareWithClouds(await ShootAsync(Sky(0.3f))), 0.1, 0.5);
        Assert.InRange(ShareWithClouds(await ShootAsync(Sky(0.7f))), 0.5, 0.9);
        Assert.InRange(ShareWithClouds(await ShootAsync(Sky(1f))), 0.97, 1.0);
        // They are for the skies that have a zenith.
        Assert.Equal(0.0, ShareWithClouds(await ShootAsync(Sky(1f, SkyMode.Solid))));
    }

    [Fact]
    public async Task CloudsThinOutTowardTheHorizon()
    {
        var level = await ShootAsync(Sky(1f), pitch: 0f);
        Assert.True(Pixel(level, 32, 1).G > 60);
        Assert.Equal(0, Pixel(level, 32, 31).G);
        Assert.Equal(0, Pixel(level, 32, 50).G);
    }

    [Fact]
    public async Task CloudsMoveWithTheTimeOfTheGame()
    {
        var first = await ShootAsync(Sky(0.5f));
        Assert.Equal(first.Pixels, (await ShootAsync(Sky(0.5f))).Pixels);
        Assert.NotEqual(first.Pixels, (await ShootAsync(Sky(0.5f), seconds: 5)).Pixels);
        var still = Sky(0.5f) with { CloudDrift = Vector2.Zero };
        Assert.Equal((await ShootAsync(still)).Pixels, (await ShootAsync(still, seconds: 5)).Pixels);
    }

    [Fact]
    public async Task TheSunGlowsInTheColorOfItsLightAndAsBrightlyAsAsked()
    {
        // Ten degrees off the middle of the sun, past its disc.
        static (int R, int G, int B) Beside(RgbaImage image) => Pixel(image, 32, 21);
        var sky = Sky(0f, SkyMode.Procedural) with { ZenithColor = Vector3.Zero, HorizonColor = Vector3.Zero };
        var blue = Beside(await ShootAsync(sky, sun: new(0f, 0f, 1f)));
        Assert.True(blue is { R: 0, G: 0, B: > 40 }, $"{blue}");
        Assert.Equal((0, 0, 0), Beside(await ShootAsync(sky with { SunHaloIntensity = 0f }, sun: new(0f, 0f, 1f))));
    }

    [Fact]
    public void CloudsGiveAmbientLight()
    {
        static Vector3 Up(float cover)
        {
            var sky = new SkySettings { Mode = SkyMode.Gradient, ZenithColor = Red, HorizonColor = Red, GroundColor = Red, CloudCover = cover, CloudColor = Green };
            var level = EnvMapCache.BakeSkyEnvMap(sky, Vector3.UnitY, Vector3.Zero).Levels[5];
            var dim = EnvMapCache.Size >> 5;
            var best = (Dot: -1f, Color: Vector3.Zero);
            for (var y = 0; y < dim; y++)
            {
                for (var x = 0; x < dim; x++)
                {
                    var up = EnvMapCache.OctDecode((x + 0.5f) / dim * 2f - 1f, (y + 0.5f) / dim * 2f - 1f).Y;
                    var i = (y * dim + x) * 4;
                    if (up > best.Dot) best = (up, EnvMapCache.DecodeRgbm(level[i], level[i + 1], level[i + 2], level[i + 3]));
                }
            }
            return best.Color;
        }

        var (clear, half, full) = (Up(0f), Up(0.5f), Up(1f));
        Assert.Equal(0f, clear.Y, 0.01f);
        Assert.True(half.Y > 0.1f && full.Y > half.Y && full.X < clear.X, $"{clear} {half} {full}");

        var lighting = Lighting.Default;
        var sky = new SkySettings { Mode = SkyMode.Gradient };
        Assert.NotEqual(EnvMapCache.ComputeKey(sky, lighting), EnvMapCache.ComputeKey(sky with { CloudCover = 0.5f }, lighting));
        Assert.NotEqual(EnvMapCache.ComputeKey(sky with { CloudCover = 0.5f }, lighting), EnvMapCache.ComputeKey(sky with { CloudCover = 0.5f, CloudColor = Green }, lighting));
    }
}
