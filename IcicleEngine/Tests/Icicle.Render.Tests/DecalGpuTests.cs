using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Decals;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Render.Tests;

public sealed class DecalGpuTests
{
    private static readonly Quaternion Down = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2f);
    private static readonly (string, object?)[] Plain = [("aoIntensity", 0f)];

    /// <summary>A white field under an even light from above, seen from 4 m up.</summary>
    private static async Task<ScreenSpaceStage> FieldAsync(string path)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, Vector3.Normalize(new(0.1f, 1f, 0.1f)), ("castShadows", 0u));
        stage.Box("field", new(0f, -0.1f, 0f), new(20f, 0.1f, 20f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.LookFrom(new(0f, 4f, 0.001f), Vector3.Zero);
        return stage;
    }

    private static uint Material(ScreenSpaceStage stage, string name, params (string Name, JsonNode? Value)[] parameters) =>
        stage.App.Assets.Create($"icicle.material:{name}", MaterialData.Create(
            BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>(parameters.Select(static p => KeyValuePair.Create(p.Name, p.Value)), StringComparer.Ordinal)));

    private static uint Paint(ScreenSpaceStage stage, string name, float r, float g, float b, float a = 1f) =>
        Material(stage, name, ("baseColorFactor", new JsonArray(r, g, b, a)), ("metallicFactor", 0f), ("roughnessFactor", 1f));

    private delegate ReadOnlySpan<byte> Texel(int x, int y);

    /// <summary>A texture of 256 x 256 texels with mips that average four texels.</summary>
    private static BakedTexture Texture(Texel texel, bool srgb)
    {
        const int size = 256;
        var levels = new List<byte[]> { new byte[size * size * 4] };
        for (var i = 0; i < size * size; i++) texel(i % size, i / size).CopyTo(levels[0].AsSpan(i * 4));
        for (var s = size / 2; s >= 1; s /= 2)
        {
            var (from, to) = (levels[^1], new byte[s * s * 4]);
            for (var i = 0; i < to.Length; i++)
            {
                int c = i % 4, x = i / 4 % s * 2, y = i / 4 / s * 2;
                int Of(int dx, int dy) => from[((y + dy) * s * 2 + x + dx) * 4 + c];
                to[i] = (byte)((Of(0, 0) + Of(1, 0) + Of(0, 1) + Of(1, 1)) / 4);
            }
            levels.Add(to);
        }
        return new()
        {
            ColorSpace = srgb ? TextureColorSpace.Srgb : TextureColorSpace.Linear, Usage = TextureUsage.Wrap, Sampler = SamplerKind.LinearRepeat,
            SourceSize = (size, size), Width = size, Height = size, Levels = levels,
        };
    }

    private static Entity Decal(ScreenSpaceStage stage, uint material, Vector3 at, Vector3 size, Quaternion turn, params (string, object?)[] fields) =>
        stage.App.World.Spawn(
            CoreComponents.Transform.Init(
                ("translation", new[] { at.X, at.Y, at.Z }), ("rotation", new[] { turn.X, turn.Y, turn.Z, turn.W }), ("scale", new[] { size.X, size.Y, size.Z })),
            DecalPlugin.Decal.Init([("material", material), .. fields]));

    private static Vector3 At(ScreenSpaceStage stage, RgbaImage image, float x, float y, float z) => ScreenSpaceStage.Pixel(image, stage.At(new(x, y, z)));
    private static bool Red(Vector3 p) => p.X > 80f && p.X > 3f * p.Y;
    private static bool White(Vector3 p) => p.X > 100f && MathF.Abs(p.X - p.Y) < 12f;

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ADecalPaintsWhatIsInItsBoxAndNothingElse(string path)
    {
        await using var stage = await FieldAsync(path);
        stage.Box("step", new(0.4f, 0.1f, 0f), new(0.2f, 0.1f, 0.2f), BuiltInShadingModels.Pbr, new(0.8f));
        stage.Box("table", new(-0.4f, 0.8f, 0f), new(0.1f, 0.01f, 0.1f), BuiltInShadingModels.Pbr, new(0.8f));
        var untouched = stage.Box("untouched", new(0f, 0.1f, 0.3f), new(0.1f, 0.1f, 0.1f), BuiltInShadingModels.Pbr, new(0.8f));
        var before = await stage.ShootAsync(Plain);
        var decal = Decal(stage, Paint(stage, "red", 0.8f, 0f, 0f), Vector3.Zero, new(1.6f, 1f, 1f), Down);
        var image = await stage.ShootAsync(Plain);
        Assert.True(Red(At(stage, image, 0f, 0f, 0f)), "The field in the box is not painted.");
        Assert.True(Red(At(stage, image, 0.4f, 0.2f, 0f)), "The step in the box is not painted.");
        Assert.True(Red(At(stage, image, 0.75f, 0f, 0.45f)) && Red(At(stage, image, -0.75f, 0f, -0.45f)), "The corners are not painted.");
        Assert.True(White(At(stage, image, 0.85f, 0f, 0f)) && White(At(stage, image, 0f, 0f, 0.55f)), "Beside the box is paint.");
        Assert.True(White(At(stage, image, -0.4f, 0.81f, 0f)), "Above the box is paint.");
        Assert.True(Red(At(stage, image, 0f, 0.2f, 0.3f)));

        var renderer = stage.App.World.Get(untouched, MeshRendererComponents.MeshRenderer)!;
        stage.App.World.Insert(untouched, MeshRendererComponents.MeshRenderer.Init(
            ("mesh", renderer["mesh"]), ("material", renderer["material"]), ("receivesDecals", 0u)));
        image = await stage.ShootAsync(Plain);
        Assert.True(White(At(stage, image, 0f, 0.2f, 0.3f)), "What receives no decals is painted.");
        Assert.True(Red(At(stage, image, 0f, 0f, 0f)));

        stage.App.World.Despawn(decal);
        image = await stage.ShootAsync(Plain);
        Assert.Equal(before.Pixels, image.Pixels);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ThePictureStandsUprightForOneWhoLooksAlongTheDecal(string path)
    {
        await using var stage = await FieldAsync(path);
        // Red, green / blue, clear.
        byte[] quarters = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 0];
        stage.App.Assets.Create("icicle.texture:quarters", Texture((x, y) => quarters.AsSpan((y / 128 * 2 + x / 128) * 4, 4), srgb: true));
        var material = Material(stage, "quarters", ("baseColorTexture", "icicle.texture:quarters"), ("metallicFactor", 0f), ("roughnessFactor", 1f));
        Decal(stage, material, Vector3.Zero, new(2f, 2f, 1f), Down);
        var image = await stage.ShootAsync(Plain);
        Vector3 topLeft = At(stage, image, -0.7f, 0f, -0.7f), topRight = At(stage, image, 0.7f, 0f, -0.7f), bottomLeft = At(stage, image, -0.7f, 0f, 0.7f);
        Assert.True(topLeft.X > 2f * topLeft.Y && topLeft.X > 2f * topLeft.Z, $"Top left is {topLeft}.");
        Assert.True(topRight.Y > 2f * topRight.X && topRight.Y > 2f * topRight.Z, $"Top right is {topRight}.");
        Assert.True(bottomLeft.Z > 2f * bottomLeft.X && bottomLeft.Z > 2f * bottomLeft.Y, $"Bottom left is {bottomLeft}.");
        Assert.True(White(At(stage, image, 0.7f, 0f, 0.7f)));
    }

    [Fact]
    public async Task DecalsLieOverEachOtherBySortOrderAndCoverAsMuchAsTheirOpacity()
    {
        await using var stage = await FieldAsync(ForwardPlusRenderer.PathId);
        var bare = Linear(At(stage, await stage.ShootAsync(Plain), 0f, 0f, 0f).Y);
        Decal(stage, Paint(stage, "red", 0.8f, 0f, 0f), new(-0.2f, 0f, 0f), new(1f, 1f, 1f), Down, ("sortOrder", 1));
        Decal(stage, Paint(stage, "green", 0f, 0.8f, 0f), new(0.2f, 0f, 0f), new(1f, 1f, 1f), Down);
        Decal(stage, Paint(stage, "black", 0f, 0f, 0f), new(0f, 0f, 1.2f), new(1f, 1f, 1f), Down, ("opacity", 0.25f));
        Decal(stage, Paint(stage, "clear", 0f, 0f, 0f, 0.5f), new(0f, 0f, -1.2f), new(1f, 1f, 1f), Down, ("opacity", 0.5f));
        var image = await stage.ShootAsync(Plain);
        Assert.True(Red(At(stage, image, 0f, 0f, 0f)), "The higher sort order is not on top.");
        Assert.Equal(0.75f, Linear(At(stage, image, 0f, 0f, 1.2f).Y) / bare, 0.05f);
        Assert.Equal(0.75f, Linear(At(stage, image, 0f, 0f, -1.2f).Y) / bare, 0.05f);
    }

    [Fact]
    public async Task ADecalLeavesOutWhatIsTurnedAwayFurtherThanItsAngle()
    {
        await using var stage = await FieldAsync(ForwardPlusRenderer.PathId);
        // Ramps of 30 and 60 degrees that rise to the left.
        var mesh = BakedMesh.FromMeshData(Primitives.CreateBox(0.3f, 0.05f, 0.3f));
        stage.Place(mesh, new(-1f, 0.3f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 6f), BuiltInShadingModels.Pbr, new(0.8f), name: "low");
        stage.Place(mesh, new(1f, 0.3f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 3f), BuiltInShadingModels.Pbr, new(0.8f), name: "steep");
        Decal(stage, Paint(stage, "red", 0.8f, 0f, 0f), new(0f, 0.3f, 0f), new(4f, 2f, 1.5f), Down, ("maxAngle", 45f * MathF.PI / 180f));
        var image = await stage.ShootAsync(Plain);
        Assert.True(Red(At(stage, image, -1f, 0.35f, 0f)), "The low ramp is not painted.");
        Assert.True(White(At(stage, image, 1.04f, 0.32f, 0f)), "The steep ramp is painted.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ADecalBringsItsOwnMetalAndNormals(string path)
    {
        await using var stage = await FieldAsync(path);
        // Leans to +X, away from the light.
        stage.App.Assets.Create("icicle.texture:lean", Texture(static (_, _) => [230, 128, 200, 255], srgb: false));
        var toRight = Quaternion.CreateFromYawPitchRoll(-MathF.PI / 2f, -MathF.PI / 4f, 0f);
        stage.App.World.Insert(stage.Sun, CoreComponents.Transform.Init(("rotation", new[] { toRight.X, toRight.Y, toRight.Z, toRight.W })));
        Decal(stage, Material(stage, "lean", ("baseColorFactor", new JsonArray(0.8f, 0.8f, 0.8f, 1f)), ("metallicFactor", 0f), ("normalTexture", "icicle.texture:lean")),
            new(-1f, 0f, 0f), Vector3.One, Down);
        Decal(stage, Material(stage, "metal", ("baseColorFactor", new JsonArray(0.8f, 0.8f, 0.8f, 1f)), ("metallicFactor", 1f), ("roughnessFactor", 0.2f)),
            new(1f, 0f, 0f), Vector3.One, Down);
        var image = await stage.ShootAsync(Plain);
        float bare = At(stage, image, 0f, 0f, 0f).X, lean = At(stage, image, -1f, 0f, 0f).X, metal = At(stage, image, 1f, 0f, 0f).X;
        Assert.True(lean < 0.8f * bare, $"The leaning normal shades {lean}, the field {bare}.");
        Assert.True(metal < 0.5f * bare, $"The metal shades {metal}, the field {bare}.");
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task APatternThatIsTooFineForThePictureIsEven(string path)
    {
        await using var stage = await FieldAsync(path);
        stage.App.Assets.Create("icicle.texture:checker", Texture(static (x, y) => (x / 2 + y / 2) % 2 == 0 ? [255, 255, 255, 255] : [0, 0, 0, 255], srgb: false));
        // A pixel is 2 cm wide, the squares of the pattern 0.8 cm.
        Decal(stage, Material(stage, "checker", ("baseColorTexture", "icicle.texture:checker"), ("metallicFactor", 0f), ("roughnessFactor", 1f)), Vector3.Zero, Vector3.One, Down);
        var image = await stage.ShootAsync(Plain);
        var seen = new List<float>();
        for (var x = -0.4f; x <= 0.4f; x += 0.013f) seen.Add(At(stage, image, x, 0f, x * 0.7f).X);
        Assert.True(seen.Max() - seen.Min() < 12f, $"The pattern shows from {seen.Min()} to {seen.Max()}.");
        Assert.InRange(seen.Average(), 60f, 0.95f * At(stage, image, 1f, 0f, 0f).X);
    }

    [Fact]
    public async Task OfTooManyDecalsTheLargestShow()
    {
        await using var stage = await FieldAsync(ForwardPlusRenderer.PathId);
        var red = Paint(stage, "red", 0.8f, 0f, 0f);
        for (var i = 0; i < 300; i++)
            Decal(stage, red, new(-1.5f + i % 20 * 0.15f, 0f, -1f + i / 20 * 0.15f), i < 256 ? new(0.1f) : new(0.05f, 0.05f, 0.1f), Down);
        var image = await stage.ShootAsync(Plain);
        for (var i = 0; i < 300; i++)
        {
            var p = At(stage, image, -1.5f + i % 20 * 0.15f, 0f, -1f + i / 20 * 0.15f);
            Assert.True(i < 256 ? Red(p) : White(p), $"Decal {i} is {p}.");
        }
    }

    private static float Linear(float srgb) => MathF.Pow((srgb / 255f + 0.055f) / 1.055f, 2.4f);
}
