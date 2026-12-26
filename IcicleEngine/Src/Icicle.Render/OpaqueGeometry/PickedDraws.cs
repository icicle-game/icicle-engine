using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Pools;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>
/// Turns Instances a pass picked on the CPU, in the order it wants them, into draws: one list of (slot, cluster) pairs
/// and one draw per run of neighbours that share a pipeline.
/// </summary>
internal sealed class PickedDraws
{
    internal readonly record struct Run(CachedPipeline<IGpuRenderPipeline> Pipeline, string BucketKey, uint First, uint ClusterCount);

    private readonly List<uint> _visible = [];
    private readonly List<Run> _runs = [];
    private int _group;

    public ReadOnlySpan<uint> Visible => CollectionsMarshal.AsSpan(_visible);

    /// <summary>A copy of the runs, for the pass to draw after this list has moved on to the next View.</summary>
    public Run[] ToRuns() => [.. _runs];

    public void Clear()
    {
        _visible.Clear();
        _runs.Clear();
        _group = 0;
    }

    public void Add(in InstancePick pick, CachedPipeline<IGpuRenderPipeline> pipeline, string bucketKey)
    {
        var first = (uint)(_visible.Count / 2);
        for (var c = 0u; c < pick.ClusterCount; c++)
        {
            _visible.Add((uint)pick.Slot);
            _visible.Add(pick.FirstCluster + c);
        }
        if (_runs.Count > _group && ReferenceEquals(_runs[^1].Pipeline, pipeline))
            _runs[^1] = _runs[^1] with { ClusterCount = _runs[^1].ClusterCount + pick.ClusterCount };
        else
            _runs.Add(new Run(pipeline, bucketKey, first, pick.ClusterCount));
    }

    /// <summary>The runs added since the last group; a run never reaches into the next one.</summary>
    public Range EndGroup()
    {
        var group = _group.._runs.Count;
        _group = _runs.Count;
        return group;
    }

    public static void Draw(IGpuRenderPassEncoder encoder, IPassResources resources, ReadOnlySpan<Run> runs)
    {
        foreach (var run in runs)
        {
            if (run.Pipeline.Pipeline is not { } pipeline) continue;
            resources.DrawBucket(run.BucketKey);
            encoder.SetPipeline(pipeline);
            encoder.Draw(ClusterCuller.VerticesPerCluster, run.ClusterCount, 0, run.First);
        }
    }
}
