using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

public sealed class PickedDrawsTests
{
    // The box x, y, z in [-10, 10], as six inward planes.
    private static readonly float[] Box =
    [
        1f, 0f, 0f, 10f, -1f, 0f, 0f, 10f,
        0f, 1f, 0f, 10f, 0f, -1f, 0f, 10f,
        0f, 0f, 1f, 10f, 0f, 0f, -1f, 10f,
    ];

    private static InstanceRecord Record(float x = 0f, float scale = 1f, float radius = 1f, uint material = 3u) => new()
    {
        World = [scale, 0f, 0f, x, 0f, scale, 0f, 0f, 0f, 0f, scale, 0f],
        Bounds = [0f, 0f, 0f, radius],
        FirstCluster = 40u,
        ClusterCount = 9u,
        LeafClusterCount = 4u,
        Material = material,
    };

    private static InstancePick Pick(InstanceRecord record)
    {
        using var pool = new InstancePool();
        var slot = pool.Allocate(1UL, 1);
        pool.Write(slot, record);
        Assert.True(pool.TryPick(slot, out var pick));
        Assert.Equal((slot, (int)record.Material, 40u), (pick.Slot, pick.Material, pick.FirstCluster));
        return pick;
    }

    [Fact]
    public void AnInstanceIsPickedWithTheClustersThatDrawItOnce()
    {
        Assert.Equal(4u, Pick(Record()).ClusterCount);
        Assert.Equal(9u, Pick(Record() with { LeafClusterCount = 0u }).ClusterCount);
        Assert.Equal(9u, Pick(Record() with { PageBase = 7u }).ClusterCount);
        Assert.Equal(4u, Pick(Record() with { PageBase = 7u, Flags = InstancePool.FlagDeformed }).ClusterCount);
    }

    [Fact]
    public void ASlotThatDrawsNothingIsNotPicked()
    {
        using var pool = new InstancePool();
        var slot = pool.Allocate(1UL, 1);
        Assert.False(pool.TryPick(slot, out _));
        pool.Write(slot, Record());
        Assert.True(pool.TryPick(slot, out _));
        pool.Free(1UL);
        Assert.False(pool.TryPick(slot, out _));
    }

    [Theory]
    [InlineData(10.9f, 1f, true)]
    [InlineData(11.1f, 1f, false)]
    [InlineData(12.9f, 3f, true)]
    [InlineData(13.1f, 3f, false)]
    public void AnInstanceMayTouchWhatItsScaledSphereReaches(float x, float scale, bool touches)
    {
        var pick = Pick(Record(x, scale));
        Assert.Equal(touches, pick.MayTouch(Box));
        Assert.Equal(touches, pick.MayTouch(Vector3.Zero, 10f));
    }

    [Fact]
    public void AnInstanceWhoseSphereSaysNothingMayTouchEverything()
    {
        foreach (var record in new[] { Record(x: 500f) with { Flags = InstancePool.FlagDeformed }, Record(x: 500f, radius: 0f) })
        {
            var pick = Pick(record);
            Assert.True(pick.MayTouch(Box));
            Assert.True(pick.MayTouch(Vector3.Zero, 10f));
        }
    }

    [Fact]
    public void NeighboursWithOnePipelineBecomeOneDrawUntilTheGroupEnds()
    {
        var glass = new CachedPipeline<IGpuRenderPipeline>();
        var smoke = new CachedPipeline<IGpuRenderPipeline>();
        InstancePick Of(int slot, uint first, uint count) => new() { Slot = slot, FirstCluster = first, ClusterCount = count };
        var draws = new PickedDraws();

        draws.Add(Of(5, 10u, 2u), glass, "glass");
        draws.Add(Of(2, 30u, 1u), glass, "glass");
        draws.Add(Of(7, 50u, 2u), smoke, "smoke");
        draws.Add(Of(1, 70u, 1u), glass, "glass");
        Assert.Equal(0..3, draws.EndGroup());
        draws.Add(Of(1, 70u, 1u), glass, "glass");
        Assert.Equal(3..4, draws.EndGroup());
        Assert.Equal(4..4, draws.EndGroup());

        Assert.Equal([5u, 10u, 5u, 11u, 2u, 30u, 7u, 50u, 7u, 51u, 1u, 70u, 1u, 70u], draws.Visible.ToArray());
        Assert.Equal(
            [(glass, 0u, 3u), (smoke, 3u, 2u), (glass, 5u, 1u), (glass, 6u, 1u)],
            draws.ToRuns().Select(static r => (r.Pipeline, r.First, r.ClusterCount)));

        draws.Clear();
        Assert.Empty(draws.ToRuns());
        draws.Add(Of(4, 8u, 1u), smoke, "smoke");
        Assert.Equal(0..1, draws.EndGroup());
    }
}
