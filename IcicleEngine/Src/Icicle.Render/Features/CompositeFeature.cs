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

    private static readonly ShaderSource AutoExposureHistogramShader = ShaderSource.RawShader(
        "icicle.autoExposure.histogram",
        """
struct AutoExposureParams {
  ev_params: vec4f,    // x=min_ev, y=inv_ev_range, z=speed_up, w=speed_down
  adapt_params: vec4f, // x=dt, y=manual_mul, z=mode(0=snap,1=adapt,2=freeze), w=ev_range
}
@group(0) @binding(0) var<uniform> params: AutoExposureParams;
@group(0) @binding(1) var scene: texture_2d<f32>;
@group(0) @binding(2) var<storage, read_write> histogram: array<atomic<u32>>;

var<workgroup> local_hist: array<atomic<u32>, 64>;

@compute @workgroup_size(16, 16)
fn cs(
  @builtin(global_invocation_id) gid: vec3u,
  @builtin(local_invocation_index) lidx: u32,
) {
  if (lidx < 64u) {
    atomicStore(&local_hist[lidx], 0u);
  }
  workgroupBarrier();

  let dims = textureDimensions(scene);
  if (gid.x < dims.x && gid.y < dims.y) {
    let rgb = max(textureLoad(scene, gid.xy, 0).rgb, vec3f(0.0));
    let lum = dot(rgb, vec3f(0.2126, 0.7152, 0.0722));
    let uv = (vec2f(gid.xy) + 0.5) / vec2f(dims);
    let d = (uv - vec2f(0.5)) * 2.0;
    let weight = u32(round(mix(1.0, 4.0, exp(-dot(d, d) * 1.5))));
    var bin = 0u;
    if (lum > 1e-5 && lum <= 65504.0) {
      let t = saturate((log2(lum) - params.ev_params.x) * params.ev_params.y);
      bin = 1u + min(u32(t * 62.0 + 0.5), 62u);
    }
    atomicAdd(&local_hist[bin], weight);
  }
  workgroupBarrier();

  if (lidx < 64u) {
    let c = atomicLoad(&local_hist[lidx]);
    if (c > 0u) {
      atomicAdd(&histogram[lidx], c);
    }
  }
}
""");

    private static readonly ShaderSource AutoExposureAdaptShader = ShaderSource.RawShader(
        "icicle.autoExposure.adapt",
        """
struct AutoExposureParams {
  ev_params: vec4f,    // x=min_ev, y=inv_ev_range, z=speed_up, w=speed_down
  adapt_params: vec4f, // x=dt, y=manual_mul, z=mode(0=snap,1=adapt,2=freeze), w=ev_range
}
@group(0) @binding(0) var<uniform> params: AutoExposureParams;
@group(0) @binding(1) var<storage, read> histogram: array<u32>;
@group(0) @binding(2) var<storage, read> prev_exposure: vec4f;
@group(0) @binding(3) var<storage, read_write> curr_exposure: vec4f;

var<workgroup> counts: array<u32, 64>;

@compute @workgroup_size(64)
fn cs(@builtin(local_invocation_index) lidx: u32) {
  counts[lidx] = select(0u, histogram[lidx], lidx > 0u);
  workgroupBarrier();
  if (lidx != 0u) { return; }

  let prev = prev_exposure;
  let mode = u32(params.adapt_params.z + 0.5);
  let min_ev = params.ev_params.x;
  let ev_range = params.adapt_params.w;
  let max_ev = min_ev + ev_range;
  let manual_mul = params.adapt_params.y;

  if (mode == 2u && prev.w > 0.5) {
    let adapted = max(prev.x, 1e-5);
    let mul = (0.18 / adapted) * manual_mul;
    curr_exposure = vec4f(adapted, mul, prev.z, 1.0);
    return;
  }

  var total = 0u;
  for (var b = 1u; b < 64u; b += 1u) {
    total += counts[b];
  }

  var target_lum = clamp(0.18, exp2(min_ev), exp2(max_ev));
  if (total > 0u) {
    let low_cut = f32(total) * 0.10;
    let high_cut = f32(total) * 0.95;
    var cum = 0.0;
    var weighted_ev = 0.0;
    var kept_sum = 0.0;
    for (var b = 1u; b < 64u; b += 1u) {
      let cnt = f32(counts[b]);
      let seg_lo = max(cum, low_cut);
      let seg_hi = min(cum + cnt, high_cut);
      let kept = max(seg_hi - seg_lo, 0.0);
      if (kept > 0.0) {
        let bin_ev = min_ev + (f32(b - 1u) / 62.0) * ev_range;
        weighted_ev += bin_ev * kept;
        kept_sum += kept;
      }
      cum += cnt;
    }
    if (kept_sum > 1e-4) {
      let mean_ev = clamp(weighted_ev / kept_sum, min_ev, max_ev);
      target_lum = exp2(mean_ev);
    }
  }

  var adapted = target_lum;
  if (mode == 1u && prev.w > 0.5) {
    let prev_log = log2(max(prev.x, 1e-5));
    let target_log = log2(max(target_lum, 1e-5));
    let speed = select(params.ev_params.w, params.ev_params.z, target_log > prev_log);
    let alpha = 1.0 - exp(-params.adapt_params.x * max(speed, 0.0));
    adapted = exp2(prev_log + (target_log - prev_log) * alpha);
  }
  let mul = (0.18 / max(adapted, 1e-5)) * manual_mul;
  curr_exposure = vec4f(adapted, mul, target_lum, 1.0);
}
""");

    private static readonly ShaderSource BloomPrefilterShader = ShaderSource.RawShader(
        "icicle.bloom.prefilter",
        """
struct BloomParams {
  threshold: f32,
  knee: f32,
  fallback_exposure: f32,
  _pad1: f32,
}
@group(0) @binding(0) var<uniform> params: BloomParams;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var lin_sampler: sampler;
@group(0) @binding(3) var<uniform> exposure: vec4f;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let texel = 1.0 / vec2f(textureDimensions(src_tex));
  var c = (
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5, -0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f(-0.5,  0.5) * texel, 0.0).rgb +
    textureSampleLevel(src_tex, lin_sampler, in.uv + vec2f( 0.5,  0.5) * texel, 0.0).rgb
  ) * 0.25;
  let exp_mul = select(params.fallback_exposure, exposure.y, exposure.w > 0.5);
  c = min(max(c, vec3f(0.0)), vec3f(65504.0)) * exp_mul;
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
@group(0) @binding(4) var<uniform> exposure: vec4f;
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
  let exp_mul = select(post.tone_params.x, exposure.y, exposure.w > 0.5);
  var rgb = s.rgb * exp_mul;

  if (has_bloom && post.tone_params.y > 0.0) {
    rgb += textureSampleLevel(bloom_tex, lin_sampler, in.uv, 0.0).rgb * post.tone_params.y;
  }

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

    private sealed class ManualExposureBuffer(GpuSession session) : IDisposable
    {
        public IGpuBuffer Buffer { get; } = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.exposure.manual",
            Size = 16,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        private float _lastMul = float.NaN;

        public void WriteIfChanged(GpuSession session, float exposureMul)
        {
            if (_lastMul == exposureMul) return;
            _lastMul = exposureMul;
            Span<float> data = stackalloc float[4] { 0.18f, exposureMul, 0.18f, 1.0f };
            session.Device.Queue.WriteBuffer(Buffer, 0, MemoryMarshal.AsBytes(data));
        }

        public void Dispose()
        {
            Buffer.Destroy();
            Buffer.Dispose();
        }
    }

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
                var manualExposureMul = MathF.Pow(2f, post.Exposure);
                GraphBuffer exposureBuf;

                if (post.AutoExposure && vw > 0u && vh > 0u)
                {
                    var minEv = MathF.Min(post.AutoExposureMinEv, post.AutoExposureMaxEv);
                    var maxEv = MathF.Max(post.AutoExposureMaxEv, minEv + 0.01f);
                    var evRange = maxEv - minEv;
                    var dt = MathF.Max(frame?.DeltaTime ?? 0f, 0f);
                    var expHist = graph.History("icicle.autoExposure", new GraphBufferDescriptor(16));
                    var mode = !graph.Advances && expHist.HasState
                        ? 2f
                        : (!expHist.HasState || dt <= 0f ? 0f : 1f);

                    Span<float> aeFloats = stackalloc float[8]
                    {
                        minEv,
                        1f / evRange,
                        post.AutoExposureSpeedUp,
                        post.AutoExposureSpeedDown,
                        dt,
                        manualExposureMul,
                        mode,
                        evRange,
                    };
                    var aeParams = graph.UploadBuffer<float>("icicle.autoExposure.params", aeFloats);
                    var histBuf = graph.CreateBuffer("icicle.autoExposure.hist", new GraphBufferDescriptor(256));

                    graph.CopyPass(
                        "auto_exposure_clear",
                        new PassDeclaration { Writes = [GraphAccess.Write(histBuf, GraphBufferUsage.CopyDst)] },
                        (enc, r) => enc.ClearBuffer(r.Buffer(histBuf)));

                    var histPipe = session.Pipelines.Compute(
                        "icicle.autoExposure.histogram",
                        new ComputePipelineRequest(
                            static () => AutoExposureHistogramShader,
                            new ComputePipelineState
                            {
                                Label = "icicle.autoExposure.histogram",
                                Layout = null,
                                Compute = new ComputeStageState { EntryPoint = "cs" },
                            }));

                    var gx = (vw + 15u) / 16u;
                    var gy = (vh + 15u) / 16u;
                    graph.ComputePass(
                        "auto_exposure_histogram",
                        new PassDeclaration
                        {
                            Reads =
                            [
                                GraphAccess.Read(aeParams, GraphBufferUsage.Uniform),
                                GraphAccess.Read(scene, GraphTextureUsage.Sampled),
                            ],
                            Writes = [GraphAccess.Write(histBuf, GraphBufferUsage.Storage)],
                        },
                        (pass, r) =>
                        {
                            var pipeline = histPipe.Pipeline;
                            if (pipeline is null) return;
                            pass.SetPipeline(pipeline);
                            var bg = r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                            {
                                Layout = pipeline.GetBindGroupLayout(0),
                                Entries =
                                [
                                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(aeParams)),
                                    GpuBindGroupEntry.FromTextureView(1, r.Texture(scene).CreateView()),
                                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(histBuf)),
                                ],
                            }));
                            pass.SetBindGroup(0, bg);
                            pass.DispatchWorkgroups(gx, gy, 1u);
                        });

                    var adaptPipe = session.Pipelines.Compute(
                        "icicle.autoExposure.adapt",
                        new ComputePipelineRequest(
                            static () => AutoExposureAdaptShader,
                            new ComputePipelineState
                            {
                                Label = "icicle.autoExposure.adapt",
                                Layout = null,
                                Compute = new ComputeStageState { EntryPoint = "cs" },
                            }));

                    graph.ComputePass(
                        "auto_exposure_adapt",
                        new PassDeclaration
                        {
                            Reads =
                            [
                                GraphAccess.Read(aeParams, GraphBufferUsage.Uniform),
                                GraphAccess.Read(histBuf, GraphBufferUsage.Storage),
                                GraphAccess.Read(expHist.Previous, GraphBufferUsage.Storage),
                            ],
                            Writes = [GraphAccess.Write(expHist.Current, GraphBufferUsage.Storage)],
                        },
                        (pass, r) =>
                        {
                            var pipeline = adaptPipe.Pipeline;
                            if (pipeline is null) return;
                            pass.SetPipeline(pipeline);
                            var bg = r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                            {
                                Layout = pipeline.GetBindGroupLayout(0),
                                Entries =
                                [
                                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(aeParams)),
                                    GpuBindGroupEntry.FromBuffer(1, r.Buffer(histBuf)),
                                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(expHist.Previous)),
                                    GpuBindGroupEntry.FromBuffer(3, r.Buffer(expHist.Current)),
                                ],
                            }));
                            pass.SetBindGroup(0, bg);
                            pass.DispatchWorkgroups(1u, 1u, 1u);
                        });

                    exposureBuf = expHist.Current;
                }
                else
                {
                    var manualSlot = graph.PerView("icicle.exposure.manual", () => new ManualExposureBuffer(session));
                    manualSlot.WriteIfChanged(session, manualExposureMul);
                    exposureBuf = graph.ImportBuffer("icicle.exposure", manualSlot.Buffer);
                }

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

                    Span<float> bloomFloats = stackalloc float[4] { post.BloomThreshold, post.BloomKnee, manualExposureMul, 0f };
                    var prefilterParams = graph.UploadBuffer<float>("icicle.bloom.params", bloomFloats);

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
                            [3] = GraphAccess.Read(exposureBuf, GraphBufferUsage.Uniform),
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

                Span<float> postFloats = stackalloc float[8]
                {
                    manualExposureMul,
                    wantBloom ? post.BloomIntensity : 0f,
                    TonemapIndex(post.Tonemap),
                    0f,
                    post.VignetteIntensity,
                    post.VignetteSmoothness,
                    0f,
                    0f,
                };
                var postUniforms = graph.UploadBuffer<float>("icicle.post.uniforms", postFloats);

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
                        [4] = GraphAccess.Read(exposureBuf, GraphBufferUsage.Uniform),
                    },
                });
            });
}
