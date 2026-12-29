using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Extract;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

[Collection("GpuTests")]
public sealed class ColorGradingGpuTests
{
    private static readonly Vector3 Panel = new(0f, 1f, ScreenSpaceStage.PanelZ);

    private static readonly (string Name, object? Value)[] Ungraded =
    [
        ("gradeTemperature", 0f), ("gradeTint", 0f), ("gradeContrast", 1f), ("gradeSaturation", 1f), ("gradeShadows", White), ("gradeMidtones", White),
        ("gradeHighlights", White), ("gradeLut", 0u), ("gradeLutIntensity", 1f),
    ];

    private static float[] White => [1f, 1f, 1f];

    /// <summary>What is displayed of a glowing panel of the color through these settings and no others.</summary>
    private static async Task<Vector3> ThroughAsync(ScreenSpaceStage stage, Vector3 color, params (string Name, object? Value)[] grade)
    {
        var box = stage.Box("color", new(0f, 1f, ScreenSpaceStage.PanelZ - 0.05f), new(1f, 1f, 0.05f), BuiltInShadingModels.Unlit, color);
        var image = await stage.ShootAsync([.. Ungraded.Where(d => grade.All(g => g.Name != d.Name)), .. grade]);
        stage.App.World.Despawn(box);
        return ScreenSpaceStage.Pixel(image, ScreenSpaceStage.PixelOf(Panel));
    }

    private static async Task ShowsAsync(ScreenSpaceStage stage, Vector3 color, Vector3 expected, params (string Name, object? Value)[] grade)
    {
        var shown = await ThroughAsync(stage, color, grade);
        var wanted = new Vector3(Srgb(expected.X), Srgb(expected.Y), Srgb(expected.Z));
        var off = Vector3.Abs(shown - wanted);
        Assert.True(MathF.Max(off.X, MathF.Max(off.Y, off.Z)) <= 1.5f, $"{color} through {string.Join(", ", grade.Select(g => g.Name))}: expected {wanted}, got {shown}.");
    }

    private static float Srgb(float c) => 255f * (c <= 0.0031308f ? 12.92f * c : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f);

    private static Task<ScreenSpaceStage> StageAsync() =>
        ScreenSpaceStage.CreateAsync("icicle.forwardPlus", (0f, 0f, 1f), (new(0.1f, 0.1f), Vector3.Zero));

    [Fact]
    public async Task ContrastTurnsAboutMiddleGrayAndSaturationAboutTheLuminance()
    {
        await using var stage = await StageAsync();
        await ShowsAsync(stage, new(0.36f, 0.18f, 0.09f), new(0.36f, 0.18f, 0.09f));
        await ShowsAsync(stage, new(0.36f, 0.18f, 0.09f), new(0.72f, 0.18f, 0.045f), ("gradeContrast", 2f));
        await ShowsAsync(stage, new(0.5f, 0.1f, 0f), new(0.18f), ("gradeContrast", 0f));
        await ShowsAsync(stage, new(0.5f, 0.25f, 0.1f), new(0.29232f), ("gradeSaturation", 0f));
        await ShowsAsync(stage, new(0.5f, 0.25f, 0.1f), new(0.70768f, 0.20768f, 0f), ("gradeSaturation", 2f));
    }

    [Fact]
    public async Task TheTintsReachTheShadowsTheMidtonesAndTheHighlights()
    {
        await using var stage = await StageAsync();
        (string, object?)[] tints = [("gradeShadows", new[] { 2f, 1f, 1f }), ("gradeMidtones", new[] { 1f, 0.5f, 1f }), ("gradeHighlights", new[] { 1f, 1f, 0.2f })];
        await ShowsAsync(stage, new(0.4f), new(0.4f, 0.2f, 0.4f), tints);
        // Halfway from the shadows to the midtones, and from there to the highlights.
        await ShowsAsync(stage, new(0.15f), new(0.225f, 0.1125f, 0.15f), tints);
        await ShowsAsync(stage, new(0.775f), new(0.775f, 0.58125f, 0.465f), tints);
    }

    [Fact]
    public async Task TheWhiteBalanceMakesALightOfItsTemperatureWhite()
    {
        await using var stage = await StageAsync();
        // Daylight with x = 0.26271, y = 0.27182: about 13000 K.
        var coolWhite = new Vector3(0.29636f, 0.40419f, 0.66389f);
        await ShowsAsync(stage, coolWhite, new(0.4f), ("gradeTemperature", 65f));

        Task<Vector3> GrayThrough(string field, float value) => ThroughAsync(stage, new(0.4f), (field, value));
        var warm = await GrayThrough("gradeTemperature", 50f);
        Assert.True(warm.X > warm.Y && warm.Y > warm.Z, $"warm: {warm}");
        var cool = await GrayThrough("gradeTemperature", -50f);
        Assert.True(cool.X < cool.Y && cool.Y < cool.Z, $"cool: {cool}");
        var magenta = await GrayThrough("gradeTint", 50f);
        Assert.True(magenta.Y < magenta.X && magenta.Y < magenta.Z, $"magenta: {magenta}");
    }

    [Fact]
    public async Task ALutSaysWhatEachDisplayedColorTurnsInto()
    {
        await using var stage = await StageAsync();
        uint Lut(string name, Func<Vector3, Vector3> turns)
        {
            const int side = 3;
            var texels = new Half[side * side * side * 4];
            for (var i = 0; i < side * side * side; i++)
            {
                var c = turns(new Vector3(i % side, i / side % side, i / (side * side)) / (side - 1));
                (texels[i * 4], texels[i * 4 + 1], texels[i * 4 + 2], texels[i * 4 + 3]) = ((Half)c.X, (Half)c.Y, (Half)c.Z, Half.One);
            }
            return stage.App.Assets.Create($"icicle.colorLut:{name}", new ColorLut(side, MemoryMarshal.AsBytes<Half>(texels).ToArray()));
        }

        var color = new Vector3(0.5f, 0.25f, 0.1f);
        await ShowsAsync(stage, color, color, ("gradeLut", Lut("same", static c => c)));
        var turned = Lut("turned", static c => new(c.Z, c.X, c.Y));
        await ShowsAsync(stage, color, new(0.1f, 0.5f, 0.25f), ("gradeLut", turned));
        // Light of more than 1 is shown as 1.
        await ShowsAsync(stage, new(4f, 0.25f, 0.1f), new(0.1f, 1f, 0.25f), ("gradeLut", turned));
        // Half of it, between the displayed values 188, 137, 89 and 89, 188, 137.
        await ShowsAsync(stage, color, new(0.2553f, 0.3625f, 0.1651f), ("gradeLut", turned), ("gradeLutIntensity", 0.5f));
        await ShowsAsync(stage, color, color, ("gradeLut", turned), ("gradeLutIntensity", 0f));
        // The grading comes first: saturation 0 leaves the LUT a gray.
        await ShowsAsync(stage, color, new(0.29232f), ("gradeLut", turned), ("gradeSaturation", 0f));
    }
}
