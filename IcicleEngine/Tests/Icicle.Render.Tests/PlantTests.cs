using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

public sealed class PlantTests
{
    private static readonly PlantKind Grass = new() { Name = "Grass", PerSquareMeter = 7f };

    private static List<Plant> Fill(TerrainField ground, PlantField field, int left = -32, int near = -32, int meters = 64, int kind = 0)
    {
        var plants = new List<Plant>();
        PlantScatter.Fill(ground, field, kind, left, near, meters, plants);
        return plants;
    }

    private static PlantField Everywhere(float density, params PlantKind[] kinds)
    {
        var field = new PlantField(64, kinds);
        for (var i = 0; i < kinds.Length; i++)
        for (var k = 0; k < 6; k++) field = field.Paint(i, Vector2.Zero, 250f, density / 6f / 0.9f);
        return field;
    }

    [Fact]
    public void MorePaintAddsPlantsAndMovesNone()
    {
        var ground = new TerrainField(64).Raise(Vector2.Zero, 20f, 3f);
        var (few, many, all) = (Fill(ground, Everywhere(0.3f, Grass)), Fill(ground, Everywhere(0.8f, Grass)), Fill(ground, Everywhere(1f, Grass)));
        Assert.Equal(few, many.Where(few.Contains));
        Assert.Equal(many, all.Where(many.Contains));
        Assert.InRange(few.Count, 0.25f * all.Count, 0.35f * all.Count);
        Assert.InRange(all.Count, 6.8f * 64f * 64f, 7.2f * 64f * 64f);
        Assert.Empty(Fill(ground, new PlantField(64, [Grass])));
    }

    [Fact]
    public void NothingStandsBesideAGroundThatIsSmallerThanItsPaint()
    {
        var field = new PlantField(128, [Grass]);
        for (var k = 0; k < 6; k++) field = field.Paint(0, Vector2.Zero, 250f, 0.2f);
        var plants = Fill(new TerrainField(64), field, -64, -64, 128);
        Assert.InRange(plants.Count, 6.8f * 64f * 64f, 7.2f * 64f * 64f);
        Assert.All(plants, static plant => Assert.True(MathF.Abs(plant.At.X) <= 32f && MathF.Abs(plant.At.Z) <= 32f, $"{plant.At}"));
    }

    [Fact]
    public void PatchesOfAnySizeHoldTheSamePlantsOnce()
    {
        var (ground, field) = (new TerrainField(64), Everywhere(1f, Grass));
        var pieces = new List<Plant>();
        for (var z = -32; z < 32; z += 8)
        for (var x = -32; x < 32; x += 8) pieces.AddRange(Fill(ground, field, x, z, 8));
        var whole = Fill(ground, field);
        Assert.Equal(whole.Count, pieces.Count);
        Assert.Equal(whole.ToHashSet(), pieces.ToHashSet());
        // Another kind does not stand in the first.
        Assert.Empty(Fill(ground, Everywhere(1f, Grass with { Name = "Moss" })).Select(static plant => plant.At).Intersect(whole.Select(static plant => plant.At)));
    }

    /// <summary>Whether a square is near enough to be drawn is asked of the square, and plants can be a long way apart.</summary>
    [Fact]
    public void ASquareHoldsThePlantsThatStandInItUpToTheEdgeOfTheGround()
    {
        var rare = Grass with { PerSquareMeter = 0.0025f };
        var ground = new TerrainField(512);
        var field = new PlantField(512, [rare]);
        for (var z = -192; z < 256; z += 128)
        for (var x = -192; x < 256; x += 128)
        for (var k = 0; k < 6; k++) field = field.Paint(0, new(x, z), 250f, 1f);
        var plants = new List<Plant>();
        for (var z = -256; z < 256; z += 64)
        for (var x = -256; x < 256; x += 64)
        {
            var square = Fill(ground, field, x, z);
            Assert.All(square, plant => Assert.True(plant.At.X >= x && plant.At.X < x + 64 && plant.At.Z >= z && plant.At.Z < z + 64, $"{plant.At} is not in {x}, {z}"));
            plants.AddRange(square);
        }
        Assert.InRange(plants.Count, 0.9f * 0.0025f * 512f * 512f, 1.1f * 0.0025f * 512f * 512f);
        // 19 of them should stand in each.
        foreach (var strip in new Func<Plant, bool>[] { static plant => plant.At.X < -241f, static plant => plant.At.X > 241f, static plant => plant.At.Z < -241f, static plant => plant.At.Z > 241f })
            Assert.InRange(plants.Count(strip), 8, 30);
    }

    /// <summary>Only squares where something is another are made anew after a stroke, and the slope a plant stands on reaches beyond its square.</summary>
    [Fact]
    public void ASquareThatStandsAsBeforeHasTheSamePlants()
    {
        var steep = Grass with { MaxSlope = 0.2f };
        var random = new Random(3);
        var before = new PlantedGround(new Entity(1), Everywhere(0.5f, steep), new TerrainField(64), default, default, true);
        var same = 0;
        for (var stroke = 0; stroke < 200; stroke++)
        {
            var (at, radius) = (new Vector2(random.Next(-32, 32), random.Next(-32, 32)), 1f + 3f * random.NextSingle());
            var after = stroke % 2 == 0 ? before with { Ground = before.Ground.Raise(at, radius, 1f) } : before with { Plants = before.Plants.Paint(0, at, radius, 0.5f) };
            for (var z = -32; z < 32; z += 16)
            for (var x = -32; x < 32; x += 16)
            {
                if (!after.StandsAsIn(before, 0, x, z, 16)) continue;
                same++;
                Assert.Equal(Fill(before.Ground, before.Plants, x, z, 16), Fill(after.Ground, after.Plants, x, z, 16));
            }
        }
        Assert.InRange(same, 200 * 12, 200 * 15);
    }

    /// <summary>The trees of a stroke are looked up by their square; with one hash for a whole ground, a stroke in a large forest takes long.</summary>
    [Fact]
    public void TheSquaresOfAGroundHaveHashesOfTheirOwn()
    {
        var hashes = new HashSet<int>();
        for (var z = -32; z < 32; z++)
        for (var x = -32; x < 32; x++) hashes.Add(new PlantTrunk { Of = new Entity(7), X = x, Z = z }.GetHashCode());

        Assert.True(hashes.Count > 4000, $"4096 squares have {hashes.Count} hashes.");
    }

    [Fact]
    public void PlantsStandOnTheGroundWhereItIsNeitherTooSteepNorTooHigh()
    {
        var ground = new TerrainField(64).Raise(Vector2.Zero, 20f, 14f);
        var kind = Grass with { MaxSlope = 0.5f, MinHeight = 0.5f, MaxHeight = 12f, MinSize = 1f, MaxSize = 2f, Align = 1f };
        var plants = Fill(ground, Everywhere(1f, kind));
        Assert.NotEmpty(plants);
        foreach (var plant in plants)
        {
            Assert.Equal(ground.HeightAt(plant.At.X, plant.At.Z), plant.At.Y);
            Assert.InRange(plant.At.Y, 0.5f, 12f);
            Assert.InRange(plant.Size, 1f, 2f);
            Assert.InRange(plant.Rank, 0f, 1f);
            // Square to the ground, whose slope is that between points a meter apart.
            var up = Vector3.Transform(Vector3.UnitY, plant.Turn);
            Assert.True(up.Y > MathF.Cos(0.501f), $"{up} at {plant.At}");
            var slope = (ground.HeightAt(plant.At.X + 0.5f, plant.At.Z) - ground.HeightAt(plant.At.X - 0.5f, plant.At.Z));
            Assert.Equal(-slope, up.X / up.Y, 0.01f);
        }
        Assert.All(Fill(ground, Everywhere(1f, kind with { Align = 0f })), static plant => Assert.Equal(1f, Vector3.Transform(Vector3.UnitY, plant.Turn).Y, 1e-5f));
        // They face every way.
        var quarters = plants.Select(static plant => Vector3.Transform(Vector3.UnitX, plant.Turn)).GroupBy(static front => (front.X > 0f, front.Z > 0f)).Select(static group => group.Count()).ToArray();
        Assert.Equal(4, quarters.Length);
        Assert.InRange(quarters.Min(), 0.2f * plants.Count, 0.25f * plants.Count);
    }

    [Theory]
    [InlineData(PlantShape.Grass, 1, 0.5f)]
    [InlineData(PlantShape.Flower, 4, 0.5f)]
    [InlineData(PlantShape.Bush, 80, 1.3f)]
    [InlineData(PlantShape.Tree, 380, 7f)]
    internal void APlantOfTheEngineStandsOnItsRootAndHasFewTrianglesFarAway(PlantShape shape, int mostClusters, float mostHeight)
    {
        var mesh = PlantShapes.Mesh(shape);
        Assert.InRange(mesh.Clusters.Length / 4, 1, mostClusters);
        Assert.InRange(mesh.Bounds[1], -0.4f, 0f);
        Assert.InRange(mesh.Bounds[4], 0.3f, mostHeight);
        var word = mesh.ClusterLod!;
        var number = MemoryMarshal.Cast<uint, float>(word);
        var triangles = new int[4];
        for (var c = 0; c < mesh.Clusters.Length / 4; c++)
        {
            triangles[word[c * 12 + 10] & 0xffu] += (int)mesh.Clusters[c * 4 + 3];
            Assert.True(number[c * 12 + 9] == -1f || number[c * 12 + 9] > number[c * 12 + 8]);
        }
        if (shape is PlantShape.Bush or PlantShape.Tree) Assert.True(triangles[2] > 0 && triangles[2] * 3 < triangles[0], string.Join(", ", triangles));
    }
}
