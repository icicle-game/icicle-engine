using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.tonemap</c>: tonemaps a View's HDR color (<c>icicle.upscaledColor</c> or <c>icicle.sceneColor</c>)
/// and composites it, premultiplied, over the View's target inside its viewport. Supports 1-pass fast path
/// and full post-processing with 4-level downsample + 3-level tent upsample bloom, exposure,
/// PBR Neutral / ACES / AgX / Reinhard / None tonemapping, vignette, and sRGB encoding.
/// </summary>
public static class CompositeFeature
{
    public const string FeatureId = "icicle.tonemap";

    private const string TonemapCommonWgsl = """
fn srgb(c: vec3f) -> vec3f {
  return select(1.055 * pow(c, vec3f(1.0 / 2.4)) - 0.055, 12.92 * c, c <= vec3f(0.0031308));
}

/** Khronos PBR Neutral: keeps hue and leaves colors below 0.76 nearly as they are. */
fn neutral(color: vec3f) -> vec3f {
  let x = min(color.r, min(color.g, color.b));
  var c = color - select(0.04, x - 6.25 * x * x, x < 0.08);
  let peak = max(c.r, max(c.g, c.b));
  let start = 0.76;
  if (peak < start) { return c; }
  let d = 1.0 - start;
  let top = 1.0 - d * d / (peak + d - start);
  c *= top / peak;
  return mix(c, vec3f(top), 1.0 - 1.0 / (0.15 * (peak - top) + 1.0));
}
""";

    private static readonly ShaderSource BasicShader = ShaderSource.RawShader(
        FeatureId,
        """
override encode_srgb: bool;
override pbr_neutral: bool;

@group(0) @binding(0) var scene: texture_2d<f32>;
""" + TonemapCommonWgsl + """
@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let s = textureLoad(scene, vec2u(in.uv * vec2f(textureDimensions(scene))), 0);
  let c = clamp(select(s, vec4f(neutral(s.rgb), s.a), pbr_neutral), vec4f(0.0), vec4f(1.0));
  return vec4f(select(c.rgb, srgb(c.rgb), encode_srgb), c.a);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource BloomPrefilterShader = ShaderSource.RawShader(
        "icicle.bloom.prefilter",
        """
struct BloomParams {
  threshold: f32,
  knee: f32,
  _pad0: f32,
  _pad1: f32,
}
@group(0) @binding(0) var<uniform> params: BloomParams;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let texel = 1.0 / vec2f(textureDimensions(src_tex));
  let c = (
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5,  0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5,  0.5) * texel, 0.0).rgb
  ) * 0.25;
  let br = max(c.r, max(c.g, c.b));
  let knee = max(params.threshold * params.knee, 1e-4);
  let soft = clamp(br - params.threshold + knee, 0.0, 2.0 * knee);
  let contrib = max(br - params.threshold, (soft * soft) / (4.0 * knee)) / max(br, 1e-5);
  return vec4f(max(c * contrib, vec3f(0.0)), 1.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource BloomDownsampleShader = ShaderSource.RawShader(
        "icicle.bloom.downsample",
        """
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let t = 1.0 / vec2f(textureDimensions(src_tex));
  let c =
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-1.0, -1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 1.0, -1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-1.0,  1.0) * t, 0.0).rgb * 0.25 +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 1.0,  1.0) * t, 0.0).rgb * 0.25;
  return vec4f(c, 1.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource BloomUpsampleShader = ShaderSource.RawShader(
        "icicle.bloom.upsample",
        """
@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var lin_sampler: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let t = 1.0 / vec2f(textureDimensions(src_tex));
  var sum = textureSampleLevel(src_tex, lin_sampler, in.uv, 0.0).rgb * 4.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x, 0.0), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x, 0.0), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(0.0, -t.y), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(0.0,  t.y), 0.0).rgb * 2.0;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x, -t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x, -t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-t.x,  t.y), 0.0).rgb;
  sum += textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( t.x,  t.y), 0.0).rgb;
  return vec4f(sum / 16.0, 1.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource PostCompositeShader = ShaderSource.RawShader(
        "icicle.tonemap.post",
        """
override encode_srgb: bool;
override has_bloom: bool;

struct PostUniforms {
  tone_params: vec4f,
  vig_params: vec4f,
}

@group(0) @binding(0) var<uniform> post: PostUniforms;
@group(0) @binding(1) var scene: texture_2d<f32>;
@group(0) @binding(2) var bloom_tex: texture_2d<f32>;
@group(0) @binding(3) var lin_sampler: sampler;
""" + TonemapCommonWgsl + """
fn aces_filmic(x: vec3f) -> vec3f {
  let a = 2.51;
  let b = 0.03;
  let c = 2.43;
  let d = 0.59;
  let e = 0.14;
  return clamp((x * (a * x + b)) / (x * (c * x + d) + e), vec3f(0.0), vec3f(1.0));
}

fn agx_tonemap(val: vec3f) -> vec3f {
  let inset = mat3x3f(
    vec3f(0.84247906, 0.04232824, 0.04237565),
    vec3f(0.07843360, 0.87846864, 0.07843360),
    vec3f(0.07922375, 0.07916613, 0.87914297),
  );
  let outset = mat3x3f(
    vec3f(1.19687900, -0.05289685, -0.05297163),
    vec3f(-0.09802088, 1.15190313, -0.09804345),
    vec3f(-0.09902974, -0.09896118, 1.15107367),
  );
  var c = max(inset * max(val, vec3f(0.0)), vec3f(1e-6));
  c = clamp((log2(c) + 12.47393) / (4.026069 + 12.47393), vec3f(0.0), vec3f(1.0));
  let x2 = c * c;
  let x4 = x2 * x2;
  c = 15.5 * x4 * x2 - 40.14 * x4 * c + 31.96 * x4 - 6.868 * x2 * c + 0.4298 * x2 + 0.1191 * c - 0.00232;
  return clamp(outset * c, vec3f(0.0), vec3f(1.0));
}

fn reinhard_tonemap(x: vec3f) -> vec3f {
  let c = max(x, vec3f(0.0));
  return c / (1.0 + c);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = textureDimensions(scene);
  let px = min(vec2u(in.uv * vec2f(dims)), dims - vec2u(1u));
  let s = textureLoad(scene, px, 0);
  var rgb = s.rgb;

  if (has_bloom && post.tone_params.y > 0.0) {
    rgb += textureSampleLevel(bloom_tex, lin_sampler, in.uv, 0.0).rgb * post.tone_params.y;
  }

  rgb *= post.tone_params.x;

  let tm = u32(post.tone_params.z + 0.5);
  if (tm == 1u) {
    rgb = neutral(rgb);
  } else if (tm == 2u) {
    rgb = aces_filmic(rgb);
  } else if (tm == 3u) {
    rgb = agx_tonemap(rgb);
  } else if (tm == 4u) {
    rgb = reinhard_tonemap(rgb);
  }

  let vig_intensity = post.vig_params.x;
  if (vig_intensity > 0.0) {
    let centered = (in.uv - vec2f(0.5)) * 2.0;
    let dist = length(centered);
    let smooth_v = max(post.vig_params.y, 0.01);
    let vig = 1.0 - smoothstep(1.0 - smooth_v, 1.45, dist) * vig_intensity;
    rgb *= vig;
  }

  let c = clamp(vec4f(rgb, s.a), vec4f(0.0), vec4f(1.0));
  return vec4f(select(c.rgb, srgb(c.rgb), encode_srgb), c.a);
}
""" + FullscreenPass.VertexShader);

    private static readonly GpuBlendComponent Over = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    private static readonly GpuBlendComponent Additive = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.One);

    private static readonly ConditionalWeakTable<GpuSession, IGpuSampler> SamplerBySession = new();

    private static IGpuSampler LinearSampler(GpuSession session) =>
        SamplerBySession.GetValue(session, static s => s.Device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.post.linear",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
        }));

    private static float TonemapIndex(TonemapOperator op) => op switch
    {
        TonemapOperator.PbrNeutral => 1f,
        TonemapOperator.Aces => 2f,
        TonemapOperator.Agx => 3f,
        TonemapOperator.Reinhard => 4f,
        _ => 0f,
    };

    public static IViewFeature Create(GpuSession session, IFrameInputs? frame = null) =>
        new DelegateViewFeature(
            FeatureId,
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                var upscaled = graph.TryPublished<GraphTexture>(PublishedResources.UpscaledColor);
                var scene = upscaled ?? graph.Published<GraphTexture>(PublishedResources.SceneColor);
                var format = view.Target.Format;
                var encodeSrgb = FullscreenPass.IsSrgbFormat(format) ? 0.0 : 1.0;
                var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
                var post = postDisabled ? null : frame?.PostProcess;

                if (post is null)
                {
                    var neutral = context.Options.TryGetValue("tonemap", out var tm) && tm is "pbrNeutral";
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = "composite",
                        Key = $"icicle.tonemap/{format}/{neutral}",
                        Shader = static () => BasicShader,
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = "fs",
                            Targets =
                            [
                                new GpuColorTargetState
                                {
                                    Format = format,
                                    Blend = new GpuBlendState { Color = Over, Alpha = Over },
                                },
                            ],
                            Constants = new Dictionary<string, double>(StringComparer.Ordinal)
                            {
                                ["encode_srgb"] = encodeSrgb,
                                ["pbr_neutral"] = neutral ? 1.0 : 0.0,
                            },
                        },
                        Color = [context.Target],
                        Viewport = view.Viewport,
                        Bindings = new Dictionary<uint, FullscreenBinding>
                        {
                            [0] = GraphAccess.Read(scene, GraphTextureUsage.Sampled),
                        },
                    });
                    return;
                }

                var sampler = LinearSampler(session);
                var vw = upscaled.HasValue ? (uint)view.Viewport.Width : (view.RenderSize?.Width ?? (uint)view.Viewport.Width);
                var vh = upscaled.HasValue ? (uint)view.Viewport.Height : (view.RenderSize?.Height ?? (uint)view.Viewport.Height);
                var wantBloom = post.BloomEnabled && post.BloomIntensity > 0f && vw >= 4u && vh >= 4u;
                var bloomOutput = scene;

                if (wantBloom)
                {
                    const int levels = 4;
                    var mips = new GraphTexture[levels];
                    var w = Math.Max(1u, vw / 2u);
                    var h = Math.Max(1u, vh / 2u);
                    for (var i = 0; i < levels; i++)
                    {
                        mips[i] = graph.CreateTexture($"icicle.bloom.mip{i}", new GraphTextureDescriptor
                        {
                            Format = GpuTextureFormat.Rgba16Float,
                            Size = [w, h],
                        });
                        w = Math.Max(1u, w / 2u);
                        h = Math.Max(1u, h / 2u);
                    }

                    float[] bloomFloats = [post.BloomThreshold, post.BloomKnee, 0f, 0f];
                    var prefilterParams = graph.UploadBuffer(
                        "icicle.bloom.params",
                        MemoryMarshal.AsBytes(bloomFloats.AsSpan()).ToArray());

                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = "bloom_prefilter",
                        Key = "icicle.bloom.prefilter",
                        Shader = static () => BloomPrefilterShader,
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = "fs",
                            Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float }],
                        },
                        Color = [mips[0]],
                        Bindings = new Dictionary<uint, FullscreenBinding>
                        {
                            [0] = GraphAccess.Read(prefilterParams, GraphBufferUsage.Uniform),
                            [1] = GraphAccess.Read(scene, GraphTextureUsage.Sampled),
                            [2] = FullscreenBinding.Of(sampler),
                        },
                    });

                    for (var i = 1; i < levels; i++)
                    {
                        FullscreenPass.Add(graph, session, new FullscreenPassSpec
                        {
                            Name = $"bloom_down_{i}",
                            Key = "icicle.bloom.downsample",
                            Shader = static () => BloomDownsampleShader,
                            Fragment = new FragmentStageState
                            {
                                EntryPoint = "fs",
                                Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float }],
                            },
                            Color = [mips[i]],
                            Bindings = new Dictionary<uint, FullscreenBinding>
                            {
                                [0] = GraphAccess.Read(mips[i - 1], GraphTextureUsage.Sampled),
                                [1] = FullscreenBinding.Of(sampler),
                            },
                        });
                    }

                    for (var i = levels - 1; i >= 1; i--)
                    {
                        FullscreenPass.Add(graph, session, new FullscreenPassSpec
                        {
                            Name = $"bloom_up_{i - 1}",
                            Key = "icicle.bloom.upsample",
                            Shader = static () => BloomUpsampleShader,
                            Fragment = new FragmentStageState
                            {
                                EntryPoint = "fs",
                                Targets =
                                [
                                    new GpuColorTargetState
                                    {
                                        Format = GpuTextureFormat.Rgba16Float,
                                        Blend = new GpuBlendState { Color = Additive, Alpha = Additive },
                                    },
                                ],
                            },
                            Color = [mips[i - 1]],
                            Bindings = new Dictionary<uint, FullscreenBinding>
                            {
                                [0] = GraphAccess.Read(mips[i], GraphTextureUsage.Sampled),
                                [1] = FullscreenBinding.Of(sampler),
                            },
                        });
                    }

                    bloomOutput = mips[0];
                }

                float[] postFloats =
                [
                    MathF.Pow(2f, post.Exposure),
                    wantBloom ? post.BloomIntensity : 0f,
                    TonemapIndex(post.Tonemap),
                    0f,
                    post.VignetteIntensity,
                    post.VignetteSmoothness,
                    0f,
                    0f,
                ];
                var postUniforms = graph.UploadBuffer(
                    "icicle.post.uniforms",
                    MemoryMarshal.AsBytes(postFloats.AsSpan()).ToArray());

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "composite",
                    Key = $"icicle.tonemap.post/{format}/{wantBloom}",
                    Shader = static () => PostCompositeShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = format,
                                Blend = new GpuBlendState { Color = Over, Alpha = Over },
                            },
                        ],
                        Constants = new Dictionary<string, double>(StringComparer.Ordinal)
                        {
                            ["encode_srgb"] = encodeSrgb,
                            ["has_bloom"] = wantBloom ? 1.0 : 0.0,
                        },
                    },
                    Color = [context.Target],
                    Viewport = view.Viewport,
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(postUniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(scene, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(bloomOutput, GraphTextureUsage.Sampled),
                        [3] = FullscreenBinding.Of(sampler),
                    },
                });
            });
}
