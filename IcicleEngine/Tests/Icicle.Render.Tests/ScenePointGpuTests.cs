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

    /// <summary>What was replaced takes its own anchors with it; those that somebody else ordered for the id stay.</summary>
    [Fact]
    public async Task WhatReplacesAFeatureDoesNotGetTheAnchorsOfTheOtherOne()
    {
        var mod = new PluginDefinition("mod", register:
        [
            RenderFeatureEntry.Define(new DelegateViewFeature("mod.mist", static (_, _) => { }), new Anchors(After: ["icicle.sky"]), RenderPathKind.Scene3D),
        ]);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => OrderOfAsync(ForwardPlusRenderer.PathId, mod, Replacing("mod.mist", runsIn: RenderPathKind.Scene3D)));
        Assert.EndsWith("\"mod.mist\": it says neither a Point nor anchors, and the one it replaces runs after \"icicle.sky\".", error.Message, StringComparison.Ordinal);

        var early = Replacing("mod.mist", ScenePoint.AfterSurfaces, runsIn: RenderPathKind.Scene3D);
        Assert.Contains(" opaque ssr mod.mist wireframe ", await OrderOfAsync(ForwardPlusRenderer.PathId, mod, early), StringComparison.Ordinal);
        var third = new PluginDefinition("third", register: [RegistryOverrides.Order(RenderFeatureEntry.RegistryKind, "mod.mist", new Anchors(Before: ["icicle.ssr"]))]);
        Assert.Contains(" opaque mod.mist ssr wireframe ", await OrderOfAsync(ForwardPlusRenderer.PathId, mod, early, third), StringComparison.Ordinal);
    }

    private static PluginDefinition Replacing(string id, ScenePoint? point = null, Anchors? anchors = null, RenderPathKind? runsIn = null) => new("game", register:
    [
        RegistryOverrides.Replace(RenderFeatureEntry.RegistryKind, id, new RenderFeatureEntry(new DelegateViewFeature(id, static (_, _) => { }, point: point), anchors, runsIn)),
    ]);

    [Fact]
    public void WhatReplacesAFeatureOfEveryPathSaysThatItRunsInThem()
    {
        static App Build(PluginDefinition game) => App.Create(new AppOptions(Plugins: [RenderPlugins.Default, game]));
        var error = Assert.Throws<AppBuildError>(() => Build(Replacing("icicle.sky", ScenePoint.BeforeTransparent)));
        Assert.Equal(
            "Plugin \"game\" cannot replace icicle.renderFeature \"icicle.sky\": it does not say runsIn, and the one it replaces runs in every Render Path of RenderPathKind.Scene3D.",
            error.Message);
        Build(Replacing("icicle.sky", ScenePoint.BeforeTransparent, runsIn: RenderPathKind.Scene3D));
    }

    [Fact]
    public async Task WhatReplacesAFeatureSaysWhereItStands()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => OrderOfAsync(ForwardPlusRenderer.PathId, Replacing("icicle.tonemap")));
        Assert.Equal(
            "Plugin \"game\" cannot replace icicle.renderFeature \"icicle.tonemap\": it says neither a Point nor anchors, and the one it replaces stands at ScenePoint.Tonemap.",
            error.Message);
        var builtIn = await OrderOfAsync(ForwardPlusRenderer.PathId);
        Assert.Equal(builtIn, await OrderOfAsync(ForwardPlusRenderer.PathId, Replacing("icicle.tonemap", ScenePoint.Tonemap)));
        var between = new Anchors(Before: ["icicle.view_mode", "icicle.grid", "icicle.highlight", "icicle.debug_draw"], After: ["icicle.motionBlur"]);
        Assert.Equal(builtIn, await OrderOfAsync(ForwardPlusRenderer.PathId, Replacing("icicle.tonemap", anchors: between)));
    }
}
