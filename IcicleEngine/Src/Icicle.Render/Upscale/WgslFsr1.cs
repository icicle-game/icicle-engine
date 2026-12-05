using System.Runtime.InteropServices;
using Icicle.Gpu;

namespace Icicle.Render.Upscale;

/// <summary>Pure WGSL RCAS sharpening compute pass shared by spatial and temporal upscalers.</summary>
public sealed class WgslRcas
{
    public const string RcasWgsl = """
struct RcasParams {
  display_size: vec2u,
  sharpness: f32,
  pad: f32,
}

@group(0) @binding(0) var<uniform> params: RcasParams;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var dst_tex: texture_storage_2d<rgba16float, write>;

fn tone(c: vec3f) -> vec3f {
  let x = max(c, vec3f(0.0));
  return x / (vec3f(1.0) + x);
}

fn untone(t: vec3f) -> vec3f {
  let clamped = clamp(t, vec3f(0.0), vec3f(0.9999));
  return clamped / (vec3f(1.0) - clamped);
}

fn luma(c: vec3f) -> f32 {
  return c.g * 0.5 + (c.r + c.b) * 0.25;
}

var<workgroup> rcas_tile: array<vec4f, 100>;

@compute @workgroup_size(8, 8)
fn rcas(
  @builtin(global_invocation_id) gid: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(workgroup_id) wgid: vec3u,
) {
  let dims = vec2i(params.display_size);
  let max_coord = dims - vec2i(1);
  let tile_origin = vec2i(wgid.xy * 8u) - vec2i(1);
  let flat_id = lid.y * 8u + lid.x;

  for (var idx = flat_id; idx < 100u; idx += 64u) {
    let tx = i32(idx % 10u);
    let ty = i32(idx / 10u);
    let sample_coord = clamp(tile_origin + vec2i(tx, ty), vec2i(0), max_coord);
    let raw = textureLoad(src_tex, sample_coord, 0);
    rcas_tile[idx] = vec4f(tone(raw.rgb), raw.a);
  }
  workgroupBarrier();

  if (gid.x >= params.display_size.x || gid.y >= params.display_size.y) { return; }

  let cx = lid.x + 1u;
  let cy = lid.y + 1u;
  let e_full = rcas_tile[cy * 10u + cx];
  let bt = rcas_tile[(cy - 1u) * 10u + cx].rgb;
  let dt = rcas_tile[cy * 10u + (cx - 1u)].rgb;
  let et = e_full.rgb;
  let ft = rcas_tile[cy * 10u + (cx + 1u)].rgb;
  let ht = rcas_tile[(cy + 1u) * 10u + cx].rgb;

  let bL = luma(bt); let dL = luma(dt); let eL = luma(et); let fL = luma(ft); let hL = luma(ht);
  let mn4 = min(min(bL, dL), min(fL, hL));
  let mx4 = max(max(bL, dL), max(fL, hL));

  let hit_min = min(mn4, eL) / max(4.0 * mx4, 1e-4);
  let hit_max = (1.0 - max(mx4, eL)) / max(4.0 - 4.0 * mn4, 1e-4);
  let lobe = max(-0.1875, -min(hit_min, hit_max)) * clamp(params.sharpness, 0.0, 1.0);
  let rcp_w = 1.0 / (4.0 * lobe + 1.0);

  let sharpened = untone((lobe * (bt + dt + ft + ht) + et) * rcp_w);
  textureStore(dst_tex, gid.xy, vec4f(max(sharpened, vec3f(0.0)), e_full.a));
}
""";

    public static readonly ShaderSource Shader = ShaderSource.RawShader("icicle.upscale.rcas", RcasWgsl, trusted: true);

    private readonly GpuSession _session;

    public WgslRcas(GpuSession session) => _session = session;

    public CachedPipeline<IGpuComputePipeline> GetPipeline() =>
        _session.Pipelines.Compute(
            $"icicle.upscale.rcas/{_session.Tier}",
            new ComputePipelineRequest(
                static () => Shader,
                new ComputePipelineState
                {
                    Label = "icicle.upscale.rcas",
                    Layout = null,
                    Compute = new ComputeStageState { EntryPoint = "rcas" },
                }));

    public void Encode(
        IGraphBuilder graph,
        GraphTexture input,
        GraphTexture output,
        (uint Width, uint Height) displaySize,
        float sharpness)
    {
        var pipeline = GetPipeline();
        var (dw, dh) = displaySize;
        var bytes = new byte[16];
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
        var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        u32[0] = dw;
        u32[1] = dh;
        f32[2] = sharpness;
        var uniform = graph.UploadBuffer("rcasParams", bytes);

        graph.ComputePass(
            "upscale.rcas",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(uniform, GraphBufferUsage.Uniform),
                    GraphAccess.Read(input, GraphTextureUsage.Sampled),
                ],
                Writes = [GraphAccess.Write(output, GraphTextureUsage.Storage)],
            },
            (pass, r) =>
            {
                var pipe = pipeline.Pipeline;
                if (pipe is null) return;
                pass.SetPipeline(pipe);
                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = pipe.GetBindGroupLayout(0),
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniform)),
                        GpuBindGroupEntry.FromTextureView(1, r.Texture(input).CreateView()),
                        GpuBindGroupEntry.FromTextureView(2, r.Texture(output).CreateView()),
                    ],
                })));
                pass.DispatchWorkgroups((dw + 7u) / 8u, (dh + 7u) / 8u);
            });
    }
}

/// <summary>Pure WGSL FSR 1 spatial upscaler (EASU edge-adaptive Lanczos2 + optional RCAS sharpening) with synchronous native-fallback dispatch.</summary>
public sealed class WgslFsr1
{
    public const string EasuWgsl = """
struct EasuParams {
  render_size: vec2f,
  display_size: vec2f,
  inv_render_size: vec2f,
  inv_display_size: vec2f,
}

@group(0) @binding(0) var<uniform> params: EasuParams;
@group(0) @binding(1) var src_tex: texture_2d<f32>;
@group(0) @binding(2) var dst_tex: texture_storage_2d<rgba16float, write>;

fn luma(c: vec3f) -> f32 {
  return c.g * 0.5 + (c.r + c.b) * 0.25;
}

fn load_src(p: vec2i, dims: vec2i) -> vec4f {
  return textureLoad(src_tex, clamp(p, vec2i(0), dims - vec2i(1)), 0);
}

fn easu_dir(
  dir: ptr<function, vec2f>,
  len: ptr<function, f32>,
  pp: vec2f,
  bi_s: bool,
  bi_t: bool,
  bi_u: bool,
  bi_v: bool,
  l_a: f32,
  l_b: f32,
  l_c: f32,
  l_d: f32,
  l_e: f32,
) {
  var w = 0.0;
  if (bi_s) { w = (1.0 - pp.x) * (1.0 - pp.y); }
  if (bi_t) { w = pp.x * (1.0 - pp.y); }
  if (bi_u) { w = (1.0 - pp.x) * pp.y; }
  if (bi_v) { w = pp.x * pp.y; }

  let dc = l_d - l_c;
  let cb = l_c - l_b;
  let len_x = max(abs(dc), abs(cb));
  let inv_len_x = select(0.0, 1.0 / len_x, len_x > 1e-6);
  let dir_x = l_d - l_b;
  (*dir).x += dir_x * w;
  var lx = saturate(abs(dir_x) * inv_len_x);
  lx *= lx;

  let ec = l_e - l_c;
  let ca = l_c - l_a;
  let len_y = max(abs(ec), abs(ca));
  let inv_len_y = select(0.0, 1.0 / len_y, len_y > 1e-6);
  let dir_y = l_e - l_a;
  (*dir).y += dir_y * w;
  var ly = saturate(abs(dir_y) * inv_len_y);
  ly *= ly;

  *len += (lx + ly) * 0.5 * w;
}

fn easu_tap(
  a_c: ptr<function, vec3f>,
  a_w: ptr<function, f32>,
  off: vec2f,
  dir: vec2f,
  len2: vec2f,
  lob: f32,
  clp: f32,
  c: vec3f,
) {
  let vx = off.x * dir.x + off.y * dir.y;
  let vy = -off.x * dir.y + off.y * dir.x;
  let sx = vx * len2.x;
  let sy = vy * len2.y;
  let d2 = min(sx * sx + sy * sy, clp);
  var w_b = 0.4 * d2 - 1.0;
  var w_a = lob * d2 - 1.0;
  w_b *= w_b;
  w_a *= w_a;
  let w = (1.5625 * w_b - 0.5625) * w_a;
  *a_c += c * w;
  *a_w += w;
}

@compute @workgroup_size(8, 8)
fn easu(@builtin(global_invocation_id) gid: vec3u) {
  let dst_dims = vec2u(u32(params.display_size.x), u32(params.display_size.y));
  if (gid.x >= dst_dims.x || gid.y >= dst_dims.y) { return; }

  let src_dims = vec2i(textureDimensions(src_tex));
  let pp = (vec2f(gid.xy) + 0.5) * params.inv_display_size * params.render_size - 0.5;
  let base = vec2i(floor(pp));
  let fp = pp - vec2f(base);

  let b = load_src(base + vec2i(0, -1), src_dims);
  let c = load_src(base + vec2i(1, -1), src_dims);
  let e = load_src(base + vec2i(-1, 0), src_dims);
  let f = load_src(base + vec2i(0, 0), src_dims);
  let g = load_src(base + vec2i(1, 0), src_dims);
  let h = load_src(base + vec2i(2, 0), src_dims);
  let i = load_src(base + vec2i(-1, 1), src_dims);
  let j = load_src(base + vec2i(0, 1), src_dims);
  let k = load_src(base + vec2i(1, 1), src_dims);
  let l = load_src(base + vec2i(2, 1), src_dims);
  let n = load_src(base + vec2i(0, 2), src_dims);
  let o = load_src(base + vec2i(1, 2), src_dims);

  let bL = luma(b.rgb); let cL = luma(c.rgb);
  let eL = luma(e.rgb); let fL = luma(f.rgb); let gL = luma(g.rgb); let hL = luma(h.rgb);
  let iL = luma(i.rgb); let jL = luma(j.rgb); let kL = luma(k.rgb); let lL = luma(l.rgb);
  let nL = luma(n.rgb); let oL = luma(o.rgb);

  var dir = vec2f(0.0);
  var len = 0.0;
  easu_dir(&dir, &len, fp, true, false, false, false, bL, eL, fL, gL, jL);
  easu_dir(&dir, &len, fp, false, true, false, false, cL, fL, gL, hL, kL);
  easu_dir(&dir, &len, fp, false, false, true, false, fL, iL, jL, kL, nL);
  easu_dir(&dir, &len, fp, false, false, false, true, gL, jL, kL, lL, oL);

  let dir2 = dot(dir, dir);
  let zro = dir2 < 1e-6;
  dir = select(dir * inverseSqrt(max(dir2, 1e-6)), vec2f(1.0, 0.0), zro);
  len = select(len * len, 0.0, zro);

  let stretch = 1.0 / max(abs(dir.x), abs(dir.y));
  let len2 = vec2f(1.0 + (stretch - 1.0) * len, 1.0 - 0.5 * len);
  let lob = 0.5 + (0.21 - 0.5) * len;
  let clp = 1.0 / lob;

  let min4 = min(min(f.rgb, g.rgb), min(j.rgb, k.rgb));
  let max4 = max(max(f.rgb, g.rgb), max(j.rgb, k.rgb));

  var a_c = vec3f(0.0);
  var a_w = 0.0;
  easu_tap(&a_c, &a_w, vec2f(0.0, -1.0) - fp, dir, len2, lob, clp, b.rgb);
  easu_tap(&a_c, &a_w, vec2f(1.0, -1.0) - fp, dir, len2, lob, clp, c.rgb);
  easu_tap(&a_c, &a_w, vec2f(-1.0, 0.0) - fp, dir, len2, lob, clp, e.rgb);
  easu_tap(&a_c, &a_w, vec2f(0.0, 0.0) - fp, dir, len2, lob, clp, f.rgb);
  easu_tap(&a_c, &a_w, vec2f(1.0, 0.0) - fp, dir, len2, lob, clp, g.rgb);
  easu_tap(&a_c, &a_w, vec2f(2.0, 0.0) - fp, dir, len2, lob, clp, h.rgb);
  easu_tap(&a_c, &a_w, vec2f(-1.0, 1.0) - fp, dir, len2, lob, clp, i.rgb);
  easu_tap(&a_c, &a_w, vec2f(0.0, 1.0) - fp, dir, len2, lob, clp, j.rgb);
  easu_tap(&a_c, &a_w, vec2f(1.0, 1.0) - fp, dir, len2, lob, clp, k.rgb);
  easu_tap(&a_c, &a_w, vec2f(2.0, 1.0) - fp, dir, len2, lob, clp, l.rgb);
  easu_tap(&a_c, &a_w, vec2f(0.0, 2.0) - fp, dir, len2, lob, clp, n.rgb);
  easu_tap(&a_c, &a_w, vec2f(1.0, 2.0) - fp, dir, len2, lob, clp, o.rgb);

  let rgb = clamp(a_c / max(a_w, 1e-5), min4, max4);
  let alpha = mix(mix(f.a, g.a, fp.x), mix(j.a, k.a, fp.x), fp.y);
  textureStore(dst_tex, gid.xy, vec4f(max(rgb, vec3f(0.0)), clamp(alpha, 0.0, 1.0)));
}
""";

    public static readonly ShaderSource Shader = ShaderSource.RawShader("icicle.upscale.easu", EasuWgsl, trusted: true);

    private readonly GpuSession _session;
    private readonly WgslRcas _rcas;
    private IGpuComputePipeline? _fallbackPipe;
    private IGpuBuffer? _fallbackUniform;

    public WgslFsr1(GpuSession session, WgslRcas? rcas = null)
    {
        _session = session;
        _rcas = rcas ?? new WgslRcas(session);
    }

    public CachedPipeline<IGpuComputePipeline> GetPipeline() =>
        _session.Pipelines.Compute(
            $"icicle.upscale.fsr1.easu/{_session.Tier}",
            new ComputePipelineRequest(
                static () => Shader,
                new ComputePipelineState
                {
                    Label = "icicle.upscale.fsr1.easu",
                    Layout = null,
                    Compute = new ComputeStageState { EntryPoint = "easu" },
                }));

    private static byte[] PackEasuParams((uint Width, uint Height) renderSize, (uint Width, uint Height) displaySize)
    {
        static float Inv(uint n) => 1f / Math.Max(1u, n);
        float[] floats =
        [
            renderSize.Width, renderSize.Height,
            displaySize.Width, displaySize.Height,
            Inv(renderSize.Width), Inv(renderSize.Height),
            Inv(displaySize.Width), Inv(displaySize.Height),
        ];
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    public void DispatchFallback(
        IGpuTexture input,
        IGpuTexture output,
        (uint Width, uint Height) renderSize,
        (uint Width, uint Height) displaySize)
    {
        var device = _session.Device;
        var pipe = GetPipeline().Pipeline;
        if (pipe is null)
        {
            _fallbackPipe ??= device.CreateComputePipeline(new GpuComputePipelineDescriptor
            {
                Label = "icicle.upscale.fsr1.easu.fallback",
                Layout = null,
                Compute = new GpuProgrammableStage
                {
                    Module = device.CreateShaderModule(new GpuShaderModuleDescriptor { Code = Shader.Code, Trusted = true }),
                    EntryPoint = "easu",
                },
            });
            pipe = _fallbackPipe;
        }
        var paramBytes = PackEasuParams(renderSize, displaySize);
        _fallbackUniform ??= _session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "icicle.upscale.fsr1.easu.fallbackParams",
            Size = (ulong)paramBytes.Length,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        device.Queue.WriteBuffer(_fallbackUniform, 0, paramBytes);
        using var encoder = device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "upscale.native.fallback" });
        using var bg = device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = pipe.GetBindGroupLayout(0),
            Entries =
            [
                GpuBindGroupEntry.FromBuffer(0, _fallbackUniform),
                GpuBindGroupEntry.FromTextureView(1, input.CreateView()),
                GpuBindGroupEntry.FromTextureView(2, output.CreateView()),
            ],
        });
        using (var pass = encoder.BeginComputePass())
        {
            pass.SetPipeline(pipe);
            pass.SetBindGroup(0, bg);
            pass.DispatchWorkgroups((displaySize.Width + 7u) / 8u, (displaySize.Height + 7u) / 8u);
            pass.End();
        }
        using var cmd = encoder.Finish();
        device.Queue.Submit([cmd]);
    }

    public GraphTexture Encode(
        IGraphBuilder graph,
        GraphTexture input,
        (uint Width, uint Height) renderSize,
        (uint Width, uint Height) displaySize,
        float sharpness)
    {
        var easuPipe = GetPipeline();
        var (dw, dh) = displaySize;
        var useRcas = sharpness > 1e-4f;
        var easuOut = graph.CreateTexture(
            useRcas ? "icicle.upscaleEasu" : PublishedResources.UpscaledColor,
            new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba16Float, Size = [dw, dh] });
        var uniform = graph.UploadBuffer("fsr1Params", PackEasuParams(renderSize, displaySize));

        graph.ComputePass(
            "upscale.fsr1.easu",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(uniform, GraphBufferUsage.Uniform),
                    GraphAccess.Read(input, GraphTextureUsage.Sampled),
                ],
                Writes = [GraphAccess.Write(easuOut, GraphTextureUsage.Storage)],
            },
            (pass, r) =>
            {
                var pipe = easuPipe.Pipeline;
                if (pipe is null) return;
                pass.SetPipeline(pipe);
                pass.SetBindGroup(0, r.TrackTransient(r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = pipe.GetBindGroupLayout(0),
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniform)),
                        GpuBindGroupEntry.FromTextureView(1, r.Texture(input).CreateView()),
                        GpuBindGroupEntry.FromTextureView(2, r.Texture(easuOut).CreateView()),
                    ],
                })));
                pass.DispatchWorkgroups((dw + 7u) / 8u, (dh + 7u) / 8u);
            });

        if (!useRcas) return easuOut;
        var sharpened = graph.CreateTexture(
            PublishedResources.UpscaledColor,
            new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba16Float, Size = [dw, dh] });
        _rcas.Encode(graph, easuOut, sharpened, displaySize, sharpness);
        return sharpened;
    }
}
