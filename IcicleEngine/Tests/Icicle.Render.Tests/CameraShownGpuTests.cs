using System.Numerics;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

/// <summary>What a Camera shows in place of what its own Components say: another lens, and jumps that do not smear.</summary>
[Collection("GpuTests")]
public sealed class CameraShownGpuTests
{
    private static readonly (string, object?)[] Shutter = [("motionBlurEnabled", 1u), ("motionBlurShutter", 1f / 60f)];

    private static CameraView View(ScreenSpaceStage stage) => RenderViewsPlugin.ViewsOf(stage.App).Views.Single();

    /// <summary>White boxes on black before two places 100 m apart, in the same pixels.</summary>
    private static async Task<ScreenSpaceStage> TwoPlacesAsync()
    {
        var stage = await ScreenSpaceStage.SunlitAsync("icicle.forwardPlus", Vector3.UnitY);
        foreach (var x in new[] { 0f, 100f })
        {
            stage.Box($"wall-{x}", new(x, 0f, -8.01f), new(8f, 8f, 0.01f), BuiltInShadingModels.Unlit, Vector3.Zero);
            stage.Box($"box-{x}", new(x, 0f, -4f), new(0.5f), BuiltInShadingModels.Unlit, Vector3.One);
        }
        stage.LookFrom(Vector3.Zero, -Vector3.UnitZ);
        return stage;
    }

    [Fact]
    public async Task ACameraThatJumpsWithACutHasNotMoved_AndOneWithoutHas()
    {
        await using var stage = await TwoPlacesAsync();
        var still = await stage.ShootAsync(Shutter);
        var camera = View(stage).Camera;

        stage.LookFrom(new(100f, 0f, 0f), new(100f, 0f, -1f));
        stage.App.Step(1.0 / 60.0);
        Assert.False(View(stage).ResetHistory);
        Assert.Equal(0f, View(stage).PrevTransform![3]);
        Assert.NotEqual(still.Pixels, (await stage.ScreenshotAsync()).Pixels);

        stage.LookFrom(Vector3.Zero, -Vector3.UnitZ);
        CameraShown.Jumped(stage.App.World, camera);
        stage.App.Step(1.0 / 60.0);
        Assert.True(View(stage).ResetHistory);
        Assert.Equal(0f, View(stage).PrevTransform![3]);
        Assert.Equal(still.Pixels, (await stage.ScreenshotAsync()).Pixels);

        stage.App.Step(1.0 / 60.0);
        Assert.False(View(stage).ResetHistory);
    }

    [Fact]
    public async Task AViewThatAnotherEyeLooksThroughHasNotMoved()
    {
        await using var stage = await TwoPlacesAsync();
        await stage.ShootAsync(Shutter);
        var views = RenderViewsPlugin.ViewsOf(stage.App);
        var world = stage.App.World;
        var camera = View(stage).Camera;
        void StartsOverAt(float x)
        {
            stage.App.Step(1.0 / 60.0);
            Assert.True(View(stage).ResetHistory);
            Assert.Equal(x, View(stage).PrevTransform![3]);
            stage.App.Step(1.0 / 60.0);
            Assert.False(View(stage).ResetHistory);
        }

        views.SetOverride("main", new ResolvedViewOverride(
            new ViewOverrideTransform([100f, 0f, 0f], [0f, 0f, 0f, 1f]), new ViewOverrideProjection("perspective", 0.1f, 500f)));
        StartsOverAt(100f);
        views.SetOverride("main", null);
        StartsOverAt(0f);

        // A Camera that is taken away and comes back somewhere else.
        var lens = world.Get<Camera>(camera);
        world.Remove<Camera>(camera);
        stage.App.Step(1.0 / 60.0);
        stage.LookFrom(new(100f, 0f, 0f), new(100f, 0f, -1f));
        world.Insert(camera, lens);
        StartsOverAt(100f);
    }

    [Fact]
    public async Task ThePictureIsSeenFromThePlaceThatIsShown_AndTheCameraStaysWhereItIs()
    {
        await using var stage = await TwoPlacesAsync();
        var still = await stage.ShootAsync(Shutter);
        stage.LookFrom(new(0f, 50f, 0f), Vector3.Zero);
        var own = (await stage.ShootAsync(Shutter)).Pixels;
        var camera = View(stage).Camera;
        var place = stage.App.World.Get<GlobalTransform>(camera);

        stage.App.World.Set(camera, new CameraShown { Place = new(100f, 0f, 0f), Turn = Quaternion.Identity, Cut = 1 });
        stage.App.Step(1.0 / 60.0);
        Assert.Equal(still.Pixels, (await stage.ScreenshotAsync()).Pixels);
        Assert.Equal(place, stage.App.World.Get<GlobalTransform>(camera));

        stage.App.World.Set(camera, new CameraShown { Cut = 2 });
        stage.App.Step(1.0 / 60.0);
        Assert.Equal(own, (await stage.ScreenshotAsync()).Pixels);
    }

    [Fact]
    public async Task AnotherAngleTakesThePlaceOfTheLensUntilItIsZeroAgain()
    {
        await using var stage = await TwoPlacesAsync();
        await stage.ShootAsync();
        var own = View(stage).Projection;
        var camera = View(stage).Camera;

        stage.App.World.Set(camera, new CameraShown { FovY = MathF.PI / 2f });
        stage.App.Step(1.0 / 60.0);
        // A quarter turn from bottom to top: what is as high as it is far away is at the edge.
        Assert.Equal(1f, View(stage).Projection[5], 1e-6f);

        stage.App.World.Set(camera, new CameraShown());
        stage.App.Step(1.0 / 60.0);
        Assert.Equal(own, View(stage).Projection);
    }

    [Fact]
    public async Task AParallelLensHasNoAngle()
    {
        await using var stage = await ScreenSpaceStage.CreateAsync("icicle.forwardPlus", (1f, 0f, 1f), (Vector2.One, Vector3.One), orthographic: true);
        await stage.ShootAsync();
        var own = View(stage).Projection;
        stage.App.World.Set(View(stage).Camera, new CameraShown { FovY = 1f });
        stage.App.Step(1.0 / 60.0);
        Assert.Equal(own, View(stage).Projection);
    }

    private static async Task<RgbaImage> ShootWithAsync(ScreenSpaceStage stage, CameraShown shown)
    {
        stage.App.World.Set(View(stage).Camera, shown);
        return await stage.ShootAsync();
    }

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.deferred")]
    [InlineData("icicle.2d")]
    public async Task AColorAndBarsLieOverThePictureOnlyWhileTheyAreAskedFor(string path)
    {
        await using var stage = await ScreenSpaceStage.CreateAsync(path, (1f, 0f, 1f), (Vector2.One, Vector3.One), orthographic: path == "icicle.2d");
        var plain = await stage.ShootAsync();
        Assert.False(await stage.HasPassAsync("cover"));
        Assert.Equal(plain.Pixels, (await ShootWithAsync(stage, new())).Pixels);
        Assert.False(await stage.HasPassAsync("cover"));

        var red = await ShootWithAsync(stage, new() { Cover = new(1f, 0f, 0f, 1f) });
        for (var i = 0; i < red.Pixels.Length; i += 4) Assert.Equal((255, 0, 0), (red.Pixels[i], red.Pixels[i + 1], red.Pixels[i + 2]));

        var dimmed = await ShootWithAsync(stage, new() { Cover = new(0f, 0f, 0f, 0.25f) });
        for (var i = 0; i < plain.Pixels.Length; i += 97 * 4) Assert.InRange(dimmed.Pixels[i], plain.Pixels[i] * 0.75f - 1f, plain.Pixels[i] * 0.75f + 1f);

        // The picture is square: twice as wide as high between the bars leaves the middle half of its height.
        foreach (var (shown, left, top) in new[]
        {
            (new CameraShown { Bars = 2f, BarsIn = 1f }, 0, 64), (new CameraShown { Bars = 2f, BarsIn = 0.5f }, 0, 32),
            (new CameraShown { Bars = 0.5f, BarsIn = 1f }, 64, 0),
        })
        {
            var image = await ShootWithAsync(stage, shown);
            for (var y = 0; y < ScreenSpaceStage.Size; y++)
            {
                for (var x = 0; x < ScreenSpaceStage.Size; x++)
                {
                    var bar = x < left || x >= ScreenSpaceStage.Size - left || y < top || y >= ScreenSpaceStage.Size - top;
                    var expected = bar ? Vector3.Zero : ScreenSpaceStage.Pixel(plain, (x, y));
                    if (expected != ScreenSpaceStage.Pixel(image, (x, y))) Assert.Fail($"{shown.Bars} in {shown.BarsIn}: pixel {x}, {y} is {ScreenSpaceStage.Pixel(image, (x, y))}, not {expected}.");
                }
            }
        }
        await ShootWithAsync(stage, new() { Bars = 2f });
        Assert.False(await stage.HasPassAsync("cover"));
    }

    [Fact]
    public async Task TheyLieOverAPictureThatTheGameDrawsItself_AndNotOverAnOverriddenView()
    {
        var paint = ShaderSource.RawShader("game.paint", "@fragment fn fs() -> @location(0) vec4f { return vec4f(0.0, 1.0, 0.0, 1.0); }" + FullscreenPass.VertexShader);
        await using var stage = await ScreenSpaceStage.DrawnByAsync("game.path", new PluginDefinition("game", register:
        [
            new RenderPathEntry(new RenderPath("game.path", ["game.paint"])),
            new RenderFeatureEntry("game.paint", ctx => new DelegateViewFeature("game.paint", (graph, view) => FullscreenPass.Add(graph, ctx.Session, new FullscreenPassSpec
            {
                Name = "paint",
                Key = "game.paint",
                Shader = () => paint,
                Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = view.View.Target.Format }] },
                Color = [view.Target],
                Bindings = new Dictionary<uint, PassBinding>(),
            }))),
        ]));
        Assert.Equal(new(0f, 255f, 0f), ScreenSpaceStage.Pixel(await stage.ShootAsync(), (3, 3)));
        Assert.Equal(new(255f, 0f, 0f), ScreenSpaceStage.Pixel(await ShootWithAsync(stage, new() { Cover = new(1f, 0f, 0f, 1f) }), (3, 3)));

        RenderViewsPlugin.ViewsOf(stage.App).SetOverride("main", new ResolvedViewOverride(
            new ViewOverrideTransform([0f, 0f, 0f], [0f, 0f, 0f, 1f]), new ViewOverrideProjection("perspective", 0.1f, 100f)));
        Assert.Equal(new(0f, 255f, 0f), ScreenSpaceStage.Pixel(await stage.ShootAsync(), (3, 3)));
    }
}
