using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Particles;
using Icicle.Render.Deferred;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;

namespace Icicle.Render.Tests;

/// <summary>What draws a picture of the Scene, and in which order.</summary>
public sealed class ScenePointGpuTests
{
    private static async Task<string> OrderOfAsync(string path, params PluginRef[] plugins)
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY, [ParticlePlugin.Plugin, .. plugins]);
        await stage.ShootAsync();
        var view = (await CallRpcAsync(stage.App, "render.graph_snapshot"))!["views"]!.AsArray().Single()!;
        return string.Join(' ', view["features"]!.AsArray().Select(static id => id!.GetValue<string>().Replace("icicle.", "", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, "cull shadow prepass opaque ssr wireframe outline ssao ssil volumetricFog motion_vectors sky transparent particles.render dof upscale motionBlur tonemap view_mode grid highlight debug_draw")]
    [InlineData(DeferredRenderer.PathId, "visCull visShadow visRaster visResolve ssr visOutline ssao ssil volumetricFog motion_vectors sky visTransparent particles.render dof upscale motionBlur tonemap view_mode grid highlight debug_draw")]
    public async Task A3DPictureIsDrawnInThisOrder(string path, string order) => Assert.Equal(order, await OrderOfAsync(path));

    /// <summary>A path of a game names the features that draw its surfaces; all that belongs to a 3D picture comes by itself, as does what the game adds to every one.</summary>
    [Fact]
    public async Task AFeatureOf3DPicturesRunsAtItsPointInEveryPathOfThem()
    {
        var game = new PluginDefinition("game", register:
        [
            new RenderPathEntry(ForwardPlusRenderer.DefaultPath with { Id = "game.path" }),
            new RenderFeatureEntry(new DelegateViewFeature("game.mist", static (_, _) => { }, point: ScenePoint.AfterSurfaces), runsIn: RenderPathKind.Scene3D),
        ]);
        var builtIn = await OrderOfAsync(ForwardPlusRenderer.PathId, game);
        Assert.Contains(" opaque ssr game.mist wireframe ", builtIn, StringComparison.Ordinal);
        Assert.Equal(builtIn, await OrderOfAsync("game.path", game));
        Assert.Contains(" visResolve ssr game.mist visOutline ", await OrderOfAsync(DeferredRenderer.PathId, game), StringComparison.Ordinal);
    }
}
