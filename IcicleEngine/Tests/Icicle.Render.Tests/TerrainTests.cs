using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

public sealed class TerrainTests
{
    private static TerrainField Rolling(int size)
    {
        var field = new TerrainField(size);
        var random = new Random(5);
        for (var i = 0; i < size * size / 200; i++)
            field = field.Raise(new((random.NextSingle() - 0.5f) * size, (random.NextSingle() - 0.5f) * size), 3f + 20f * random.NextSingle(), 5f * random.NextSingle() - 2f);
        return field;
    }

    private sealed record Drawn(int Level, Vector4 Sphere, Vector4 Parent, float Error, float ParentError, List<Vector3[]> Triangles);

    /// <summary>The regions of a mesh, each drawn as a whole or not at all.</summary>
    private static List<Drawn> Regions(BakedMesh mesh)
    {
        var regions = new SortedDictionary<uint, Drawn>();
        var numbers = MemoryMarshal.Cast<uint, float>(mesh.ClusterLod);
        for (var c = 0; c < mesh.Clusters.Length / 4; c++)
        {
            var word = mesh.ClusterLod![c * 12 + 10];
            var its = new Drawn((int)(word & 0xffu), new(numbers.Slice(c * 12, 4)), new(numbers.Slice(c * 12 + 4, 4)), numbers[c * 12 + 8], numbers[c * 12 + 9], []);
            var region = regions.TryGetValue(word >> 16, out var known) ? known : regions[word >> 16] = its;
            Assert.Equal(region with { Triangles = its.Triangles }, its);
            Assert.InRange(mesh.Clusters[c * 4 + 2], 3u, 64u);
            Assert.InRange(mesh.Clusters[c * 4 + 3], 1u, 124u);
            var sphere = new Vector4(mesh.ClusterBounds.AsSpan(c * 8, 4));
            for (var t = 0; t < mesh.Clusters[c * 4 + 3]; t++)
            {
                var corners = new Vector3[3];
                for (var k = 0; k < 3; k++)
                {
                    var vertex = mesh.ClusterVertices[mesh.Clusters[c * 4] + mesh.ClusterTriangles[mesh.Clusters[c * 4 + 1] + t * 3 + k]];
                    corners[k] = new(mesh.Positions.AsSpan((int)vertex * 3, 3));
                    Assert.True(Vector3.Distance(corners[k], sphere.AsVector3()) < sphere.W + 1e-3f);
                }
                region.Triangles.Add(corners);
            }
        }
        return [.. regions.Values];
    }

    [Fact]
    public void EveryLevelCoversItsSquaresAndMeetsItsNeighboursInEveryPoint()
    {
        var regions = Regions(TerrainTiles.Bake(Rolling(64), -32, -32));
        Assert.Equal([16, 16, 4, 1], Enumerable.Range(0, 4).Select(level => regions.Count(region => region.Level == level)));
        foreach (var region in regions)
        {
            var (area, edges) = (0f, new HashSet<(Vector3, Vector3)>());
            foreach (var triangle in region.Triangles)
            {
                var up = Vector3.Cross(triangle[1] - triangle[0], triangle[2] - triangle[0]).Y / 2f;
                Assert.True(up > 0f, "a triangle faces down or is flat");
                area += up;
                for (var k = 0; k < 3; k++) Assert.True(edges.Add((triangle[k], triangle[(k + 1) % 3])));
            }
            var open = edges.Where(edge => !edges.Contains((edge.Item2, edge.Item1))).ToList();
            var side = region.Level < 2 ? 16f : 16f * (region.Level * 2 - 2);
            Assert.Equal(side * side, area, 0.01f);
            // What is open is the edge of the square, a meter at a time.
            Assert.Equal(4 * (int)side, open.Count);
            Assert.All(open, static edge => Assert.Equal(1f, MathF.Abs(edge.Item1.X - edge.Item2.X) + MathF.Abs(edge.Item1.Z - edge.Item2.Z)));
        }
        Assert.Equal(352, regions[^1].Triangles.Count);
    }

    /// <summary>Furrows along Z that are farther from the ground at two meters between points than at four; between them the ground is flat where regions meet.</summary>
    private static TerrainField Furrows()
    {
        var field = new TerrainField(128);
        for (var z = 0; z < 64; z++)
        for (var x = -64; x < 0 && z % 16 != 0; x++) field = field.Raise(new(x, z), 0.5f, new[] { 0f, 0.75f, -0.5f, 0.75f }[(x + 64) % 4]);
        return field;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACoarseLevelKnowsHowFarItIsFromTheGround(bool isPloughed)
    {
        var field = isPloughed ? Furrows() : Rolling(128);
        var regions = Regions(TerrainTiles.Bake(field, -64, 0));
        foreach (var region in regions)
        {
            // Points between those that the triangles share.
            var worst = 0f;
            foreach (var t in region.Triangles)
            {
                var middle = (t[0] + t[1] + t[2]) / 3f;
                worst = MathF.Max(worst, MathF.Abs(middle.Y - field.HeightAt(middle.X - 64f, middle.Z)));
            }
            Assert.True(worst <= region.Error + 1e-3f, $"level {region.Level}: {worst} m and not {region.Error}");
            if (region.Level == 0) Assert.Equal(0f, region.Error);
            if (region.Level == 3)
            {
                Assert.Equal(-1f, region.ParentError);
                Assert.True(region.Error > 0.2f);
                continue;
            }
            // Never finer or smaller than what it stands for, or both would be drawn, or none.
            var parent = Assert.Single(regions, other => other.Level == region.Level + 1 && other.Sphere == region.Parent);
            Assert.Equal(parent.Error, region.ParentError);
            Assert.True(parent.Error >= region.Error);
            Assert.True(Vector3.Distance(parent.Sphere.AsVector3(), region.Sphere.AsVector3()) + region.Sphere.W <= parent.Sphere.W + 1e-3f);
        }
        Assert.All(Regions(TerrainTiles.Bake(new TerrainField(64), -32, -32)), static region => Assert.Equal(0f, region.Error));
    }

    [Fact]
    public void APointHasTheSlopeAcrossTilesAndCountsMeters()
    {
        var field = Rolling(128);
        var (left, right) = (TerrainTiles.Bake(field, -64, 0), TerrainTiles.Bake(field, 0, 0));
        for (var z = 0; z <= 64; z++)
        {
            var (a, b) = (z * 65 + 64, z * 65);
            Assert.Equal(left.Positions[a * 3 + 1], right.Positions[b * 3 + 1]);
            Assert.Equal(left.Normals.AsSpan(a * 7, 7), right.Normals.AsSpan(b * 7, 7));
            Assert.Equal(left.Attributes.AsSpan(a * 3, 3), right.Attributes.AsSpan(b * 3, 3));
        }
        for (var i = 0; i < 65 * 65; i++)
        {
            var vertex = right.Normals.AsSpan(i * 7, 7);
            var (normal, tangent) = (new Vector3(vertex[..3]), new Vector3(vertex[3..6]));
            Assert.Equal(1f, tangent.Length(), 1e-5f);
            Assert.Equal(0f, Vector3.Dot(normal, tangent), 1e-5f);
            Assert.True((Vector3.Cross(normal, tangent) * vertex[6]).Z > 0f);
        }
        Assert.Equal((5f, 3f), (BitConverter.UInt32BitsToSingle(right.Attributes[(3 * 65 + 5) * 3]), BitConverter.UInt32BitsToSingle(right.Attributes[(3 * 65 + 5) * 3 + 1])));
    }

    private static async Task<App> StartAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin, TerrainPlugin.Instance],
            Host: new MinimalCpuHost()));
        await app.StartAsync();
        return app;
    }

    private static List<(Entity Entity, TerrainTile Tile)> Tiles(App app)
    {
        var tiles = new List<(Entity, TerrainTile)>();
        foreach (var (entity, tile) in Query<TerrainTile>.In(app.World)) tiles.Add((entity, tile));
        return tiles;
    }

    private static int Meshes(App app) => app.Assets.GetEntries("icicle.mesh").Count(static mesh => mesh.State == AssetState.Ready);

    [Fact]
    public async Task AStrokeOfTheBrushChangesOnlyTheTilesItTouches()
    {
        await using var app = await StartAsync();
        var field = Rolling(256);
        var heights = app.Assets.Create("icicle.terrain:#hills", field);
        var ground = app.World.Spawn(new Transform(new Vector3(5f, 1f, 2f)), new Terrain { Heights = heights });
        app.Step(1d / 60);
        app.Step(1d / 60);
        Dictionary<TerrainTile, (Entity Entity, BakedMesh Mesh)> Now() =>
            Tiles(app).ToDictionary(static tile => tile.Tile, tile => (tile.Entity, app.Assets.GetData<BakedMesh>(app.World.Get<MeshRenderer>(tile.Entity).Mesh)!));
        var before = Now();
        Assert.Equal(16, before.Count);
        Assert.All(before.Values, tile => Assert.True(app.World.Has<Generated>(tile.Entity) && app.World.Get<ChildOf>(tile.Entity).Parent == ground));
        Assert.Equal(new Vector3(-128f + 64f, 0f, -128f), app.World.Get<Transform>(before[new() { X = 1, Z = 0 }].Entity).Translation);

        // At 61 on X the tile that begins at 64 has the same heights, and another slope at its edge.
        app.Assets.Replace("icicle.terrain:#hills", field.Raise(new(60f, 30f), 4f, 3f));
        app.Step(1d / 60);
        app.Step(1d / 60);
        var after = Now();
        Assert.Equal(before.ToDictionary(static tile => tile.Key, static tile => tile.Value.Entity), after.ToDictionary(static tile => tile.Key, static tile => tile.Value.Entity));
        Assert.Equal([new() { X = 2, Z = 2 }, new() { X = 3, Z = 2 }], after.Keys.Where(tile => after[tile].Mesh != before[tile].Mesh).OrderBy(static tile => tile.X));
    }

    [Fact]
    public async Task TilesComeAndGoWithTheirTerrain()
    {
        await using var app = await StartAsync();
        var alone = app.World.AliveEntityCount;
        var small = app.Assets.Create("icicle.terrain:#small", new TerrainField(64));
        var large = app.Assets.Create("icicle.terrain:#large", Rolling(128));
        var one = app.World.Spawn(new Transform(), new Terrain { Heights = large });
        var other = app.World.Spawn(new Transform(new Vector3(500f, 0f, 0f)), new Terrain { Heights = large });
        app.Step(1d / 60);
        app.Step(1d / 60);
        // Two of the same ground share their meshes.
        Assert.Equal((8, 4), (Tiles(app).Count, Meshes(app)));

        app.World.Set(one, new Terrain { Heights = small });
        app.World.Despawn(other);
        for (var i = 0; i < 3; i++) app.Step(1d / 60);
        Assert.Equal((1, 1), (Tiles(app).Count, Meshes(app)));
        Assert.Equal(new Vector3(-32f, 0f, -32f), app.World.Get<Transform>(Tiles(app)[0].Entity).Translation);

        // An author makes the ground larger and smaller again.
        foreach (var (size, count) in new[] { (192, 9), (64, 1) })
        {
            app.Assets.Replace("icicle.terrain:#small", new TerrainField(size));
            for (var i = 0; i < 3; i++) app.Step(1d / 60);
            Assert.Equal((count, count), (Tiles(app).Count, Meshes(app)));
        }

        // What still loads leaves the old ground; what is empty leaves none.
        app.World.Set(one, new Terrain { Heights = app.Assets.Load("icicle.terrain:later.terrain") });
        if (app.Assets.GetState(app.World.Get<Terrain>(one).Heights) == AssetState.Loading) app.Step(1d / 60);
        app.World.Set(one, new Terrain());
        app.Step(1d / 60);
        app.Step(1d / 60);
        Assert.Equal((0, 0), (Tiles(app).Count, Meshes(app)));

        app.World.Set(one, new Terrain { Heights = small });
        app.Step(1d / 60);
        app.World.Remove<Terrain>(one);
        app.Step(1d / 60);
        app.Step(1d / 60);
        Assert.Equal((alone + 1, 0), (app.World.AliveEntityCount, Meshes(app)));
    }

    // A game changes its ground so, and must not show a frame without any.
    [Fact]
    public async Task TheOldGroundStaysUntilTheNewOneCanBeDrawn()
    {
        await using var app = await StartAsync();
        var (small, large) = (app.Assets.Create("icicle.terrain:#small", new TerrainField(64)), app.Assets.Create("icicle.terrain:#large", Rolling(128)));
        var ground = app.World.Spawn(new Transform(), new Terrain { Heights = large });
        for (var i = 0; i < 3; i++) app.Step(1d / 60);
        foreach (var next in new[] { small, large })
        {
            app.World.Set(ground, new Terrain { Heights = next });
            for (var i = 0; i < 4; i++)
            {
                app.Step(1d / 60);
                Assert.NotEmpty(Tiles(app));
                Assert.All(Tiles(app), tile => Assert.Equal(AssetState.Ready, app.Assets.GetState(app.World.Get<MeshRenderer>(tile.Entity).Mesh)));
            }
            Assert.Equal(next == small ? (1, 1) : (4, 4), (Tiles(app).Count, Meshes(app)));
        }
    }

    [Fact]
    public async Task ATurnedOrScaledTerrainIsLeftOutAndSaysWhy()
    {
        await using var app = await StartAsync();
        string[] Warnings() => [.. app.Log.Read(minLevel: LogLevel.Warn).Records.Select(static r => r.Message)];
        var ground = app.World.Spawn(new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.1f)), new Terrain { Heights = app.Assets.Create("icicle.terrain:#flat", new TerrainField(64)) });
        for (var i = 0; i < 3; i++) app.Step(1d / 60);
        Assert.Contains("turned", Assert.Single(Warnings()), StringComparison.Ordinal);
        Assert.Empty(Tiles(app));
        app.World.Set(ground, new Transform(Vector3.Zero, Quaternion.Identity, new Vector3(2f)));
        for (var i = 0; i < 3; i++) app.Step(1d / 60);
        Assert.Contains("scaled", Warnings()[^1], StringComparison.Ordinal);
        Assert.Equal(2, Warnings().Length);
        app.World.Set(ground, new Transform(new Vector3(3f, 4f, 5f)));
        app.Step(1d / 60);
        app.Step(1d / 60);
        Assert.Single(Tiles(app));
    }

    private sealed class MinimalCpuHost : IHost
    {
        public string Name => "test-cpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }
}
