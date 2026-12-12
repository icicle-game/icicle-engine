using System.Numerics;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class TerrainTests
{
    [Fact]
    public void CrossBoundaryBrushRetainsSharedPositionsAndNormalsAcrossLevels()
    {
        var flat = new TerrainField(101);
        var hill = flat.Raise(new(8, 4), radius: 2.5f, amount: 1.5f);
        Assert.Equal(0, flat[8, 4]);
        Assert.Equal(1.5f, hill[8, 4]);
        Assert.Equal(hill[7, 4], hill[9, 4]);
        var saved = TomlCodec.Emit(hill.ToJson());
        var restored = TerrainField.Parse(TomlCodec.Parse(saved));
        Assert.Equal(saved, TomlCodec.Emit(restored.ToJson()));
        var left = restored.Build(new(0, 0), coarse: false);
        var right = restored.Build(new(1, 0), coarse: true);
        Assert.True(right.Indices.Count < left.Indices.Count);
        foreach (var chunk in new[] { left, right })
        {
            float area = 0;
            for (int i = 0; i < chunk.Indices.Count; i += 3)
            {
                Vector3 P(int j) => chunk.Vertices[chunk.Indices[i + j]].Position;
                var up = Vector3.Cross(P(1) - P(0), P(2) - P(0)).Y;
                Assert.True(up > 0);
                area += up / 2;
            }
            Assert.Equal(64, area);
        }
        var edge = left.Vertices.Where(v => v.Position.X == 8).OrderBy(v => v.Position.Z).ToArray();
        Assert.Equal(9, edge.Length);
        Assert.Equal(edge, right.Vertices.Where(v => v.Position.X == 8).OrderBy(v => v.Position.Z));
        Assert.All(edge, v => Assert.Equal(1f, v.Normal.Length(), .0001f));
        Assert.Throws<ArgumentOutOfRangeException>(() => hill.Raise(new(float.NaN, 2), 4, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => hill.Raise(Vector2.Zero, 1e9f, 1));
    }

    [Fact]
    public void BrushHistoryUpdatesSharedNormalsOnUndoAndAfterSkippedRevisions()
    {
        var initial = new TerrainField(64);
        var changed = initial.Raise(new(7, 4), 1, 4);
        var far = changed.Raise(new(13, 4), 1, 1);
        using var stream = new TerrainStream(9);
        stream.Sync(initial, Vector2.Zero);
        var stable = stream.Resident[new(-1, 0)];
        Assert.Equal(2, stream.Sync(changed, Vector2.Zero));
        var boundary = stream.Resident[new(1, 0)].Vertices.Single(v => v.Position == new Vector3(8, 0, 4));
        Assert.NotEqual(Vector3.UnitY, boundary.Normal);
        Assert.Equal(2, stream.Sync(initial, Vector2.Zero));
        Assert.Equal(2, stream.Sync(far, Vector2.Zero));
        Assert.Same(stable, stream.Resident[new(-1, 0)]);
        Assert.Equal(0, stream.Sync(TerrainField.Parse(far.ToJson()), Vector2.Zero));
        Assert.Equal(9, stream.Sync(new TerrainField(128), Vector2.Zero));
    }

    [Fact]
    public void SmallChangesRebuildOnlyAffectedChunksAndTravelReclaimsEverything()
    {
        var flat = new TerrainField(123);
        var hill = flat.Raise(new(8, 4), 1.25f, 1);
        int acquired = 0, released = 0;
        using var stream = new TerrainStream(9, patch =>
        {
            acquired++;
            return new Lease(() => released++);
        });
        Assert.Equal(9, stream.Sync(flat, new(1, 1)));
        Assert.Equal(0, stream.Sync(flat, new(1, 1)));
        Assert.Equal(2, stream.Sync(hill, new(1, 1)));
        Assert.Equal(9, acquired - released);
        var before = stream.Resident[new(0, 0)];
        Assert.False(before.Coarse);
        Assert.True(stream.Resident[new(1, 0)].Coarse);
        Assert.NotEmpty(before.Vegetation);
        Assert.InRange(stream.PayloadBytes, 1000, 100_000);
        Assert.Equal(2, stream.Sync(flat, new(1, 1)));
        Assert.Equal(2, stream.Sync(hill, new(1, 1)));
        for (int i = 1; i <= 30; i++)
        {
            stream.Sync(hill, new(-100 * i, 50 * i));
            Assert.Equal(9, acquired - released);
        }
        stream.Sync(hill, new(1, 1));
        var again = stream.Resident[new(0, 0)];
        Assert.Equal(before.Vegetation, again.Vegetation);
        Assert.Equal(before.Vertices, again.Vertices);
        stream.Dispose();
        Assert.Equal(acquired, released);
        Assert.Empty(stream.Resident);
    }

    [Fact]
    public void AcquisitionFailureLeavesThePreviousTerrainAvailable()
    {
        int live = 0;
        bool fail = false;
        using var stream = new TerrainStream(4, patch =>
        {
            if (fail && live == 6) throw new InvalidOperationException("Out of memory");
            live++;
            return new Lease(() => live--);
        });
        var terrain = new TerrainField(4);
        stream.Sync(terrain, Vector2.Zero);
        var first = stream.Resident[new(0, 0)];
        fail = true;
        Assert.Throws<InvalidOperationException>(() => stream.Sync(terrain, new(500, 500)));
        Assert.Same(first, stream.Resident[new(0, 0)]);
        Assert.Equal(4, live);
        stream.Dispose();
        Assert.Equal(0, live);
    }

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}
