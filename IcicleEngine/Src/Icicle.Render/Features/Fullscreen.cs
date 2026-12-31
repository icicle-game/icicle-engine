using Icicle.Gpu;

namespace Icicle.Render.Features;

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
    public required IReadOnlyDictionary<uint, PassBinding> Bindings { get; init; }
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

    /// <summary>Has the pipeline of a pass compiled, which <see cref="Add"/> does too, but then only when the pass is needed.</summary>
    internal static CachedPipeline<IGpuRenderPipeline> Prepare(GpuSession session, string key, Func<ShaderSource> shader, FragmentStageState fragment) =>
        session.Pipelines.Render(
            key,
            new RenderPipelineRequest(
                shader,
                new RenderPipelineState
                {
                    Label = key,
                    Layout = null,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = fragment,
                }));

    /// <summary>Adds a raster pass that runs a fragment shader over a viewport; draws nothing while its pipeline compiles.</summary>
    public static void Add(IGraphBuilder graph, GpuSession session, FullscreenPassSpec spec)
    {
        var cached = Prepare(session, spec.Key, spec.Shader, spec.Fragment);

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
                pass.SetBindGroup(0, PassBinding.Group(r, spec.Name, pipeline.GetBindGroupLayout(0), spec.Bindings));
                pass.Draw(3);
            });
    }
}
