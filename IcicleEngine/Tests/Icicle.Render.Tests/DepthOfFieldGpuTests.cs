using System.Numerics;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

/// <summary>A View of 256 pixels in height and 60 degrees that focuses at 4 m through f/0.7: what is at 16 m blurs over 4.96 pixels to each side.</summary>
[Collection("GpuTests")]
public sealed class DepthOfFieldGpuTests
{
    private const int Middle = ScreenSpaceStage.Size / 2;
    private static readonly (string Name, object? Value)[] Focus =
        [("dofEnabled", 1u), ("dofFocusDistance", 4f), ("dofAperture", 0.7f), ("dofBlurScale", 8f)];

    private static async Task<ScreenSpaceStage> StageAsync(string path)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY);
        stage.LookFrom(Vector3.Zero, -Vector3.UnitZ);
        return stage;
    }

    /// <summary>A glowing wall at a distance, on one side of the middle of the picture or on both.</summary>
    private static void Wall(ScreenSpaceStage stage, float distance, Vector3 color, int side = 0) =>
        stage.Box($"wall-{distance}-{side}", new(side * distance, 0f, -distance - 0.01f), new(side == 0 ? 2f * distance : distance, distance, 0.01f), BuiltInShadingModels.Unlit, color);

    /// <summary>The light in the middle row, <paramref name="right"/> pixels right of the middle.</summary>
    private static Vector3 At(RgbaImage image, int right)
    {
        var shown = ScreenSpaceStage.Pixel(image, (Middle + right, Middle)) / 255f;
        static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        return new(Linear(shown.X), Linear(shown.Y), Linear(shown.Z));
    }

    private static void Near(float expected, float actual, float tolerance, string what) =>
        Assert.True(MathF.Abs(expected - actual) <= tolerance, $"{what}: expected {expected}, got {actual}.");

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task WhatIsBehindTheFocusBlursOverTheCircleOfConfusion(string path)
    {
        await using var stage = await StageAsync(path);
        Wall(stage, 16f, Vector3.One, side: 1);
        Wall(stage, 16.5f, Vector3.Zero);

        var sharp = await stage.ShootAsync(Focus[1..]);
        Assert.False(await stage.HasPassAsync("dof"));
        Near(0f, At(sharp, -1).X, 0.01f, "sharp, left");
        Near(1f, At(sharp, 1).X, 0.01f, "sharp, right");

        var blurred = await stage.ShootAsync(Focus);
        Assert.True(await stage.HasPassAsync("dof"));
        // How much of a disc of that radius lies past a straight edge.
        foreach (var (right, light) in new[] { (-8, 0f), (-3, 0.193f), (2, 0.807f), (7, 1f) })
            Near(light, At(blurred, right).X, 0.08f, $"{right} pixels to the right");
    }

    [Fact]
    public async Task WhatIsInFocusStaysAsItIsAndTakesNoneOfTheBlurBehindIt()
    {
        await using var stage = await StageAsync("icicle.forwardPlus");
        Wall(stage, 4f, Vector3.One, side: -1);
        Wall(stage, 16f, Vector3.Zero);

        var image = await stage.ShootAsync(Focus);
        foreach (var right in new[] { -20, -6, -3, -2 }) Near(1f, At(image, right).X, 0.02f, $"in focus, {right}");
        foreach (var right in new[] { 1, 2, 4, 7, 20 }) Near(0f, At(image, right).X, 0.02f, $"behind, {right}");
    }

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task WhatIsBeforeTheFocusSpreadsOverSharpEdges(string path)
    {
        await using var stage = await StageAsync(path);
        Wall(stage, 2f, Vector3.UnitX, side: -1);
        Wall(stage, 4f, Vector3.UnitY);

        var image = await stage.ShootAsync(Focus);
        foreach (var right in new[] { -20, -8, -3 }) Near(0f, At(image, right).Y, 0.03f, $"inside, {right}");
        Assert.InRange(At(image, 0).X, 0.75f, 1f);
        Assert.InRange(At(image, 3).X, 0.2f, 0.5f);
        Near(1f, At(image, 9).Y, 0.02f, "past the blur");
        for (var right = -8; right < 9; right++)
            Assert.True(At(image, right).X >= At(image, right + 1).X - 0.02f, $"It gets denser again {right + 1} pixels to the right.");
    }

    [Fact]
    public async Task OnlyALensWithAFieldOfViewAndSomeBlurHasAFocus()
    {
        await using (var stage = await StageAsync("icicle.forwardPlus"))
        {
            Wall(stage, 16f, Vector3.One);
            await stage.ShootAsync([.. Focus[..3], ("dofBlurScale", 0f)]);
            Assert.False(await stage.HasPassAsync("dof"));
        }

        await using var flat = await ScreenSpaceStage.CreateAsync("icicle.forwardPlus", (1f, 0f, 1f), (Vector2.One, Vector3.One), orthographic: true);
        await flat.ShootAsync(Focus);
        Assert.False(await flat.HasPassAsync("dof"));
    }
}
