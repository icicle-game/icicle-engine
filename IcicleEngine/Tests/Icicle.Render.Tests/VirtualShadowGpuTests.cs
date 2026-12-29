using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;
using static Icicle.Render.Tests.ScreenSpaceStage;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class VirtualShadowGpuTests
{
    /// <summary>From -X, 45 degrees up: a thing casts a shadow as long as it is high towards +X.</summary>
    private static readonly Vector3 ToSun = new(-1f, 1f, 0f);

    private static async Task<ScreenSpaceStage> FieldAsync(string path = VisibilityBufferRenderer.PathId)
    {
        var stage = await SunlitAsync(path, ToSun, ("virtualShadows", 1u));
        stage.Box("field", new(0f, -0.1f, -200f), new(100f, 0.1f, 250f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, 3f, 0f), new(0f, 0f, -8f));
        return stage;
    }

    private static Entity Post(ScreenSpaceStage stage, float x, float z) =>
        stage.Box($"post{x}{z}", new(x, 1f, z), new(0.2f, 1f, 0.2f), BuiltInShadingModels.Pbr, new(0.8f));

    private static ComponentInit At(float x, float y, float z) => CoreComponents.Transform.Init(("translation", new[] { x, y, z }));

    /// <summary>Goes on by one frame: how many pages it looks at, how many it draws, and the picture.</summary>
    private static async Task<(uint Wanted, uint Drawn, RgbaImage Image)> NextAsync(ScreenSpaceStage stage)
    {
        stage.App.Step(1.0 / 60.0);
        var (wanted, drawn, missing) = await stage.ShadowPagesAsync();
        Assert.Equal(0u, missing);
        return (wanted, drawn, await stage.ScreenshotAsync());
    }

    private static void AssertSame(RgbaImage expected, RgbaImage actual, string what)
    {
        var most = 0;
        var different = 0;
        for (var i = 0; i < expected.Pixels.Length; i++)
        {
            var off = Math.Abs(expected.Pixels[i] - actual.Pixels[i]);
            most = Math.Max(most, off);
            if (off > 1) different++;
        }
        Assert.True(different == 0, $"{what}: {different} values differ, by up to {most}.");
    }

    private static void AssertShade(string what, Vector3 shaded, Vector3 lit) =>
        Assert.True(shaded.X < 0.6f * lit.X && lit.X > 60f, $"{what}: {shaded.X} in the shadow, {lit.X} beside it.");

    [Fact]
    public async Task PagesAreDrawnOnceWhileNothingMoves()
    {
        await using var stage = await FieldAsync();
        Post(stage, 0f, -8f);
        var first = await stage.ShootAsync();
        var (wanted, drawn, second) = await NextAsync(stage);
        Assert.True(wanted > 20, $"Only {wanted} pages are looked at.");
        Assert.Equal(0u, drawn);
        AssertSame(first, second, "The second picture");
    }

    [Fact]
    public async Task AThingThatMovesDrawsThePagesItLeavesAndComesTo()
    {
        await using var stage = await FieldAsync();
        var post = Post(stage, -1f, -8f);
        Post(stage, 1f, -10f);
        await stage.ShootAsync();
        stage.App.World.Insert(post, At(0.5f, 1f, -7f));
        var (wanted, drawn, moved) = await NextAsync(stage);
        Assert.True(drawn > 0u && drawn < 2u * wanted / 3u, $"{drawn} of {wanted} pages are drawn.");

        await using var fresh = await FieldAsync();
        fresh.App.World.Insert(Post(fresh, -1f, -8f), At(0.5f, 1f, -7f));
        Post(fresh, 1f, -10f);
        AssertSame(await fresh.ShootAsync(), moved, "The thing that moved");

        stage.App.World.Despawn(post);
        var gone = (await NextAsync(stage)).Image;
        await using var without = await FieldAsync();
        Post(without, 1f, -10f);
        AssertSame(await without.ShootAsync(), gone, "The thing that is gone");
    }

    [Fact]
    public async Task AnAssetThatChangesDrawsOnlyThePagesOfWhatHasIt()
    {
        static BakedMesh Bar(float width, float height) => BakedMesh.FromMeshData(Primitives.CreateBox(width, height, 0.2f));
        await using var stage = await FieldAsync();
        Post(stage, 1f, -10f);
        stage.Place(Bar(0.2f, 1f), new(-1f, 1f, -8f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.8f), name: "bar");
        await stage.ShootAsync();
        stage.App.Assets.Create("icicle.material:other", MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>(StringComparer.Ordinal)));
        Assert.Equal(0u, (await NextAsync(stage)).Drawn);

        // As large as before, so it may take the same place in the pool.
        stage.App.Assets.Replace("icicle.mesh:bar", Bar(1f, 0.2f));
        var (wanted, drawn, turned) = await NextAsync(stage);
        Assert.True(drawn > 0u && drawn < wanted / 2u, $"{drawn} of {wanted} pages are drawn.");

        await using var fresh = await FieldAsync();
        Post(fresh, 1f, -10f);
        fresh.Place(Bar(1f, 0.2f), new(-1f, 1f, -8f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.8f), name: "bar");
        AssertSame(await fresh.ShootAsync(), turned, "The bar that turned");
    }

    [Fact]
    public async Task ACameraThatMovesDrawsOnlyWhatItHasNotSeen()
    {
        await using var stage = await FieldAsync();
        Post(stage, 0f, -8f);
        await stage.ShootAsync();
        stage.LookFrom(new(0.6f, 3f, -0.5f), new(0.8f, 0f, -8f));
        var (wanted, drawn, moved) = await NextAsync(stage);
        Assert.True(drawn < wanted / 2u, $"{drawn} of {wanted} pages are drawn.");

        await using var fresh = await FieldAsync();
        Post(fresh, 0f, -8f);
        fresh.LookFrom(new(0.6f, 3f, -0.5f), new(0.8f, 0f, -8f));
        AssertSame(await fresh.ShootAsync(), moved, "After the move");

        // Back again, all pages of the first picture are still there.
        stage.LookFrom(new(0f, 3f, 0f), new(0f, 0f, -8f));
        Assert.Equal(0u, (await NextAsync(stage)).Drawn);
    }

    [Fact]
    public async Task ShadowsFollowTheSunAndThingsThatDeform()
    {
        await using var stage = await FieldAsync();
        // Its vertices all move 2 m along +X at full weight.
        var box = BakedMesh.FromMeshData(Primitives.CreateBox(0.3f, 1f, 0.3f));
        var vertices = box.Positions.Length / 3;
        var flag = stage.Place(
            box with
            {
                MorphDeltas = new BakedMorphDeltas
                {
                    Offsets = [.. Enumerable.Range(0, vertices + 1).Select(static v => (uint)v)],
                    Targets = new byte[vertices],
                    Positions = [.. Enumerable.Range(0, vertices).SelectMany(static _ => new[] { 2f, 0f, 0f })],
                    Normals = new float[3 * vertices],
                },
            },
            new(-2f, 1f, -8f), Quaternion.Identity, BuiltInShadingModels.Pbr, new(0.8f), name: "flag");
        void Bend(float weight)
        {
            var weights = new float[AnimationComponents.MaxMorphWeights];
            weights[0] = weight;
            stage.App.World.Insert(flag, AnimationComponents.MorphWeights.Init(("weights", weights)));
        }
        Bend(0f);
        var straight = await stage.ShootAsync();
        // Its shadow lies from 0 to 2 m beside it.
        var (near, far) = (stage.At(new(-0.8f, 0f, -8f)), stage.At(new(1.2f, 0f, -8f)));
        AssertShade("The straight box", Pixel(straight, near), Pixel(straight, far));
        Bend(1f);
        var bent = (await NextAsync(stage)).Image;
        AssertShade("The bent box", Pixel(bent, far), Pixel(bent, stage.At(new(3f, 0f, -8f))));

        // From +X its shadow falls to the other side.
        var turn = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2f, -MathF.PI / 4f, 0f);
        stage.App.World.Insert(stage.Sun, CoreComponents.Transform.Init(("rotation", new[] { turn.X, turn.Y, turn.Z, turn.W })));
        var turned = (await NextAsync(stage)).Image;
        AssertShade("The sun on the other side", Pixel(turned, stage.At(new(-1.2f, 0f, -8f))), Pixel(turned, far));
    }

    [Fact]
    public async Task HolesOfAMaterialLetTheSunThroughAlsoAfterTheyChange()
    {
        await using var stage = await FieldAsync();
        stage.App.Assets.Create("icicle.texture:halves", new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb, Usage = TextureUsage.Atlas, Sampler = SamplerKind.NearestClamp,
            SourceSize = (2, 1), Width = 2, Height = 1, Levels = [[255, 255, 255, 200, 255, 255, 255, 100]],
        });
        // A pane that lies 2 m up; the shadows of its halves fall on the field 2 m further along +X.
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(4f, 1f)), new(-2f, 2f, -8f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f),
            BuiltInShadingModels.Pbr, new(1f), name: "pane");
        async Task<(Vector3 Left, Vector3 Right, Vector3 Beside)> CutAt(float cutoff)
        {
            stage.App.Assets.Replace("icicle.material:pane", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorTexture"] = "icicle.texture:halves" },
                new RenderState { AlphaMode = AlphaMode.Mask, AlphaCutoff = cutoff, DoubleSided = true }));
            var image = await stage.ShootAsync();
            return (Pixel(image, stage.At(new(-1f, 0f, -8f))), Pixel(image, stage.At(new(1f, 0f, -8f))), Pixel(image, stage.At(new(3f, 0f, -8f))));
        }
        var (left, right, beside) = await CutAt(0.6f);
        AssertShade("The left half", left, beside);
        Assert.True(right.X > 0.9f * beside.X, $"Under the hole the field is {right.X}, beside the pane {beside.X}.");
        (left, right, beside) = await CutAt(0.2f);
        AssertShade("The left half of the whole pane", left, beside);
        AssertShade("The right half of the whole pane", right, beside);
    }

    /// <summary>A pane 2 m up with holes where its Texture has them; the shadows of its halves fall on the field 2 m further along +X.</summary>
    private static void Pane(ScreenSpaceStage stage, string texture) => stage.Place(
        BakedMesh.FromMeshData(Primitives.CreateQuad(4f, 1f)), new(-2f, 2f, -8f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f),
        BuiltInShadingModels.Pbr, new(1f), name: "pane", state: new RenderState { AlphaMode = AlphaMode.Mask, AlphaCutoff = 0.5f, DoubleSided = true },
        more: ("baseColorTexture", texture));

    [Fact]
    public async Task HolesFollowATextureInTheFrameThatChangesIt()
    {
        static BakedTexture Halves(byte left, byte right) => new()
        {
            ColorSpace = TextureColorSpace.Srgb, Usage = TextureUsage.Atlas, Sampler = SamplerKind.NearestClamp,
            SourceSize = (2, 1), Width = 2, Height = 1, Levels = [[255, 255, 255, left, 255, 255, 255, right]],
        };
        await using var stage = await FieldAsync();
        stage.App.Assets.Create("icicle.texture:halves", Halves(255, 0));
        Pane(stage, "icicle.texture:halves");
        await stage.ShootAsync();
        stage.App.Assets.Replace("icicle.texture:halves", Halves(0, 255));
        var image = (await NextAsync(stage)).Image;
        var beside = Pixel(image, stage.At(new(3f, 0f, -8f)));
        AssertShade("The right half", Pixel(image, stage.At(new(1f, 0f, -8f))), beside);
        Assert.True(Pixel(image, stage.At(new(-1f, 0f, -8f))).X > 0.9f * beside.X, "The left half still casts a shadow.");
    }

    [Fact]
    public async Task HolesFollowWhatACameraDraws()
    {
        await using var stage = await FieldAsync();
        Pane(stage, "icicle.image:1");
        static ComponentInit Drawing(float alpha) => CameraComponents.Camera.Init(
            ("path", "icicle.2d"), ("order", -1), ("target", "image"), ("image", 1u), ("width", 16u), ("height", 16u), ("clearColor", new[] { 1f, 1f, 1f, alpha }));
        var camera = stage.App.World.Spawn(At(0f, 0f, 0f), CameraComponents.Projection.Init(("kind", "orthographic"), ("height", 1f)), Drawing(1f));
        var image = await stage.ShootAsync();
        var beside = Pixel(image, stage.At(new(3f, 0f, -8f)));
        AssertShade("The pane", Pixel(image, stage.At(new(0f, 0f, -8f))), beside);
        stage.App.World.Insert(camera, Drawing(0f));
        image = (await NextAsync(stage)).Image;
        Assert.True(Pixel(image, stage.At(new(0f, 0f, -8f))).X > 0.9f * beside.X, "The pane still casts a shadow.");
    }

    [Fact]
    public async Task WhatMovesInAFrameThatFailsIsDrawnInTheNextOne()
    {
        // A Camera that draws an image of the field from above.
        static Entity Drawing(ScreenSpaceStage stage, uint image, int order) => stage.App.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 8f, -8f }), ("rotation", new[] { -MathF.Sqrt(0.5f), 0f, 0f, MathF.Sqrt(0.5f) })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", 1f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(
                ("path", VisibilityBufferRenderer.PathId), ("order", order), ("target", "image"), ("image", image), ("width", 128u), ("height", 128u)));
        await using var stage = await FieldAsync();
        var post = Post(stage, -1f, -8f);
        var camera = Drawing(stage, 1u, 0);
        await stage.ShootAsync();

        // It sees what a later one draws, which cannot be.
        var later = Drawing(stage, 2u, 1);
        var screen = stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f)), new(-2f, 1f, -10f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f),
            BuiltInShadingModels.Unlit, new(1f), name: "screen", more: ("baseColorTexture", "icicle.image:2"));
        void Fail() => Assert.Throws<InvalidOperationException>(() =>
        {
            for (var i = 0; i < 3; i++) stage.App.Step(1.0 / 60.0);
        });
        Fail();
        stage.App.World.Insert(post, At(0.5f, 1f, -7f));
        Fail();
        stage.App.World.Despawn(screen);
        stage.App.World.Despawn(later);
        stage.App.Step(1.0 / 60.0);
        var moved = await stage.ScreenshotAsync(camera);

        await using var fresh = await FieldAsync();
        Post(fresh, 0.5f, -7f);
        camera = Drawing(fresh, 1u, 0);
        await fresh.ShootAsync();
        AssertSame(await fresh.ScreenshotAsync(camera), moved, "The thing that moved");
    }

    [Fact]
    public async Task WhatIsFarInTheAirIsInTheShadowToo()
    {
        await using var stage = await FieldAsync();
        stage.App.World.Insert(stage.Sun, LightingComponents.DirectionalLight.Init(
            ("intensity", 2f), ("castShadows", 1u), ("virtualShadows", 1u), ("shadowDistance", 1000f)));
        // The camera sees neither the rock nor the field.
        stage.Box("rock", new(-600f, 890f, -380f), new(25f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(200f, 200f)), new(0f, 290f, -380f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 4f),
            BuiltInShadingModels.Pbr, new(0.8f), name: "sail", state: new RenderState { AlphaMode = AlphaMode.Blend });
        stage.LookFrom(new(0f, 0f, 0f), new(0f, 290f, -380f));
        var image = await stage.ShootAsync();
        AssertShade("The sail", Pixel(image, stage.At(new(0f, 290f, -380f))), Pixel(image, stage.At(new(0f, 198f, -380f))));
    }

    [Fact]
    public async Task LampsShareTheMapAndLeaveNothingBehindInIt()
    {
        static Entity Lamp(ScreenSpaceStage stage, float x) => stage.App.World.Spawn(
            At(x, 3f, -7f), LightingComponents.PointLight.Init(("intensity", 40f), ("range", 12f), ("castShadows", 1u)));
        await using var stage = await FieldAsync();
        Post(stage, 0f, -8f);
        var lamp = Lamp(stage, -1.5f);
        await stage.ShootAsync();
        stage.App.World.Insert(lamp, At(1.5f, 3f, -7f));
        var (_, drawn, moved) = await NextAsync(stage);
        Assert.Equal(0u, drawn);

        await using var fresh = await FieldAsync();
        Post(fresh, 0f, -8f);
        Lamp(fresh, 1.5f);
        AssertSame(await fresh.ShootAsync(), moved, "The lamp that moved");
    }

    [Fact]
    public async Task SmallShadowsFallOnWhatBlendsBeforeTheSky()
    {
        await using var stage = await FieldAsync();
        // 14 cm wide, 4 m from the leaf along X and Y towards the sun, out of view.
        stage.Box("stone", new(-4f, 11f, -2f), new(0.07f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Place(
            BakedMesh.FromMeshData(Primitives.CreateQuad(0.4f, 0.4f)), new(0f, 7f, -2f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.PI / 4f),
            BuiltInShadingModels.Pbr, new(0.8f), name: "leaf", state: new RenderState { AlphaMode = AlphaMode.Blend });
        stage.LookFrom(new(0f, 6f, 0f), new(0f, 7f, -2f));
        var image = await stage.ShootAsync();
        var shaded = Pixel(image, stage.At(new(0f, 7f, -2f)));
        AssertShade("The leaf", shaded, Pixel(image, stage.At(new(0f, 7.15f, -2f))));
        AssertShade("The leaf", shaded, Pixel(image, stage.At(new(0f, 6.85f, -2f))));
    }

    [Fact]
    public async Task APathWithoutTheDepthOfTheSceneKeepsSquares()
    {
        await using var stage = await FieldAsync(ForwardPlusRenderer.PathId);
        Post(stage, 0f, -8f);
        var image = await stage.ShootAsync();
        Assert.False(await stage.HasPassAsync("shadowPages"));
        AssertShade("The post", Pixel(image, stage.At(new(1f, 0f, -8f))), Pixel(image, stage.At(new(3f, 0f, -8f))));
    }
}
