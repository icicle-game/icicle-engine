using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Particles;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Deferred;

namespace Icicle.Render.Tests;

public sealed class SeeThroughGpuTests
{
    private static readonly (string, object?)[] Plain = [("aoIntensity", 0f)];
    private static readonly Vector3 Eye = new(0f, 1f, 3f);
    private static readonly RenderState Blended = new() { AlphaMode = AlphaMode.Blend };

    /// <summary>In the dark, a glowing wall at z = -2 that is red to the left of <paramref name="border"/> and green to the right of it.</summary>
    private static async Task<ScreenSpaceStage> WallAsync(string path, float border)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.UnitY, ("intensity", 0f), ("castShadows", 0u));
        stage.LightEvenly(Vector3.Zero);
        stage.Box("left", new(border - 10f, 1f, -2.1f), new(10f, 10f, 0.1f), BuiltInShadingModels.Unlit, new(1f, 0f, 0f));
        stage.Box("right", new(border + 10f, 1f, -2.1f), new(10f, 10f, 0.1f), BuiltInShadingModels.Unlit, new(0f, 1f, 0f));
        stage.LookFrom(Eye, new(0f, 1f, 0f));
        return stage;
    }

    /// <summary>A pane that faces the eye.</summary>
    private static Entity Pane(ScreenSpaceStage stage, Vector3 at, float width, params (string, JsonNode?)[] glass) =>
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(width, 2f)), at, Quaternion.Identity, BuiltInShadingModels.Pbr, Vector3.One, 0f, 0f, $"pane{at}", Blended,
            [("transmissionFactor", 1f), .. glass]);

    private static async Task<Vector3> SeenAsync(ScreenSpaceStage stage, Vector3 at) => ScreenSpaceStage.Pixel(await stage.ShootAsync(Plain), stage.At(at));
    private static bool Red(Vector3 p) => p.X > 200f && p.Y < 30f;
    private static bool Green(Vector3 p) => p.Y > 200f && p.X < 30f;

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task ThickGlassBendsTheViewOfWhatIsBehindIt(string path)
    {
        // Through (1, 1, 0) the eye sees the wall at x = 1.67. In a meter of glass the ray goes on at 12.2 instead of 18.4 degrees, and leaves it towards 1.52.
        async Task<Vector3> Seen(float thickness, float ior)
        {
            await using var stage = await WallAsync(path, 1.6f);
            Pane(stage, new(0f, 1f, 0f), 4f, ("thicknessFactor", thickness), ("ior", ior));
            return await SeenAsync(stage, new(1f, 1f, 0f));
        }
        Assert.True(Green(await Seen(0f, 1.5f)), "A thin pane bends the view.");
        Assert.True(Green(await Seen(1f, 1f)), "Glass as thin as air bends the view.");
        Assert.True(Red(await Seen(1f, 1.5f)), "A meter of glass does not bend the view.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task RoughGlassBlursWhatIsBehindIt(string path)
    {
        async Task<(Vector3 Left, Vector3 Right)> Beside(float roughness)
        {
            await using var stage = await WallAsync(path, 0f);
            Pane(stage, new(0f, 1f, 0f), 4f, ("roughnessFactor", roughness));
            var image = await stage.ShootAsync(Plain);
            return (ScreenSpaceStage.Pixel(image, stage.At(new(-0.1f, 1f, 0f))), ScreenSpaceStage.Pixel(image, stage.At(new(0.1f, 1f, 0f))));
        }
        var (left, right) = await Beside(0f);
        Assert.True(Red(left) && Green(right));
        (left, right) = await Beside(0.7f);
        Assert.True(left.Y > 60f && right.X > 60f, $"{left} {right}");
        Assert.True(left.X > left.Y && right.Y > right.X, $"{left} {right}");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task GlassTintsMoreTheThickerItIs(string path)
    {
        await using var stage = await WallAsync(path, 5f);
        stage.Box("white", new(0f, 1f, -1.9f), new(5f, 5f, 0.01f), BuiltInShadingModels.Unlit, Vector3.One);
        (string, JsonNode?)[] tinted = [("thicknessFactor", 1f), ("attenuationDistance", 2f), ("attenuationColor", new JsonArray(1f, 0.25f, 0f)), ("specularFactor", 0f)];
        var pane = Pane(stage, new(0f, 1f, 0f), 1f, tinted);
        static void Is(float linear, float seen) => Assert.InRange(seen, 255f * (1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f) - 3f, 255f * (1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f) + 3f);
        var one = await SeenAsync(stage, new(0f, 1f, 0f));
        // Half the distance: the square root of the color.
        Is(1f, one.X);
        Is(0.5f, one.Y);
        Assert.True(one.Z < 3f);
        // A body twice as big is twice as thick.
        stage.App.World.Insert(pane, CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f }), ("scale", new[] { 2f, 2f, 2f })));
        Is(0.25f, (await SeenAsync(stage, new(0f, 1f, 0f))).Y);

        // A thin pane takes no light, however dark a body of it would be.
        stage.App.World.Despawn(pane);
        Pane(stage, new(0f, 1f, 0f), 1f, ("attenuationDistance", 0.001f), ("attenuationColor", new JsonArray(1f, 0.25f, 0f)), ("specularFactor", 0f));
        var thin = await SeenAsync(stage, new(0f, 1f, 0f));
        Is(1f, thin.Y);
        Is(1f, thin.Z);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task WhatStandsInFrontOfTheGlassIsNotSeenInIt(string path)
    {
        await using var stage = await WallAsync(path, 10f);
        // A green post in front of a red wall, beside which the bent view would find it.
        stage.Box("post", new(0f, 1f, 0.3f), new(0.05f, 1f, 0.05f), BuiltInShadingModels.Unlit, new(0f, 1f, 0f));
        Pane(stage, new(0f, 1f, 0f), 4f, ("thicknessFactor", 1f), ("ior", 2f), ("specularFactor", 0f));
        var image = await stage.ShootAsync(Plain);
        var y = stage.At(new(0f, 1f, 0f)).Y;
        var (from, to) = (stage.At(new(-0.05f, 1f, 0.35f)).X, stage.At(new(0.05f, 1f, 0.35f)).X);
        for (var x = stage.At(new(-1.5f, 1f, 0f)).X; x < stage.At(new(1.5f, 1f, 0f)).X; x++)
        {
            if (x < from - 1 || x > to + 1) Assert.True(Red(ScreenSpaceStage.Pixel(image, (x, y))), $"The post is seen at {x}, but it stands at {from} to {to}.");
        }
        Assert.True(Green(ScreenSpaceStage.Pixel(image, ((from + to) / 2, y))));
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task TheNearestGlassCountsAndWhatIsBlendedStaysInView(string path)
    {
        await using var stage = await WallAsync(path, 10f);
        // The far pane is nearer than the other on the right, where they cross; its middle is farther away.
        (string, JsonNode?)[] dark = [("specularFactor", 0f), ("baseColorFactor", new JsonArray(0.2f, 1f, 1f, 1f))];
        Pane(stage, new(0f, 1f, 0f), 3f, ("specularFactor", 0f));
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(3f, 2f)), new(0f, 1f, -0.1f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -0.5f), BuiltInShadingModels.Pbr,
            Vector3.One, 0f, 0f, "turned", Blended, [("transmissionFactor", 1f), .. dark]);
        var image = await stage.ShootAsync(Plain);
        Assert.InRange(ScreenSpaceStage.Pixel(image, stage.At(new(-0.8f, 1f, 0f))).X, 250f, 255f);
        Assert.InRange(ScreenSpaceStage.Pixel(image, stage.At(new(0.8f, 1f, 0f))).X, 118f, 130f);

        // A green veil behind both.
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(8f, 4f)), new(0f, 1f, -1.5f), Quaternion.Identity, BuiltInShadingModels.Unlit, new(0f, 1f, 0f), name: "veil", state: Blended,
            more: [("baseColorFactor", new JsonArray(0f, 1f, 0f, 0.5f))]);
        Assert.True((await SeenAsync(stage, new(-0.8f, 1f, 0f))).Y > 150f, "What is blended vanishes behind glass.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task OnlyAViewWithGlassCopiesThePicture(string path)
    {
        await using var stage = await WallAsync(path, 0f);
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f)), new(0f, 1f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, Vector3.One, 0f, 0f, "film", Blended,
            [("baseColorFactor", new JsonArray(1f, 1f, 1f, 0.5f))]);
        await stage.ShootAsync(Plain);
        Assert.False(await stage.HasPassAsync("behind_glass"));
        var pane = Pane(stage, new(1f, 1f, 0f), 1f);
        await stage.ShootAsync(Plain);
        Assert.True(await stage.HasPassAsync("behind_glass"));
        // Out of sight.
        stage.App.World.Insert(pane, CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 50f })));
        await stage.ShootAsync(Plain);
        Assert.False(await stage.HasPassAsync("behind_glass"));
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(DeferredRenderer.PathId)]
    public async Task AllLightThatMeetsClearGlassGoesThroughOrComesBack(string path)
    {
        await using var stage = await WallAsync(path, 5f);
        stage.LightEvenly(Vector3.One);
        stage.Box("white", new(0f, 1f, -1.9f), new(9f, 9f, 0.01f), BuiltInShadingModels.Unlit, Vector3.One);
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateSphere(0.8f, 48, 32)), new(0f, 1f, 0f), Quaternion.Identity, BuiltInShadingModels.Pbr, Vector3.One, 0f, 0f, "ball", Blended,
            [("transmissionFactor", 1f), ("thicknessFactor", 1.6f), ("clearcoatFactor", 1f)]);
        var image = await stage.ShootAsync(Plain);
        foreach (var x in (float[])[0f, 0.3f, 0.6f, 0.75f])
            Assert.InRange(ScreenSpaceStage.Pixel(image, stage.At(new(x, 1f, 0f))).X, 245f, 255f);
    }

    /// <summary>The View Mode shows the edges of what is solid, and nothing lies over them in full color.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.deferred")]
    public async Task InWireframeNeitherGlassNorParticlesAreDrawn(string path)
    {
        await using var stage = await ScreenSpaceStage.SunlitAsync(path, new(0.3f, 1f, 0.2f), plugins: [ParticlePlugin.Plugin]);
        stage.Box("wall", new(0f, 1f, -4f), new(4f, 2f, 0.1f), BuiltInShadingModels.Pbr, new(0.8f));
        await stage.ShowAsync(ViewMode.Wireframe);
        var edges = (await stage.ShootAsync()).Pixels;

        Pane(stage, new(-1f, 1f, 0f), 1f);
        var smoke = stage.App.Assets.Create("icicle.vfx:smoke", VfxAsset.ParseToml("""
            format = "icicle.vfx@1"
            [[emitters]]
            name = "puff"
            capacity = 8
            duration = 5.0
            [emitters.spawn]
            rate = 0.0
            [[emitters.spawn.bursts]]
            time = 0.0
            count = 1
            [emitters.shape]
            kind = "point"
            [emitters.init]
            lifetime = [5.0, 5.0]
            speed = [0.0, 0.0]
            size = [1.0, 1.0]
            """));
        stage.App.World.Spawn(new Transform(new(1f, 1f, 0f)), new ParticleSystem { Effect = smoke, Seed = 1 });
        Assert.Equal(edges, (await stage.ShootAsync()).Pixels);

        await stage.ShowAsync(ViewMode.Lit);
        await stage.ShootAsync();
        Assert.True(await stage.HasPassAsync("particles") && await stage.HasPassAsync(path == DeferredRenderer.PathId ? "visTransparent" : "transparent"));
    }
}
