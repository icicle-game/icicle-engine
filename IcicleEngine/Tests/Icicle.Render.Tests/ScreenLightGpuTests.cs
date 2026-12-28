using System.Numerics;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.VisibilityBuffer;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class ScreenLightGpuTests
{
    private static readonly (string, object?)[] On = [("ssilEnabled", 1u), ("ssilRadius", 5f)];
    private const float PanelHeight = 1.5f;
    private const float PanelRed = 0.9f;

    /// <summary>A rough floor, and a red panel as wide as the picture.</summary>
    private static Task<ScreenSpaceStage> GlowAsync(string path, float white = 0.5f, float metallic = 0f, bool orthographic = false) =>
        CreateAsync(path, (white, metallic, 1f), (new(12f, PanelHeight), new(PanelRed, 0f, 0f)), orthographic);

    /// <summary>The red light a pixel shows, linear.</summary>
    private static float Red(RgbaImage image, Vector3 world, bool orthographic = false)
    {
        // The mean of a few pixels side by side: they are all equally far from the panel.
        var (x, y) = PixelOf(world, orthographic);
        var sum = 0f;
        for (var dx = -8; dx <= 8; dx++)
        {
            var c = Pixel(image, (x + dx, y)).X / 255f;
            sum += c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }
        return sum / 17f;
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, false)]
    [InlineData(VisibilityBufferRenderer.PathId, false)]
    [InlineData(ForwardPlusRenderer.PathId, true)]
    public async Task AFloorIsLitByWhatStandsNextToIt(string path, bool orthographic)
    {
        await using var stage = await GlowAsync(path, orthographic: orthographic);
        var off = await stage.ShootAsync();
        Assert.False(await stage.HasPassAsync("ssil"));
        var on = await stage.ShootAsync(On);
        Assert.True(await stage.HasPassAsync("ssil"));

        var last = 1f;
        foreach (var distance in new[] { 0.3f, 0.6f, 1.2f })
        {
            var at = new Vector3(0f, 0f, PanelZ + distance);
            var gained = Red(on, at, orthographic) - Red(off, at, orthographic);
            // What a long strip of an evenly glowing wall gives a point on the floor in front of it. A few steps over a picture of half the size miss some of it.
            var expected = 0.5f * PanelRed * 0.5f * (1f - distance / MathF.Sqrt(distance * distance + PanelHeight * PanelHeight));
            Assert.InRange(gained, expected * 0.4f, expected * 1.15f);
            Assert.True(gained < last, $"The floor gains {gained} at {distance} m and {last} nearer to the panel.");
            last = gained;
        }
        // The panel itself, which nothing lights, and the light of the sky on the floor stay as they were.
        Assert.True(Vector3.Distance(Pixel(on, PixelOf(new(0f, 0.8f, PanelZ), orthographic)), Pixel(off, PixelOf(new(0f, 0.8f, PanelZ), orthographic))) <= 1f);
        var floor = PixelOf(new(0f, 0f, -3.35f), orthographic);
        Assert.Equal(Pixel(off, floor).Z, Pixel(on, floor).Z, 1f);
    }

    [Theory]
    [InlineData("ssil", "ssr")]
    [InlineData("ssr", "ssil")]
    public async Task ReflectionsAndIndirectLightAreTurnedOnOneByOne(string on, string other)
    {
        await using var stage = await GlowAsync(ForwardPlusRenderer.PathId);
        await stage.ShootAsync(($"{on}Enabled", 1u));
        Assert.True(await stage.HasPassAsync(on));
        Assert.False(await stage.HasPassAsync(other));
        await stage.ShootAsync(($"{on}Enabled", 1u), ($"{other}Enabled", 1u));
        Assert.True(await stage.HasPassAsync(on));
        Assert.True(await stage.HasPassAsync(other));
    }

    [Fact]
    public async Task ASmallLampLightsTheFloorWithoutNoise()
    {
        await using var stage = await CreateAsync(ForwardPlusRenderer.PathId, (0.8f, 0f, 1f), (new(0.5f, 0.5f), new(20f, 0f, 0f)));
        var off = await stage.ShootAsync();
        var on = await stage.ShootAsync(On);
        // Left and right are alike in the scene: what differs between them is noise.
        var (most, sum, worst) = (0f, 0f, 0f);
        var y = PixelOf(new(0f, 0f, PanelZ + 1f)).Y;
        for (var x = 48; x < Size / 2; x++)
        {
            float Gain(int at) => Pixel(on, (at, y)).X - Pixel(off, (at, y)).X;
            var (left, right) = (Gain(x), Gain(Size - 1 - x));
            (most, sum, worst) = (MathF.Max(most, left), sum + left, MathF.Max(worst, MathF.Abs(left - right)));
        }
        Assert.True(most > 40f, $"{most}");
        Assert.True(worst <= 0.08f * most, $"Left and right differ by {worst} of {most}, {sum / (Size / 2 - 48)} on average.");
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.5f, 1f)]
    public async Task BlackAndMetalFloorsScatterNoLight(float floor, float metallic)
    {
        await using var stage = await GlowAsync(ForwardPlusRenderer.PathId, floor, metallic);
        var at = new Vector3(0f, 0f, -3.65f);
        var off = Red(await stage.ShootAsync(), at);
        Assert.InRange(Red(await stage.ShootAsync(On), at) - off, -0.002f, 0.002f);
    }

    [Fact]
    public async Task LightReachesAsFarAsTheRadiusSays()
    {
        await using var stage = await GlowAsync(ForwardPlusRenderer.PathId);
        var (near, far) = (new Vector3(0f, 0f, PanelZ + 0.5f), new Vector3(0f, 0f, PanelZ + 2.8f));
        var off = await stage.ShootAsync();
        var on = await stage.ShootAsync(("ssilEnabled", 1u), ("ssilRadius", 2f));
        Assert.True(Red(on, near) > Red(off, near) + 0.03f, $"{Red(off, near)} {Red(on, near)}");
        Assert.InRange(Red(on, far) - Red(off, far), -0.002f, 0.002f);
    }
}
