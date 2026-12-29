using System.Numerics;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

/// <summary>A View of 256 pixels in height and 60 degrees: at 4 m a meter is 55.43 pixels.</summary>
[Collection("GpuTests")]
public sealed class MotionBlurGpuTests
{
    private const int Middle = ScreenSpaceStage.Size / 2;
    private const float PixelsPerMeter = 55.4256f;
    private const float Distance = 4f;

    private static async Task<ScreenSpaceStage> StageAsync(string path)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY);
        stage.LookFrom(Vector3.Zero, -Vector3.UnitZ);
        return stage;
    }

    private static Vector3 WallAt(float distance, float left) => new(left + distance, 0f, -distance - 0.01f);

    /// <summary>A glowing wall that begins some meters right of the middle.</summary>
    private static Entity Wall(ScreenSpaceStage stage, float distance, Vector3 color, float left) =>
        stage.Box($"wall-{distance}", WallAt(distance, left), new(distance, distance, 0.01f), BuiltInShadingModels.Unlit, color);

    private static void MoveTo(ScreenSpaceStage stage, Entity wall, float distance, float left)
    {
        var at = WallAt(distance, left);
        stage.App.World.Insert(wall, CoreComponents.Transform.Init(("translation", new[] { at.X, at.Y, at.Z })));
    }

    private static Vector3 At(RgbaImage image, int right)
    {
        var shown = ScreenSpaceStage.Pixel(image, (Middle + right, Middle)) / 255f;
        static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        return new(Linear(shown.X), Linear(shown.Y), Linear(shown.Z));
    }

    private static void Near(float expected, float actual, float tolerance, string what) =>
        Assert.True(MathF.Abs(expected - actual) <= tolerance, $"{what}: expected {expected}, got {actual}.");

    private static (string, object?)[] Shutter(float seconds) => [("motionBlurEnabled", 1u), ("motionBlurShutter", seconds)];

    [Theory]
    [InlineData("icicle.forwardPlus", 60)]
    [InlineData("icicle.forwardPlus", 30)]
    [InlineData("icicle.visibilityBuffer", 60)]
    public async Task WhatMovesBlursOverItsWayWhileTheShutterIsOpen_TheSameAtEveryFrameRate(string path, int framesPerSecond)
    {
        await using var stage = await StageAsync(path);
        const float metersPerSecond = 16f * 60f / PixelsPerMeter;
        var wall = Wall(stage, Distance, Vector3.One, 0f);
        Wall(stage, 8f, Vector3.Zero, -8f);
        var still = await stage.ShootAsync(Shutter(1f / 120f));
        Near(0f, At(still, -1).X, 0.01f, "still, left");
        Near(1f, At(still, 0).X, 0.01f, "still, right");

        MoveTo(stage, wall, Distance, -metersPerSecond / framesPerSecond);
        stage.App.Step(1.0 / framesPerSecond);
        MoveTo(stage, wall, Distance, 0f);
        stage.App.Step(1.0 / framesPerSecond);
        var moving = await stage.ScreenshotAsync();

        // 8 pixels while the shutter is open: 4 before and 4 after where it is now.
        foreach (var (right, light) in new[] { (-7, 0f), (-3, 0.19f), (0, 0.56f), (2, 0.81f), (6, 1f) })
            Near(light, At(moving, right).X, 0.12f, $"moving, {right} pixels to the right");
        for (var right = -7; right < 6; right++)
            Assert.True(At(moving, right + 1).X >= At(moving, right).X - 0.02f, $"It gets darker again {right + 1} pixels to the right.");

        stage.App.Step(1.0 / framesPerSecond);
        var after = await stage.ScreenshotAsync();
        Assert.Equal(still.Pixels, after.Pixels);
    }

    [Fact]
    public async Task WhatStandsStillStaysSharpBeforeSomethingFastAndIsCoveredByItBehindIt()
    {
        await using var stage = await StageAsync("icicle.forwardPlus");
        // Red stands at 2 m on the right half; green moves behind it over all of the picture, and blue before it in the left.
        Wall(stage, 2f, Vector3.UnitX, 0f);
        var behind = Wall(stage, 8f, Vector3.UnitY, -8f);
        await stage.ShootAsync(Shutter(1f / 60f));
        MoveTo(stage, behind, 8f, -7.6f);
        stage.App.Step(1.0 / 60.0);
        var image = await stage.ScreenshotAsync();
        foreach (var right in new[] { 0, 1, 3, 20 }) Near(1f, At(image, right).X, 0.02f, $"red, {right}");
        foreach (var right in new[] { -1, -2, -4, -20 }) Near(0f, At(image, right).X, 0.02f, $"green, {right}");

        var before = Wall(stage, 1f, Vector3.UnitZ, 0.05f);
        stage.App.Step(1.0 / 60.0);
        MoveTo(stage, before, 1f, 0f);
        stage.App.Step(1.0 / 60.0);
        image = await stage.ScreenshotAsync();
        // It moves 11 pixels to the left: some of it is seen up to 5 pixels left of its edge.
        Assert.InRange(At(image, -3).Z, 0.1f, 0.4f);
        Near(0f, At(image, -8).Z, 0.02f, "left of its way");
        Near(1f, At(image, 8).Z, 0.02f, "right of its way");
    }

    [Fact]
    public async Task NothingBlursWhileTimeStandsStillOrTheShutterDoesNotOpen()
    {
        await using var stage = await StageAsync("icicle.forwardPlus");
        var wall = Wall(stage, Distance, Vector3.One, 0f);
        await stage.ShootAsync(Shutter(1f / 60f));
        Assert.True(await stage.HasPassAsync("motionBlur"));

        MoveTo(stage, wall, Distance, 0.2f);
        stage.App.Step(0.0);
        Assert.False(await stage.HasPassAsync("motionBlur"));

        await stage.ShootAsync(Shutter(0f));
        Assert.False(await stage.HasPassAsync("motionBlur"));
        await stage.ShootAsync(("motionBlurEnabled", 0u));
        Assert.False(await stage.HasPassAsync("motionBlur"));
        Assert.False(await stage.HasPassAsync("motionVectors"));
    }
}
