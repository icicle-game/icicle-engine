using System.Numerics;
using Icicle.Core;
using Icicle.Render.ForwardPlus;
using Icicle.Render.VisibilityBuffer;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class ScreenReflectionGpuTests
{
    private static readonly (string, object?)[] On = [("ssrEnabled", 1u)];

    /// <summary>A metal floor, and a red panel 2 m high and wide.</summary>
    private static Task<ScreenSpaceStage> MirrorAsync(string path, float roughness, bool orthographic = false) =>
        CreateAsync(path, (1f, 1f, roughness), (new(2f, 2f), new(0.8f, 0.1f, 0.05f)), orthographic);

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, false)]
    [InlineData(VisibilityBufferRenderer.PathId, false)]
    [InlineData(ForwardPlusRenderer.PathId, true)]
    public async Task AMirrorFloorShowsWhatStandsOnItInPlaceOfTheSkyLight(string path, bool orthographic)
    {
        await using var stage = await MirrorAsync(path, 0.03f, orthographic);
        var off = await stage.ShootAsync();
        Assert.False(await stage.HasPassAsync("ssr"));
        var on = await stage.ShootAsync(On);
        Assert.True(await stage.HasPassAsync("ssr"));

        var panel = Pixel(on, PixelOf(new(0f, 1f, PanelZ), orthographic));
        Assert.True(panel.X > 200f && panel.Z < 70f, $"The panel is {panel}.");
        // A point of the panel is seen in the floor where the line to its mirror image below the floor goes.
        foreach (var (x, y) in new[] { (0f, 0.4f), (0f, 1f), (0.6f, 1.6f), (-0.7f, 0.8f) })
        {
            var at = PixelOf(new(x, -y, PanelZ), orthographic);
            Assert.True(Pixel(off, at).Z > 120f && Pixel(off, at).X < 20f, $"Without reflections the floor at {at} is {Pixel(off, at)}.");
            Assert.True(Vector3.Abs(Pixel(on, at) - panel) is { X: <= 6f, Y: <= 6f, Z: <= 6f }, $"[{path}] The floor at {at} is {Pixel(on, at)}, the panel {panel}.");
        }
        // Beside and above the mirror image the reflected ray meets nothing: the sky light stays as it was.
        foreach (var (x, y) in new[] { (1.5f, 1f), (-1.5f, 0.5f), (0f, 2.5f) })
        {
            var at = PixelOf(new(x, -y, PanelZ), orthographic);
            Assert.True(Vector3.Abs(Pixel(on, at) - Pixel(off, at)) is { X: <= 1f, Y: <= 1f, Z: <= 1f }, $"[{path}] The floor at {at} went from {Pixel(off, at)} to {Pixel(on, at)}.");
        }
    }

    [Fact]
    public async Task RoughFloorsBlurWhatTheyReflectAndTheRoughestReflectNothing()
    {
        async Task<(float Inside, float Outside)> RedAsync(float roughness)
        {
            await using var stage = await MirrorAsync(ForwardPlusRenderer.PathId, roughness);
            var image = await stage.ShootAsync([.. On, ("ssrMaxRoughness", 0.8f)]);
            return (Pixel(image, PixelOf(new(0.85f, -1.6f, PanelZ))).X, Pixel(image, PixelOf(new(1.2f, -1.6f, PanelZ))).X);
        }

        var sharp = await RedAsync(0.03f);
        var blurred = await RedAsync(0.5f);
        var rough = await RedAsync(0.95f);
        Assert.True(sharp is { Inside: > 200f, Outside: < 20f }, $"{sharp}");
        Assert.True(blurred.Outside > sharp.Outside + 15f && blurred.Inside < sharp.Inside - 10f && blurred.Inside > blurred.Outside, $"{sharp} against {blurred}");
        Assert.True(rough is { Inside: < 20f, Outside: < 20f }, $"{rough}");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task TurningReflectionsOnNeverLeavesTheFloorUndrawn(string path)
    {
        await using var stage = await MirrorAsync(path, 0.03f);
        var at = PixelOf(new(1.5f, -1f, PanelZ));
        var before = Pixel(await stage.ShootAsync(), at);
        stage.Set(On);
        for (var frame = 0; frame < 4; frame++)
        {
            stage.App.Step(1.0 / 60.0);
            var now = Pixel(await stage.ScreenshotAsync(), at);
            Assert.True(Vector3.Distance(before, now) <= 2f, $"Frame {frame}: the floor went from {before} to {now}.");
        }
    }
}
