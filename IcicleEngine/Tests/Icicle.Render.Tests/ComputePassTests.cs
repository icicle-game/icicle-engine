using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Deform;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

public sealed class ComputePassTests
{
    private static ComputePassSpec SpecOf(GpuSession session, GraphBuffer source, GraphBuffer target, Workgroups work) => new()
    {
        Name = "sum",
        Stages =
        [
            new(session.Pipelines.Compute("sum", new ComputePipelineRequest(
                static () => ShaderSource.RawShader("sum", "@compute @workgroup_size(1) fn sum() {}"),
                new ComputePipelineState { Label = "sum" })), work),
        ],
        Bindings = new Dictionary<uint, PassBinding>
        {
            [0] = GraphAccess.Read(source, GraphBufferUsage.Storage),
            [1] = GraphAccess.Write(target, GraphBufferUsage.Storage),
        },
    };

    [Theory]
    [InlineData(1u, 1u, 1u)]
    [InlineData(65_535u, 65_535u, 1u)]
    [InlineData(65_536u, 32_768u, 2u)]
    [InlineData(131_071u, 43_691u, 3u)]
    [InlineData(200_000u, 50_000u, 4u)]
    public async Task ARowOfWorkgroupsIsFoldedOnlyWhenOneDimensionCannotHoldIt(uint count, uint x, uint y)
    {
        var adapter = new FakeGpuAdapter();
        using var session = await GpuSession.CreateAsync(new FakeGpu(adapter));
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new DelegateFrameFeature("sum", setup: g =>
                {
                    var target = g.CreateBuffer("target", new GraphBufferDescriptor(16));
                    ComputePass.Add(g, SpecOf(session, g.UploadBuffer("source", new byte[16]), target, Workgroups.Folded(count)));
                    g.Output(target);
                }),
            ],
        });

        var compiled = new TaskCompletionSource();
        adapter.LastDevice!.HoldPipelines = compiled.Task;

        graph.Render([]);
        Assert.Empty(adapter.LastDevice.Dispatches);

        compiled.SetResult();
        await session.Pipelines.ReadyAsync();
        graph.Render([]);
        Assert.Equal([(x, y, 1u)], adapter.LastDevice.Dispatches);
    }

    [Fact]
    public async Task APassAccessesWhatItBindsAndTheCountsItIsDispatchedWith()
    {
        using var session = await GpuSession.CreateAsync(new FakeGpu(new FakeGpuAdapter()));
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new DelegateFrameFeature("sum", setup: g =>
                {
                    var target = g.CreateBuffer("target", new GraphBufferDescriptor(16));
                    var counts = g.UploadBuffer("counts", new byte[12]);
                    ComputePass.Add(g, SpecOf(session, g.UploadBuffer("source", new byte[16]), target, Workgroups.From(counts)));
                    g.Output(target);
                }),
            ],
        });

        graph.Render([]);

        var snapshot = graph.Snapshot();
        var pass = Assert.Single(snapshot.Passes, static p => p.Kind == PassKind.Compute);
        Assert.Equal(
            ["read frame/source as storage", "read frame/counts as indirect", "write frame/target as storage"],
            pass.Accesses.Select(static a => $"{a.Access} {a.Resource} as {a.Usage}"));
    }

    /// <summary>One dispatch reaches 65535 workgroups along a dimension, and the Deformer spends one on each Entity.</summary>
    [Fact]
    public async Task EveryEntityIsPosedWhenThereAreMoreThanOneDimensionOfADispatchHolds()
    {
        const int count = 65_537;
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        using var deformer = new Deformer(session, geometry, instances);

        var quad = Primitives.CreateQuad(1f, 1f);
        var vertices = quad.Positions.Length / 3;
        var weights = new ushort[vertices * 4];
        for (var v = 0; v < vertices; v++) weights[v * 4] = ushort.MaxValue;
        var identity = new float[16];
        identity[0] = identity[5] = identity[10] = identity[15] = 1f;
        var baked = BakedMesh.FromMeshData(quad) with
        {
            Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = identity, SkeletonIndices = [0u] },
            Joints = new ushort[vertices * 4],
            Weights = weights,
        };
        var mesh = geometry.Add(baked with { Deform = Deformer.BuildDeformData(baked) });

        // One Entity more than the frame under test poses: its job stays in the buffer after the Entity is gone.
        var regions = new uint[count + 1];
        var poses = new Dictionary<Entity, DeformPose>(count + 1);
        for (var i = 0; i <= count; i++)
        {
            var entity = new Entity((ulong)i + 1);
            regions[i] = deformer.Place(entity, mesh)!.Value;
            instances.Write(instances.Allocate(entity.Raw, 1), new InstanceRecord
            {
                World = ViewMath.Identity3x4,
                Bounds = [0f, 0f, 0f, 0.5f],
                FirstCluster = 0u,
                ClusterCount = 1u,
                Material = 0u,
                Flags = InstancePool.FlagDeformed,
                DeformVertexBase = regions[i],
                StaticVertexBase = (uint)mesh.StaticVertexBase,
            });
            poses[entity] = new DeformPose(ViewMath.Identity3x4, Joints: 0u);
        }
        await deformer.ReadyAsync();
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [.. deformer.Features] });

        async Task<(float[] FirstX, float[] CenterX)> RenderAt(float x)
        {
            deformer.Pose(new DeformFrame([1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0], [], poses));
            graph.Render([]);
            var stream = MemoryMarshal.Cast<byte, uint>(await session.ReadBufferAsync(geometry.Buffer, 0, 48))[0];
            var end = regions.Max() + (uint)vertices;
            var positions = await session.ReadBufferAsync(geometry.Buffer, stream * 4ul, end * 12ul);
            var records = await session.ReadBufferAsync(
                instances.Upload(session), 0, (ulong)((count + 1) * InstancePool.RecordBytes));
            return (
                [.. regions.Select(r => MemoryMarshal.Cast<byte, float>(positions)[(int)r * 3])],
                [.. Enumerable.Range(0, count + 1).Select(i => MemoryMarshal.Cast<byte, float>(records)[i * InstancePool.RecordWords + 12])]);
        }

        var left = quad.Positions[0];
        var (firstX, centerX) = await RenderAt(5f);
        Assert.All(firstX, x => Assert.Equal(left + 5f, x, 3));
        Assert.All(centerX, x => Assert.Equal(5f, x, 3));

        var gone = new Entity((ulong)count + 1);
        deformer.Free(gone);
        poses.Remove(gone);
        (firstX, _) = await RenderAt(9f);
        Assert.All(firstX[..count], x => Assert.Equal(left + 9f, x, 3));
        Assert.Equal(left + 5f, firstX[count], 3);
    }
}
