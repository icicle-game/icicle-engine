using System.Numerics;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Materials;

namespace Icicle.Render.Tests;

public sealed class TerrainGpuTests
{
    private static readonly Vector3 Red = new(1f, 0f, 0f);

    private static async Task<(ScreenSpaceStage Stage, TerrainField Field)> StageAsync(string path, int size, float steep)
    {
        var stage = await ScreenSpaceStage.SunlitAsync(path, new(0.3f, 1f, 0.2f), plugins: [TerrainPlugin.Instance]);
        var field = new TerrainField(size);
        var random = new Random(11);
        for (var i = 0; i < size * size / 150; i++)
            field = field.Raise(new((random.NextSingle() - 0.5f) * size, (random.NextSingle() - 0.5f) * size), 2f + 12f * random.NextSingle(), steep * (random.NextSingle() - 0.5f));
        var green = MaterialData.Create(BuiltInShadingModels.Unlit, new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["baseColorFactor"] = new System.Text.Json.Nodes.JsonArray(0.0, 0.6, 0.0, 1.0) });
        stage.App.World.Spawn(new Transform(), new Terrain
        {
            Heights = stage.App.Assets.Create("icicle.terrain:#ground", field),
            Material = stage.App.Assets.Create("icicle.material:#green", green),
        });
        stage.App.Step(1d / 60);
        return (stage, field);
    }

    /// <summary>Seen from far away each square picks a level of its own, and what is under the ground must not show between them.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task NoGapOpensBetweenLevels(string path)
    {
        var (stage, _) = await StageAsync(path, 256, 6f);
        await using var __ = stage;
        stage.Box("below", new(0f, -40f, 0f), new(125f, 0.1f, 125f), BuiltInShadingModels.Unlit, Red);
        foreach (var (eye, at) in new (Vector3, Vector3)[]
            { (new(0f, 15f, 0f), new(-40f, 0f, -40f)), (new(3.3f, 60f, 1.7f), new(8f, 0f, 9f)), (new(-60.4f, 150f, 7f), new(-30f, 0f, 8f)), (new(110f, 30f, 107f), new(0f, 0f, 0f)) })
        {
            stage.LookFrom(eye, at);
            var image = await stage.ShootAsync();
            var ground = 0;
            for (var y = 0; y < ScreenSpaceStage.Size; y++)
            for (var x = 0; x < ScreenSpaceStage.Size; x++)
            {
                var pixel = ScreenSpaceStage.Pixel(image, (x, y));
                Assert.False(pixel.X > 40f, $"from {eye} at {x}, {y}: {pixel}");
                if (pixel.Y > 100f) ground++;
            }
            Assert.True(ground > 20_000, $"from {eye} only {ground} pixels are ground");
        }
    }

    /// <summary>A red plane cuts through the hills: it shows where they are lower.</summary>
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    public async Task TheGroundIsDrawnAsHighAsItIs(string path)
    {
        var (stage, field) = await StageAsync(path, 64, 2f);
        await using var _ = stage;
        stage.Box("plane", new(0f, -0.1f, 0f), new(31f, 0.1f, 31f), BuiltInShadingModels.Unlit, Red);
        stage.LookFrom(new(0f, 25f, 0.1f), Vector3.Zero);
        var image = await stage.ShootAsync();
        var (over, under) = (0, 0);
        for (var y = 0; y < ScreenSpaceStage.Size; y += 3)
        for (var x = 0; x < ScreenSpaceStage.Size; x += 3)
        {
            var at = stage.Seen((x, y), 0f);
            var (height, red) = (field.HeightAt(at.X, at.Z), ScreenSpaceStage.Pixel(image, (x, y)).X);
            if (height > 0.1f) { over++; Assert.True(red < 60f, $"{height} m at {at}: {red}"); }
            if (height < -0.1f) { under++; Assert.True(red > 200f, $"{height} m at {at}: {red}"); }
        }
        Assert.True(over > 500 && under > 500, $"{over} over, {under} under");
    }
}
