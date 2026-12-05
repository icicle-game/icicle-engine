using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>One binding at <c>@group(0)</c> for a <see cref="FullscreenPass"/>: either a graph resource access or a sampler.</summary>
public readonly struct FullscreenBinding
{
    public GraphAccess? Access { get; }
    public IGpuSampler? Sampler { get; }

    public FullscreenBinding(GraphAccess access) => Access = access;
    public FullscreenBinding(IGpuSampler sampler) => Sampler = sampler;

    public static implicit operator FullscreenBinding(GraphAccess access) => new(access);
    public static FullscreenBinding Of(IGpuSampler sampler) => new(sampler);
}

public sealed record FullscreenPassSpec
{
    public required string Name { get; init; }
    /// <summary>The pipeline's key in the session's Pipeline Cache.</summary>
    public required string Key { get; init; }
    /// <summary>A fragment stage together with <see cref="FullscreenPass.VertexShader"/>.</summary>
    public required Func<ShaderSource> Shader { get; init; }
    public required FragmentStageState Fragment { get; init; }
    public required IReadOnlyList<GraphTexture> Color { get; init; }
    /// <summary>In pixels of <see cref="Color"/>; all of it when omitted.</summary>
    public (int X, int Y, int Width, int Height)? Viewport { get; init; }
    /// <summary>In pixels of <see cref="Color"/>; all of it when omitted.</summary>
    public (int X, int Y, int Width, int Height)? Scissor { get; init; }
    /// <summary>What the shader's <c>@group(0)</c> binds: a resource the pass reads, or a sampler.</summary>
    public required IReadOnlyDictionary<uint, FullscreenBinding> Bindings { get; init; }
}

/// <summary>Shared full-screen triangle helper used by post-processing, sky, grid, highlight, and debug views.</summary>
public static class FullscreenPass
{
    /// <summary>The vertex stage of a <see cref="FullscreenPass"/>'s shader; <c>uv</c> is (0, 0) at the viewport's top left.</summary>
    public const string VertexShader = """

struct Fullscreen { @builtin(position) position: vec4f, @location(0) uv: vec2f }

@vertex fn vs(@builtin(vertex_index) v: u32) -> Fullscreen {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return Fullscreen(vec4f(p, 0.0, 1.0), vec2f(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5));
}
""";

    public static bool IsSrgbFormat(GpuTextureFormat format) =>
        format is GpuTextureFormat.Rgba8UnormSrgb or GpuTextureFormat.Bgra8UnormSrgb;

    /// <summary>Adds a raster pass that runs a fragment shader over a viewport; draws nothing while its pipeline compiles.</summary>
    public static void Add(IGraphBuilder graph, GpuSession session, FullscreenPassSpec spec)
    {
        var cached = session.Pipelines.Render(
            spec.Key,
            new RenderPipelineRequest(
                spec.Shader,
                new RenderPipelineState
                {
                    Label = spec.Key,
                    Layout = null,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = spec.Fragment,
                }));

        var reads = new List<GraphAccess>();
        foreach (var bound in spec.Bindings.Values)
        {
            if (bound.Access is { } a) reads.Add(a);
        }

        graph.RasterPass(
            spec.Name,
            new RasterPassDeclaration { Color = spec.Color, Reads = reads },
            (pass, r) =>
            {
                var pipeline = cached.Pipeline;
                if (pipeline is null) return;
                if (spec.Viewport is { } vp)
                    pass.SetViewport(vp.X, vp.Y, vp.Width, vp.Height, 0f, 1f);
                if (spec.Scissor is { } sc)
                    pass.SetScissorRect((uint)sc.X, (uint)sc.Y, (uint)sc.Width, (uint)sc.Height);
                pass.SetPipeline(pipeline);

                var entries = new List<GpuBindGroupEntry>(spec.Bindings.Count);
                foreach (var (binding, bound) in spec.Bindings)
                {
                    if (bound.Sampler is { } sampler)
                    {
                        entries.Add(GpuBindGroupEntry.FromSampler(binding, sampler));
                    }
                    else if (bound.Access is { } acc)
                    {
                        if (acc.Resource.Type == GraphResourceType.Texture)
                        {
                            entries.Add(GpuBindGroupEntry.FromTextureView(
                                binding,
                                r.Texture(new GraphTexture(acc.Resource.Index)).CreateView()));
                        }
                        else
                        {
                            entries.Add(GpuBindGroupEntry.FromBuffer(
                                binding,
                                r.Buffer(new GraphBuffer(acc.Resource.Index))));
                        }
                    }
                }
                var layout = pipeline.GetBindGroupLayout(0);
                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = layout,
                    Entries = entries,
                })));
                pass.Draw(3);
            });
    }
}
