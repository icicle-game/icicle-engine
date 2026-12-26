using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>How many workgroups a stage runs.</summary>
public readonly record struct Workgroups(uint X, uint Y = 1, uint Z = 1)
{
    /// <summary>What every device allows along each dimension of one dispatch.</summary>
    private const uint MostPerDimension = 65535;

    /// <summary>The buffer the GPU reads the three counts from, in place of X, Y and Z.</summary>
    public GraphBuffer? Indirect { get; private init; }
    public ulong IndirectOffset { get; private init; }

    public static Workgroups From(GraphBuffer indirect, ulong offset = 0) =>
        new(0) { Indirect = indirect, IndirectOffset = offset };

    /// <summary>
    /// A row of <paramref name="count"/> workgroups, folded into several rows along Y when one dimension cannot hold it.
    /// The shader's place in it is <c>workgroup_id.y * num_workgroups.x + workgroup_id.x</c>, which can lie past
    /// <paramref name="count"/> in the last row: there it must do nothing.
    /// </summary>
    public static Workgroups Folded(uint count)
    {
        if (count <= MostPerDimension) return new(count);
        var rows = (count - 1) / MostPerDimension + 1;
        return new((count - 1) / rows + 1, rows);
    }
}

public readonly record struct ComputeStage(CachedPipeline<IGpuComputePipeline> Pipeline, Workgroups Work);

public sealed record ComputePassSpec
{
    public required string Name { get; init; }
    /// <summary>What the pass runs, in order, over the same bindings; nothing when empty.</summary>
    public required IReadOnlyList<ComputeStage> Stages { get; init; }
    /// <summary>What the shaders' <c>@group(0)</c> binds: resources the pass reads or writes, and samplers.</summary>
    public required IReadOnlyDictionary<uint, PassBinding> Bindings { get; init; }
    /// <summary>The layout the pipelines were made with; required when several stages share the bindings, else the pipeline's own.</summary>
    public IGpuBindGroupLayout? Layout { get; init; }
}

/// <summary>A compute pass described once: what it accesses in the graph and what it binds both come from its bindings.</summary>
public static class ComputePass
{
    /// <summary>Adds the pass; it does nothing while one of its pipelines compiles.</summary>
    public static void Add(IGraphBuilder graph, ComputePassSpec spec)
    {
        var reads = new List<GraphAccess>();
        var writes = new List<GraphAccess>();
        foreach (var bound in spec.Bindings.Values)
        {
            if (bound.Access is { } access) (access.Writes ? writes : reads).Add(access);
        }
        foreach (var stage in spec.Stages)
        {
            if (stage.Work.Indirect is { } counts) reads.Add(GraphAccess.Read(counts, GraphBufferUsage.Indirect));
        }

        graph.ComputePass(
            spec.Name,
            new PassDeclaration { Reads = reads, Writes = writes },
            (pass, r) =>
            {
                var pipelines = new IGpuComputePipeline[spec.Stages.Count];
                for (var i = 0; i < pipelines.Length; i++)
                {
                    if (spec.Stages[i].Pipeline.Pipeline is not { } ready) return;
                    pipelines[i] = ready;
                }
                if (pipelines.Length == 0) return;

                pass.SetBindGroup(0, PassBinding.Group(r, spec.Name, spec.Layout ?? pipelines[0].GetBindGroupLayout(0), spec.Bindings));
                for (var i = 0; i < pipelines.Length; i++)
                {
                    pass.SetPipeline(pipelines[i]);
                    var work = spec.Stages[i].Work;
                    if (work.Indirect is { } counts)
                        pass.DispatchWorkgroupsIndirect(r.Buffer(counts), work.IndirectOffset);
                    else
                        pass.DispatchWorkgroups(work.X, work.Y, work.Z);
                }
            });
    }
}
