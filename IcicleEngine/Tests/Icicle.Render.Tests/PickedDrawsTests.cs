using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Deform;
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
    public void APosedInstanceMayTouchWhereverItsDeformerCanPutAVertex()
    {
        var random = new Random(7);
        float Next(float reach) => (random.NextSingle() * 2f - 1f) * reach;
        Vector3 NextVector(float reach) => new(Next(reach), Next(reach), Next(reach));
        Matrix4x4 NextMatrix() => Matrix4x4.CreateScale(NextVector(2f)) *
            Matrix4x4.CreateFromYawPitchRoll(Next(3f), Next(3f), Next(3f)) * Matrix4x4.CreateTranslation(NextVector(5f));

        const int vertices = 8, jointCount = 3;
        for (var round = 0; round < 50; round++)
        {
            var bind = Enumerable.Range(0, vertices).Select(_ => NextVector(1f)).ToArray();
            var deltas = Enumerable.Range(0, vertices).Select(_ => NextVector(1f)).ToArray();
            var inverseBind = Enumerable.Range(0, jointCount).Select(_ => NextMatrix()).ToArray();
            var joints = Enumerable.Range(0, jointCount).Select(_ => NextMatrix()).ToArray();
            var share = Enumerable.Range(0, vertices).Select(_ => (ushort)random.Next(65536)).ToArray();
            var weight = Next(2f);
            var reach = new PosedReach(BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f)) with
            {
                Positions = [.. bind.SelectMany(static v => new[] { v.X, v.Y, v.Z })],
                Joints = [.. Enumerable.Range(0, vertices).SelectMany(static v => new ushort[] { (ushort)(v % jointCount), (ushort)((v + 1) % jointCount), 0, 0 })],
                Weights = [.. share.SelectMany(static w => new ushort[] { w, (ushort)(65535 - w), 0, 0 })],
                Skin = new BakedSkin
                {
                    Joints = ["a", "b", "c"],
                    InverseBindMatrices = MemoryMarshal.Cast<Matrix4x4, float>(inverseBind).ToArray(),
                },
                MorphDeltas = new BakedMorphDeltas
                {
                    Offsets = [.. Enumerable.Range(0, vertices + 1).Select(static v => (uint)v)],
                    Targets = new byte[vertices],
                    Positions = [.. deltas.SelectMany(static v => new[] { v.X, v.Y, v.Z })],
                    Normals = new float[3 * vertices],
                },
            });

            var (center, radius) = reach.SphereOf(default, [.. joints.SelectMany(RowMajor3x4)], MathF.Abs(weight));
            for (var v = 0; v < vertices; v++)
            {
                var at = bind[v] + weight * deltas[v];
                var posed = Vector3.Lerp(
                    Vector3.Transform(at, inverseBind[(v + 1) % jointCount] * joints[(v + 1) % jointCount]),
                    Vector3.Transform(at, inverseBind[v % jointCount] * joints[v % jointCount]),
                    share[v] / 65535f);
                Assert.True(Vector3.Distance(center, posed) <= radius + 1e-3f, $"Round {round}: vertex {v} at {posed} left ({center}, {radius}).");
            }
        }

        static float[] RowMajor3x4(Matrix4x4 m) => [m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43];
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
