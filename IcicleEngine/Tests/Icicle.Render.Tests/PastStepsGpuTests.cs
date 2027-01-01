using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

/// <summary>A past Step that a paused App shows again draws what it drew then.</summary>
[Collection("GpuTests")]
public sealed class PastStepsGpuTests
{
    private const int Kept = 5;

    private static void Move(ScreenSpaceStage stage, Entity entity, Vector3 at) =>
        stage.App.World.Insert(entity, CoreComponents.Transform.Init(("translation", new[] { at.X, at.Y, at.Z })));

    private static void Bend(ScreenSpaceStage stage, Entity entity, float weight)
    {
        var weights = new float[RigComponents.MaxMorphWeights];
        weights[0] = weight;
        stage.App.World.Insert(entity, RigComponents.MorphWeights.Init(("weights", weights)));
    }

    /// <summary>The picture once nothing changes any more: a paused App draws again until its history has settled.</summary>
    private static async Task<RgbaImage> SettledAsync(ScreenSpaceStage stage)
    {
        for (var i = 0; i < 24; i++) stage.App.Redraw();
        return await stage.ScreenshotAsync();
    }

    private static int Different(RgbaImage a, RgbaImage b, int by) =>
        Enumerable.Range(0, a.Pixels.Length).Count(i => Math.Abs(a.Pixels[i] - b.Pixels[i]) > by);

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.deferred")]
    public async Task APastStepIsDrawnAsItWasAndThePresentComesBack(string path)
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync(path, new(0.4f, 1f, 0.3f));
        var app = stage.App;
        stage.Box("ground", new(0f, -0.1f, -6f), new(12f, 0.1f, 14f), BuiltInShadingModels.Pbr, new(0.8f));
        var moving = stage.Box("moving", new(-2f, 0.5f, -4f), new(0.5f), BuiltInShadingModels.Pbr, new(0.9f, 0.2f, 0.1f));
        var gone = stage.Box("gone", new(2f, 0.5f, -4f), new(0.5f), BuiltInShadingModels.Pbr, new(0.1f, 0.2f, 0.9f));
        var box = BakedMesh.FromMeshData(Primitives.CreateBox(0.4f, 1f, 0.4f));
        var vertices = box.Positions.Length / 3;
        var bending = stage.Place(
            box with
            {
                MorphDeltas = new BakedMorphDeltas
                {
                    Offsets = [.. Enumerable.Range(0, vertices + 1).Select(static v => (uint)v)],
                    Targets = new byte[vertices],
                    Positions = [.. Enumerable.Range(0, vertices).SelectMany(static _ => new[] { 1f, 0f, 0f })],
                    Normals = new float[3 * vertices],
                },
            },
            new(0f, 1f, -7f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.2f, 0.8f, 0.2f), name: "bending");
        Bend(stage, bending, 0f);
        await stage.ShootAsync();
        var history = app.KeepHistory();

        for (var i = 1; i <= Kept; i++)
        {
            Move(stage, moving, new(-2f + 0.1f * i, 0.5f, -4f));
            Bend(stage, bending, 0.1f * i);
            app.Step(1.0 / 60.0);
        }
        var then = await SettledAsync(stage);
        var kept = history.Last;

        app.World.Despawn(gone);
        Entity late = default;
        for (var i = 1; i <= 60; i++)
        {
            if (i == 10) late = stage.Box("late", new(1f, 2f, -5f), new(0.4f), BuiltInShadingModels.Unlit, new(1f, 1f, 0f));
            if (i == 20) app.World.Insert(moving, VisibilityComponents.Visibility.Init(("mode", "hidden")));
            Move(stage, late.Raw == 0 ? moving : late, new(1f + 0.01f * i, 2f, -5f));
            Bend(stage, bending, 0.5f - 0.01f * i);
            app.Step(1.0 / 60.0);
        }
        var now = await SettledAsync(stage);
        Assert.True(Different(then, now, 8) > 2000, "The two Steps look alike, so nothing is shown by this test.");

        history.Show(kept);
        Assert.Equal(0, Different(then, await SettledAsync(stage), 1));

        history.Show(null);
        Assert.Equal(0, Different(now, await SettledAsync(stage), 1));

        app.Step(1.0 / 60.0);
        Assert.Equal(0, Different(now, await SettledAsync(stage), 1));
    }

    [Fact]
    public async Task ARedrawDrawsTheLastFrameAgainAlsoWhereItsHistoryStartsOver()
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync("icicle.forwardPlus", new(0.4f, 1f, 0.3f));
        var app = stage.App;
        stage.Box("ground", new(0f, -0.1f, -6f), new(12f, 0.1f, 14f), BuiltInShadingModels.Pbr, new(0.8f));
        var moving = stage.Box("moving", new(-2f, 0.5f, -4f), new(0.5f), BuiltInShadingModels.Unlit, new(0.9f, 0.2f, 0.1f));
        RenderViewsPlugin.ViewsOf(app).SetUpscaling("main", new UpscalingSettings { Backend = "tsr", RenderScale = 0.5f });
        await stage.ShootAsync();
        var history = app.KeepHistory();
        async Task DrawnAgainIsTheSame(string what)
        {
            var once = await stage.ScreenshotAsync();
            var different = Different(once, await SettledAsync(stage), 1);
            Assert.True(different == 0, $"{what}: {different} values differ once it is drawn again.");
        }

        for (var i = 1; i <= 8; i++)
        {
            Move(stage, moving, new(-2f + 0.3f * i, 0.5f, -4f));
            stage.LookFrom(new(0.05f * i, 1.6f, 1f), new(0f, 0.5f, -4f));
            app.Step(1.0 / 60.0);
        }
        await DrawnAgainIsTheSame("A frame in which the Camera moves");

        history.Show(history.First);
        app.Redraw();
        Assert.All(RenderViewsPlugin.ViewsOf(app).Views, static view => Assert.True(view.ResetHistory));
        await DrawnAgainIsTheSame("A past Step");

        history.Show(null);
        app.Redraw();
        Assert.All(RenderViewsPlugin.ViewsOf(app).Views, static view => Assert.True(view.ResetHistory));
        await DrawnAgainIsTheSame("The present, back again");
    }

    [Fact]
    public async Task SpritesOfAPastStepAreThoseItHad()
    {
        await using var stage = await ScreenSpaceStage.CreateAsync("icicle.2d", (1f, 0f, 1f), (Vector2.One, Vector3.One), orthographic: true);
        var app = stage.App;
        Entity Sprite(float x, float r, float g) => app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { x, 1f, 0f })),
            SpriteComponents.Sprite.Init(("size", new[] { 1f, 1f }), ("color", new[] { r, g, 0f, 1f })));
        var first = Sprite(-1f, 1f, 0f);
        await stage.ShootAsync();
        var history = app.KeepHistory();
        app.Step(1.0 / 60.0);
        var then = await SettledAsync(stage);
        var kept = history.Last;
        Sprite(1f, 0f, 1f);
        app.World.Despawn(first);
        for (var i = 0; i < 60; i++) app.Step(1.0 / 60.0);
        var now = await SettledAsync(stage);
        Assert.True(Different(then, now, 8) > 200, "The two Steps look alike, so nothing is shown by this test.");
        history.Show(kept);
        Assert.Equal(0, Different(then, await SettledAsync(stage), 0));
        history.Show(null);
        Assert.Equal(0, Different(now, await SettledAsync(stage), 0));
    }
}
