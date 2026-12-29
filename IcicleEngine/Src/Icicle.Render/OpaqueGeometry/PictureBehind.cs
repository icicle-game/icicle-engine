using Icicle.Gpu;
using Icicle.Render.Features;

namespace Icicle.Render.OpaqueGeometry;

/// <summary>What surfaces that light goes through show of the things behind them: a copy of the picture before anything is blended over it.</summary>
internal static class PictureBehind
{
    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        "icicle.behindGlass",
        """
@group(0) @binding(0) var scene_color: texture_2d<f32>;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var behind: texture_storage_2d<rgba16float, write>;

@compute @workgroup_size(8, 8) fn cs(@builtin(global_invocation_id) id: vec3u) {
  if (any(id.xy >= textureDimensions(behind))) { return; }
  textureStore(behind, id.xy, vec4f(textureLoad(scene_color, id.xy, 0).rgb, textureLoad(scene_depth, id.xy, 0)));
}
""");

    /// <summary>The picture in levels, each half as sharp as the one before, with the depth of what it shows in its alpha.</summary>
    public static GraphTexture Add(IGraphBuilder graph, GpuSession session, GraphTexture color, GraphTexture depth, uint width, uint height)
    {
        var behind = graph.CreateTexture("icicle.behindGlass", new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Rgba16Float,
            Size = [width, height],
            MipLevelCount = BlurLevels.CountOf(width, height, 12u),
        });
        var copy = session.Pipelines.Compute("icicle.behindGlass", new ComputePipelineRequest(
            static () => Shader,
            new ComputePipelineState { Label = "icicle.behindGlass", Compute = new ComputeStageState { EntryPoint = "cs" } }));
        graph.ComputePass(
            "behind_glass",
            new PassDeclaration
            {
                Reads = [GraphAccess.Read(color, GraphTextureUsage.Sampled), GraphAccess.Read(depth, GraphTextureUsage.Sampled)],
                Writes = [GraphAccess.Write(behind, GraphTextureUsage.Storage)],
            },
            (pass, r) =>
            {
                if (copy.Pipeline is not { } pipeline) return;
                pass.SetPipeline(pipeline);
                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.behindGlass",
                    Layout = pipeline.GetBindGroupLayout(0),
                    Entries =
                    [
                        GpuBindGroupEntry.FromTextureView(0, r.Texture(color).CreateView()),
                        GpuBindGroupEntry.FromTextureView(1, r.Texture(depth).CreateView()),
                        GpuBindGroupEntry.FromTextureView(2, r.TrackTransient(r.Texture(behind).CreateView(new GpuTextureViewDescriptor { MipLevelCount = 1 }))),
                    ],
                })));
                pass.DispatchWorkgroups((width + 7u) / 8u, (height + 7u) / 8u);
            });
        BlurLevels.Add(graph, session, "behind_glass_blur", behind);
        return behind;
    }
}
