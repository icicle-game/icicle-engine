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
