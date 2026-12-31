using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

public sealed class PlantGpuTests
{
    public static TheoryData<string> Paths => ["icicle.forwardPlus", "icicle.visibilityBuffer"];

    private static readonly PlantKind Grass = new() { Name = "Grass", PerSquareMeter = 12f, Range = 20f, Material = "icicle.material:#red" };

    /// <summary>A flat white ground in sunlight, painted all over with plants that are red and give no light back.</summary>
    private static async Task<(ScreenSpaceStage Stage, Entity Ground)> StageAsync(string path, params PlantKind[] kinds)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, new(0.5f, 1f, 0.2f), plugins: [PlantsPlugin.Instance]);
        var assets = stage.App.Assets;
        assets.Create("icicle.material:#red", Look(BuiltInShadingModels.Unlit, new(1f, 0f, 0f)));
        var paint = new PlantField(64, kinds);
        for (var kind = 0; kind < kinds.Length; kind++)
        for (var i = 0; i < 4; i++) paint = paint.Paint(kind, Vector2.Zero, 200f, 1f);
        var ground = stage.App.World.Spawn(new Transform(), new Terrain
        {
            Heights = assets.Create("icicle.terrain:#ground", new TerrainField(64)),
            Material = assets.Create("icicle.material:#white", Look(BuiltInShadingModels.Pbr, new(0.8f), ("roughnessFactor", 1.0))),
        }, new Plants { Paint = assets.Create("icicle.plants:#paint", paint) });
        return (stage, ground);
    }

    private static MaterialData Look(ShadingModelDefinition model, Vector3 color, params (string Name, JsonNode? Value)[] more)
    {
        var parameters = more.ToDictionary(StringComparer.Ordinal);
        parameters["baseColorFactor"] = new JsonArray(color.X, color.Y, color.Z, 1.0);
        return MaterialData.Create(model, parameters);
    }

    private static int Red(RgbaImage image, int top = 0, int bottom = ScreenSpaceStage.Size) => Pixels(image, top, bottom).Count(static pixel => pixel.X > 60f && pixel.Y < 0.5f * pixel.X);

    /// <summary>How bright the ground is where no plant hides it.</summary>
    private static float Bare(RgbaImage image) => Pixels(image).Where(static pixel => pixel.Y > 0.8f * pixel.X).Average(static pixel => pixel.Y);

    private static IEnumerable<Vector3> Pixels(RgbaImage image, int top = 0, int bottom = ScreenSpaceStage.Size)
    {
        for (var y = top; y < bottom; y++)
        for (var x = 0; x < ScreenSpaceStage.Size; x++) yield return ScreenSpaceStage.Pixel(image, (x, y));
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task GrassIsThereUpToItsRangeAndFollowsPaintAndSight(string path)
    {
        var (stage, ground) = await StageAsync(path, Grass);
        await using var _ = stage;
        // From above everything in the picture is about as far away as the camera is high.
        var red = new List<int>();
        foreach (var height in new[] { 4f, 14f, 22f })
        {
            stage.LookFrom(new(0f, height, 0.01f), Vector3.Zero);
            red.Add(Red(await stage.ShootAsync()));
        }
        Assert.True(red[0] > 3000, $"{red[0]} pixels of grass");
        Assert.InRange(red[1], 1, red[0] / 2);
        Assert.Equal(0, red[2]);

        stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
        var world = stage.App.World;
        world.Insert(ground, new Visibility { Mode = VisibilityMode.Hidden });
        Assert.Equal(0, Red(await stage.ShootAsync()));
        world.Insert(ground, new Visibility());
        Assert.Equal(red[0], Red(await stage.ShootAsync()));
        world.Insert(ground, new Plants { Paint = stage.App.Assets.Create("icicle.plants:#bare", new PlantField(64, [Grass])) });
        Assert.Equal(0, Red(await stage.ShootAsync()));
    }

    /// <summary>The plants of the engine bow to the wind and to who walks through them, and stay at their root.</summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task WindAndFeetMoveGrassAtItsTips(string path)
    {
        var (stage, _) = await StageAsync(path, Grass with { Material = "", PerSquareMeter = 4f });
        await using var __ = stage;
        stage.LookFrom(new(0f, 0.25f, 2f), new(0f, 0.25f, 0f));
        var still = await stage.ShootAsync();
        Assert.Equal(still.Pixels, (await stage.ShootAsync()).Pixels);

        var wind = stage.App.World.Spawn(new Wind { Speed = 8f });
        var blown = await stage.ShootAsync();
        Assert.NotEqual(blown.Pixels, (await stage.ShootAsync()).Pixels);
        // Of the nearest grass the tips are above the middle of the picture and the roots at its bottom.
        Assert.True(Changed(still, blown, 60, 128) > 1000, $"{Changed(still, blown, 60, 128)} pixels");

        stage.App.World.Despawn(wind);
        Assert.Equal(still.Pixels, (await stage.ShootAsync()).Pixels);
        stage.App.World.Spawn(new Transform(new(0f, 0f, 1f)), new PlantPusher { Radius = 1.2f });
        var pushed = await stage.ShootAsync();
        Assert.True(Changed(still, pushed, 0, 256) > 1000, $"{Changed(still, pushed, 0, 256)} pixels");
        Assert.Equal(pushed.Pixels, (await stage.ShootAsync()).Pixels);

        static int Changed(RgbaImage a, RgbaImage b, int top, int bottom) => Pixels(a, top, bottom).Zip(Pixels(b, top, bottom)).Count(static pair => (pair.First - pair.Second).Length() > 12f);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task OnlyAKindThatCastsAShadowDarkensTheGround(string path)
    {
        var light = new List<float>();
        foreach (var kind in new[] { Grass with { MaxHeight = -1f }, Grass, Grass with { CastsShadow = true } })
        {
            var (stage, _) = await StageAsync(path, kind);
            await using var __ = stage;
            stage.LookFrom(new(0f, 4f, 0.01f), Vector3.Zero);
            light.Add(Bare(await stage.ShootAsync()));
        }
        Assert.Equal(light[0], light[1], 3f);
        Assert.True(light[2] < 0.93f * light[1], string.Join(", ", light));
    }

    [Fact]
    public async Task TheWorldDoesNotKnowWhatACameraSeesOfGrass()
    {
        var hashes = new List<string>();
        foreach (var grass in new[] { Grass, Grass with { MaxHeight = -1f } })
        {
            var tree = new PlantKind { Name = "Tree", Shape = PlantShape.Tree, PerSquareMeter = 0.02f, Trunk = new(0.2f, 3f) };
            var (stage, _) = await StageAsync("icicle.forwardPlus", grass, tree);
            await using var __ = stage;
            foreach (var far in new[] { 5f, 25f, 5f })
            {
                stage.LookFrom(new(far, 4f, 0f), Vector3.Zero);
                stage.App.Step(1.0 / 60.0);
            }
            Assert.InRange(Query<PlantTrunk>.In(stage.App.World).Count(), 60, 100);
            hashes.Add(WorldHasher.Compute(stage.App.World, stage.App.Assets.ResolveCanonicalForHash).Hash);
        }
        Assert.Equal(hashes[0], hashes[1]);
    }
}
