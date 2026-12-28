using Icicle.Gpu;

namespace Icicle.Render.Features;

/// <summary>Fills the mip levels of an <c>rgba16float</c> texture, each half as sharp as the one before.</summary>
internal static class BlurLevels
{
    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        "icicle.blurLevels",
        """
@group(0) @binding(0) var sharper: texture_2d<f32>;
@group(0) @binding(1) var smooth_sampler: sampler;
@group(0) @binding(2) var blurred: texture_storage_2d<rgba16float, write>;

@compute @workgroup_size(8, 8) fn cs(@builtin(global_invocation_id) id: vec3u) {
  let size = textureDimensions(blurred);
  if (any(id.xy >= size)) { return; }
  let uv = (vec2f(id.xy) + 0.5) / vec2f(size);
  let t = 1.0 / vec2f(textureDimensions(sharper));
  var sum = vec4f(0.0);
  for (var y = -1.0; y <= 1.0; y += 2.0) {
    for (var x = -1.0; x <= 1.0; x += 2.0) { sum += textureSampleLevel(sharper, smooth_sampler, uv + vec2f(x, y) * t, 0.0); }
  }
  textureStore(blurred, id.xy, sum * 0.25);
}
""");

    private static readonly SharedKey<IGpuSampler> SamplerKey = new(static session => session.Device.CreateSampler(new GpuSamplerDescriptor
    {
        Label = "icicle.blurLevels",
        MagFilter = GpuFilterMode.Linear,
        MinFilter = GpuFilterMode.Linear,
        MipmapFilter = GpuFilterMode.Linear,
        AddressModeU = GpuAddressMode.ClampToEdge,
        AddressModeV = GpuAddressMode.ClampToEdge,
    }));

    /// <summary>Reads between texels and between levels.</summary>
    public static IGpuSampler Sampler(GpuSession session) => session.Shared(SamplerKey);

    /// <summary>How many of at most <paramref name="most"/> levels a texture of a size has.</summary>
    public static uint CountOf(uint width, uint height, uint most) =>
        Math.Min(most, (uint)System.Numerics.BitOperations.Log2(Math.Max(width, height)) + 1u);

    /// <summary>Fills levels 1 and up of each texture from its level 0.</summary>
    public static void Add(IGraphBuilder graph, GpuSession session, string name, params GraphTexture[] textures)
    {
        var blur = session.Pipelines.Compute("icicle.blurLevels", new ComputePipelineRequest(
            static () => Shader,
            new ComputePipelineState { Label = "icicle.blurLevels", Compute = new ComputeStageState { EntryPoint = "cs" } }));
        var sampler = Sampler(session);
        graph.ComputePass(
            name,
            new PassDeclaration
            {
                Reads = [.. textures.Select(t => GraphAccess.Read(t, GraphTextureUsage.Sampled))],
                Writes = [.. textures.Select(t => GraphAccess.Write(t, GraphTextureUsage.Storage))],
            },
            (pass, r) =>
            {
                if (blur.Pipeline is not { } pipeline) return;
                pass.SetPipeline(pipeline);
                foreach (var each in textures)
                {
                    var texture = r.Texture(each);
                    for (var level = 1u; level < texture.MipLevelCount; level++)
                    {
                        IGpuTextureView View(uint of) => r.TrackTransient(texture.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = of, MipLevelCount = 1 }));
                        pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                        {
                            Label = "icicle.blurLevels",
                            Layout = pipeline.GetBindGroupLayout(0),
                            Entries = [GpuBindGroupEntry.FromTextureView(0, View(level - 1u)), GpuBindGroupEntry.FromSampler(1, sampler), GpuBindGroupEntry.FromTextureView(2, View(level))],
                        })));
                        pass.DispatchWorkgroups((Math.Max(1u, texture.Width >> (int)level) + 7u) / 8u, (Math.Max(1u, texture.Height >> (int)level) + 7u) / 8u);
                    }
                }
            });
    }
}
