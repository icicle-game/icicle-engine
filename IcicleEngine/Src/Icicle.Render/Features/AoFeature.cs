using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.ssao</c>: cross-path post-opaque screen-space Ground-Truth Ambient Occlusion (GTAO) reading
/// Reversed-Z <c>icicle.sceneDepth</c> and view-space <c>icicle.sceneNormal</c>, running an edge-preserving
/// cross-bilateral filter, publishing <c>icicle.sceneAo</c> (<c>R8Unorm</c>), and applying luminance-protected
/// contact darkening to <c>icicle.sceneColor</c>. With <c>ssilEnabled</c> the same search also gathers the light of what stands
/// in the way, and every surface scatters it (<see cref="PublishedResources.SceneSurface"/>). Emits zero passes when both are off.
/// </summary>
public static class AoFeature
{
    public const string FeatureId = "icicle.ssao";

    private const string CommonWgsl = """
struct AoParams {
  inv_proj: mat4x4f,
  // x = radius (m), y = intensity, z = power, w = proj_scale_y (0.5 * proj[1][1] * height)
  params0: vec4f,
  // x = is_ortho (1 or 0), y = how far light is gathered from (m), z = its intensity, w = unused
  params1: vec4f,
}

fn view_pos_at(px: vec2i, dims: vec2f, inv_proj: mat4x4f, depth: f32) -> vec3f {
  let uv = (vec2f(px) + vec2f(0.5)) / dims;
  let ndc = vec2f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  let p = inv_proj * vec4f(ndc, depth, 1.0);
  return p.xyz / p.w;
}
""";

    private static readonly ShaderSource GtaoShader = ShaderSource.RawShader("icicle.ssao.gtao", SearchWgsl(light: false));
    private static readonly ShaderSource LightShader = ShaderSource.RawShader("icicle.ssil.gather", SearchWgsl(light: true));

    /// <summary>The horizon search. With <paramref name="light"/> it takes more steps, reaches farther, and puts out the light with the openness as alpha.</summary>
    private static string SearchWgsl(bool light)
    {
        string If(string wgsl) => light ? wgsl : "";
        return CommonWgsl + $$"""
@group(0) @binding(0) var<uniform> ao: AoParams;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;
{{If("@group(0) @binding(3) var scene_color: texture_2d<f32>;\n@group(0) @binding(4) var smooth_sampler: sampler;")}}

const nothing = {{(light ? "vec4f(0.0, 0.0, 0.0, 1.0)" : "vec4f(1.0, 0.0, 0.0, 1.0)")}};
const steps = {{(light ? 8 : 4)}}u;

fn integrate_arc(h: f32, gamma: f32, sin_gamma: f32, cos_gamma: f32) -> f32 {
  return 0.25 * (-cos(2.0 * h - gamma) + cos_gamma + 2.0 * h * sin_gamma);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2i(textureDimensions(scene_depth));
  let dims_f = vec2f(dims);
  let px = clamp(vec2i(in.position.xy), vec2i(0), dims - vec2i(1));

  let dc = textureLoad(scene_depth, px, 0);
  if (dc <= 0.0) { return nothing; }

  let n_raw = textureLoad(scene_normal, px, 0).xyz;
  if (dot(n_raw, n_raw) < 1e-6) { return nothing; }
  let n = normalize(n_raw);

  let p_center = view_pos_at(px, dims_f, ao.inv_proj, dc);
  let is_ortho = ao.params1.x > 0.5;
  let v = select(normalize(-p_center), vec3f(0.0, 0.0, 1.0), is_ortho);
  let depth_dist = max(-p_center.z, 0.05);
  let radius = max(ao.params0.x, 0.05);

  let px_per_meter = select(ao.params0.w / depth_dist, ao.params0.w, is_ortho);
  var screen_r = min(radius * px_per_meter, 64.0);
  {{If("screen_r = max(screen_r, min(ao.params1.y * px_per_meter, 256.0));")}}
  if (screen_r < 1.5) { return nothing; }

  let p_origin = p_center + n * clamp(depth_dist * 0.003, 0.001, 0.015);
  {{(light ? """
  // Any 8 by 8 pixels take 64 different directions and distances, evenly spread, and `icicle.ssil.smooth` takes their mean.
  let m = vec2u(px);
  let q = m.x ^ m.y;
  let turn = ((q & 1u) << 5u) | ((m.y & 1u) << 4u) | ((q & 2u) << 2u) | ((m.y & 2u) << 1u) | ((q & 4u) >> 1u) | ((m.y & 4u) >> 2u);
  let noise_rot = (f32(turn) + 0.5) / 64.0;
  let noise_step = fract(f32(turn) * 0.61803399 + 0.5);
""" : """
  let noise_rot = fract(52.9829189 * fract(0.06711056 * f32(px.x) + 0.00583715 * f32(px.y)));
  let noise_step = fract(0.7548776662 * f32(px.x) + 0.5698402910 * f32(px.y));
""")}}

  let falloff_start = radius * 0.2;
  let inv_falloff_span = 1.0 / max(radius * 0.8, 1e-4);
  let half_pi = 1.57079633;

  var vis_sum = 0.0;
  var weight_sum = 0.0;
  {{If("var light = vec3f(0.0);")}}

  for (var d = 0u; d < 4u; d += 1u) {
    let phi = (f32(d) + noise_rot) * (3.14159265 / 4.0);
    let omega = vec2f(cos(phi), sin(phi));
    let dir_view = vec3f(omega.x, -omega.y, 0.0);
    let plane_raw = cross(dir_view, v);
    if (dot(plane_raw, plane_raw) < 1e-6) { continue; }
    let plane_n = normalize(plane_raw);
    let slice_t = cross(v, plane_n);

    let proj_n = n - plane_n * dot(n, plane_n);
    let proj_n_len = length(proj_n);
    if (proj_n_len < 1e-4) { continue; }
    let proj_n_u = proj_n / proj_n_len;

    let cos_gamma = clamp(dot(proj_n_u, v), -1.0, 1.0);
    let gamma = select(-1.0, 1.0, dot(proj_n_u, slice_t) >= 0.0) * acos(cos_gamma);
    let sin_gamma = sin(gamma);

    for (var side = 0u; side < 2u; side += 1u) {
      let sign = 1.0 - 2.0 * f32(side);
      var max_cos = -1.0;
      {{If("""
      var lit_cos = -1.0;
      var open = integrate_arc(gamma + sign * half_pi, gamma, sin_gamma, cos_gamma);
""")}}
      for (var s = 0u; s < steps; s += 1u) {
        let step_frac = (f32(s) + 0.25 + 0.75 * noise_step) / f32(steps);
        let dist_px = max(1.0, step_frac * step_frac * {{If("step_frac * ")}}screen_r);
        let sp = px + vec2i(round(omega * dist_px)) * i32(sign);
        if (any(sp < vec2i(0)) || any(sp >= dims)) { break; }
        let sd = textureLoad(scene_depth, sp, 0);
        if (sd <= 0.0) { continue; }
        let diff = view_pos_at(sp, dims_f, ao.inv_proj, sd) - p_origin;
        let d2 = dot(diff, diff);
        if (d2 <= 1e-6) { continue; }
        let inv_d = inverseSqrt(d2);
        let dist = d2 * inv_d;
        let fall = saturate((dist - falloff_start) * inv_falloff_span);
        max_cos = max(max_cos, mix(dot(diff, v) * inv_d, -1.0, fall * fall));
        {{If("""
        // What rises above all before it fills the arc between them with its light, unless it shows its back.
        let rise = dot(diff, v) * inv_d;
        if (rise > lit_cos) {
          lit_cos = rise;
          let left = integrate_arc(clamp(sign * acos(clamp(rise, -1.0, 1.0)), gamma - half_pi, gamma + half_pi), gamma, sin_gamma, cos_gamma);
          if (dot(textureLoad(scene_normal, sp, 0).xyz, diff) < 0.0) {
            let near = 1.0 - smoothstep(0.5 * ao.params1.y, ao.params1.y, dist);
            // Far steps are far apart: a blurred picture keeps what is small and bright from showing up as single bright pixels.
            let color = textureSampleLevel(scene_color, smooth_sampler, (vec2f(sp) + 0.5) / dims_f, log2(max(dist_px / 8.0, 1.0))).rgb;
            light += proj_n_len * max(open - left, 0.0) * near * clamp(color, vec3f(0.0), vec3f(64.0));
          }
          open = left;
        }
""")}}
      }
      let h = clamp(sign * acos(clamp(max_cos, -1.0, 1.0)), gamma - half_pi, gamma + half_pi);
      vis_sum += proj_n_len * integrate_arc(h, gamma, sin_gamma, cos_gamma);
    }
    weight_sum += proj_n_len * (cos_gamma + gamma * sin_gamma);
  }

  if (weight_sum <= 1e-4) { return nothing; }
  let seen = saturate(vis_sum / weight_sum);
  return {{(light ? "vec4f(light / weight_sum, seen)" : "vec4f(seen, 0.0, 0.0, 1.0)")}};
}
""" + FullscreenPass.VertexShader;
    }

    /// <summary>The mean over the 8 by 8 pixels of the search's pattern, among those of the same surface, one axis at a time.</summary>
    private static readonly ShaderSource SmoothShader = ShaderSource.RawShader(
        "icicle.ssil.smooth",
        CommonWgsl + """
@group(0) @binding(0) var<uniform> ao: AoParams;
@group(0) @binding(1) var noisy: texture_2d<f32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;
@group(0) @binding(3) var scene_normal: texture_2d<f32>;

fn smoothed(px: vec2i, along: vec2i) -> vec4f {
  let dims = vec2i(textureDimensions(scene_depth));
  let dc = textureLoad(scene_depth, px, 0);
  if (dc <= 0.0) { return vec4f(0.0, 0.0, 0.0, 1.0); }
  let n = textureLoad(scene_normal, px, 0).xyz;
  let p = view_pos_at(px, vec2f(dims), ao.inv_proj, dc);
  let inv_sigma = 1.0 / max(0.01 * -p.z, 0.005);
  var sum = vec4f(0.0);
  var weights = 0.0;
  for (var i = -4; i <= 4; i += 1) {
    let sp = px + along * i;
    if (any(sp < vec2i(0)) || any(sp >= dims)) { continue; }
    let ds = textureLoad(scene_depth, sp, 0);
    if (ds <= 0.0) { continue; }
    let off_plane = abs(dot(n, view_pos_at(sp, vec2f(dims), ao.inv_proj, ds) - p));
    let w = select(1.0, 0.5, abs(i) == 4) * exp(-off_plane * inv_sigma) * pow(saturate(dot(n, textureLoad(scene_normal, sp, 0).xyz)), 8.0);
    sum += textureLoad(noisy, sp, 0) * w;
    weights += w;
  }
  return select(textureLoad(noisy, px, 0), sum / weights, weights > 1e-4);
}

@fragment fn across(in: Fullscreen) -> @location(0) vec4f { return smoothed(vec2i(in.position.xy), vec2i(1, 0)); }
@fragment fn down(in: Fullscreen) -> @location(0) vec4f { return smoothed(vec2i(in.position.xy), vec2i(0, 1)); }
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource ApplyShader = ShaderSource.RawShader(
        "icicle.ssao.apply",
        CommonWgsl + """
@group(0) @binding(0) var<uniform> ao: AoParams;
@group(0) @binding(1) var raw_ao: texture_2d<f32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;
@group(0) @binding(3) var scene_normal: texture_2d<f32>;
@group(0) @binding(4) var scene_color_src: texture_2d<f32>;
@group(0) @binding(5) var light: texture_2d<f32>;
@group(0) @binding(6) var scene_surface: texture_2d<u32>;

struct AoApplyOut {
  @location(0) color: vec4f,
  @location(1) ao: vec4f,
}

// The mean of the openness of the 3 by 3 pixels around one, among those of the same surface.
fn smooth_openness(px: vec2i) -> f32 {
  let dims = vec2i(textureDimensions(scene_depth));
  let dims_f = vec2f(dims);
  let nc_raw = textureLoad(scene_normal, px, 0).xyz;
  let nc = select(vec3f(0.0, 0.0, 1.0), normalize(nc_raw), dot(nc_raw, nc_raw) > 1e-6);
  let zc = max(-view_pos_at(px, dims_f, ao.inv_proj, textureLoad(scene_depth, px, 0)).z, 0.05);
  let inv_z_sigma = 1.0 / max(zc * 0.03, 0.02);

  var ao_sum = 0.0;
  var w_sum = 0.0;
  for (var dy = -1; dy <= 1; dy += 1) {
    let wy = select(1.0, 2.0, dy == 0);
    for (var dx = -1; dx <= 1; dx += 1) {
      let sp = clamp(px + vec2i(dx, dy), vec2i(0), dims - vec2i(1));
      let ds = textureLoad(scene_depth, sp, 0);
      if (ds <= 0.0) { continue; }
      let zs = max(-view_pos_at(sp, dims_f, ao.inv_proj, ds).z, 0.05);
      let ns_raw = textureLoad(scene_normal, sp, 0).xyz;
      let ns = select(nc, normalize(ns_raw), dot(ns_raw, ns_raw) > 1e-6);

      let w_sp = wy * select(1.0, 2.0, dx == 0);
      let w_depth = exp(-abs(zs - zc) * inv_z_sigma);
      let w_norm = pow(max(dot(nc, ns), 0.0), 8.0);
      let w = w_sp * w_depth * w_norm;
      ao_sum += textureLoad(raw_ao, sp, 0).r * w;
      w_sum += w;
    }
  }
  return select(textureLoad(raw_ao, px, 0).r, ao_sum / w_sum, w_sum > 1e-4);
}

fn occlude(src: vec4f, openness: f32) -> AoApplyOut {
  let ao_shaped = pow(saturate(openness), max(ao.params0.z, 0.25));
  let ao_final = saturate(1.0 - (1.0 - ao_shaped) * max(ao.params0.y, 0.0));

  // Protect bright HDR emissive strips and intense specular highlights from unnatural AO darkening.
  let luma = dot(max(src.rgb, vec3f(0.0)), vec3f(0.2126, 0.7152, 0.0722));
  let protect = saturate((luma - 1.2) / 3.0) * 0.85;
  let ao_mul = mix(ao_final, 1.0, protect);

  return AoApplyOut(vec4f(src.rgb * ao_mul, src.a), vec4f(ao_final, 0.0, 0.0, 1.0));
}

@fragment fn fs(in: Fullscreen) -> AoApplyOut {
  let px = vec2i(in.position.xy);
  let src = textureLoad(scene_color_src, px, 0);
  if (textureLoad(scene_depth, px, 0) <= 0.0) { return AoApplyOut(src, vec4f(1.0, 0.0, 0.0, 1.0)); }
  return occlude(src, smooth_openness(px));
}

@fragment fn fs_light(in: Fullscreen) -> AoApplyOut {
  let px = vec2i(in.position.xy);
  let gathered = textureLoad(light, px, 0);
  var out = occlude(textureLoad(scene_color_src, px, 0), gathered.a);
  let scattered = unpack4x8unorm(textureLoad(scene_surface, px, 0).w).rgb;
  out.color += vec4f(scattered * gathered.rgb * ao.params1.z, 0.0);
  return out;
}
""" + FullscreenPass.VertexShader);

    /// <summary>Whether a View shows screen-space indirect light, for which its opaque pass records the surfaces it shades.</summary>
    public static bool GathersLight(CameraView view, PostProcessSettings? post, ViewMode mode) =>
        post is { SsilEnabled: true, SsilIntensity: > 0f } &&
        mode is ViewMode.Lit or ViewMode.LitWireframe &&
        view.Path.Features.Contains(FeatureId);

    public static IViewFeature Create(GpuSession session, IFrameInputs frame, Func<string, ViewMode>? modeOf = null) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.wireframe", "icicle.outline", "icicle.visResolve", "icicle.visOutline"],
            before: ["icicle.sky", "icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
            publishes: [PublishedResources.SceneAo],
            setup: (graph, context) =>
            {
                var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
                var post = postDisabled ? null : frame.PostProcess;
                if (post is not { AoEnabled: true } and not { SsilEnabled: true }) return;

                var view = CameraView.FromContext(context);
                if (modeOf is not null)
                {
                    var mode = modeOf(view.Id);
                    if (mode is not (ViewMode.Lit or ViewMode.Lighting or ViewMode.LitWireframe or ViewMode.GiProbes))
                        return;
                }

                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                var normal = graph.TryPublished<GraphTexture>(PublishedResources.SceneNormal);
                if (color is null || depth is null || normal is null) return;
                var surface = GathersLight(view, post, modeOf?.Invoke(view.Id) ?? ViewMode.Lit)
                    ? graph.TryPublished<GraphTexture>(PublishedResources.SceneSurface)
                    : null;
                if (!post.AoEnabled && surface is null) return;

                var (w, h) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                if (w == 0u || h == 0u) return;

                var proj = view.JitteredProjection ?? view.Projection;
                var invProj = proj.Length == 16 ? ViewMath.Invert(proj) : ViewMath.Identity4x4;
                var projScaleY = proj.Length == 16 ? MathF.Abs(proj[5]) * 0.5f * h : 0.5f * h;

                Span<float> data = stackalloc float[24];
                invProj.CopyTo(data);
                data[16] = post.AoRadius;
                data[17] = post.AoEnabled ? post.AoIntensity : 0f;
                data[18] = post.AoPower;
                data[19] = projScaleY;
                data[20] = view.IsOrthographic ? 1f : 0f;
                data[21] = post.SsilRadius;
                data[22] = post.SsilIntensity;
                var uniforms = graph.UploadBuffer<float>("icicle.ssao.uniforms", data);

                var sceneAo = graph.CreateTexture(PublishedResources.SceneAo, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.R8Unorm,
                    Size = [w, h],
                });
                var colorCopy = graph.CreateTexture("icicle.ssao.colorSrc", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [w, h],
                    MipLevelCount = surface is null ? 1u : BlurLevels.CountOf(w, h, 6u),
                });

                graph.CopyPass(
                    "ssao_copy_color",
                    new PassDeclaration
                    {
                        Reads = [GraphAccess.Read(color.Value, GraphTextureUsage.CopySrc)],
                        Writes = [GraphAccess.Write(colorCopy, GraphTextureUsage.CopyDst)],
                    },
                    (encoder, res) =>
                    {
                        var srcTex = res.Texture(color.Value);
                        var dstTex = res.Texture(colorCopy);
                        encoder.CopyTextureToTexture(
                            new GpuTexelCopyTextureInfo { Texture = srcTex },
                            new GpuTexelCopyTextureInfo { Texture = dstTex },
                            new GpuExtent3D(srcTex.Width, srcTex.Height, 1));
                    });

                var search = new Dictionary<uint, PassBinding>
                {
                    [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                    [1] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                    [2] = GraphAccess.Read(normal.Value, GraphTextureUsage.Sampled),
                };
                var apply = new Dictionary<uint, PassBinding>
                {
                    [0] = search[0],
                    [4] = GraphAccess.Read(colorCopy, GraphTextureUsage.Sampled),
                };
                if (surface is not { } surfaces)
                {
                    var rawAo = graph.CreateTexture("icicle.ssao.raw", new GraphTextureDescriptor
                    {
                        Format = GpuTextureFormat.R8Unorm,
                        Size = [w, h],
                    });
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = "ssao_gtao",
                        Key = "icicle.ssao.gtao",
                        Shader = static () => GtaoShader,
                        Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm }] },
                        Color = [rawAo],
                        Bindings = search,
                    });
                    apply[1] = GraphAccess.Read(rawAo, GraphTextureUsage.Sampled);
                    apply[2] = search[1];
                    apply[3] = search[2];
                }
                else
                {
                    GraphTexture Light(string name) =>
                        graph.CreateTexture($"icicle.ssil.{name}", new GraphTextureDescriptor { Format = GpuTextureFormat.Rgba16Float, Size = [w, h] });
                    var gathered = Light("gathered");
                    BlurLevels.Add(graph, session, "ssil_blur", colorCopy);
                    search[3] = GraphAccess.Read(colorCopy, GraphTextureUsage.Sampled);
                    search[4] = PassBinding.Of(BlurLevels.Sampler(session));
                    FullscreenPass.Add(graph, session, new FullscreenPassSpec
                    {
                        Name = "ssil_gather",
                        Key = "icicle.ssil.gather",
                        Shader = static () => LightShader,
                        Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float }] },
                        Color = [gathered],
                        Bindings = search,
                    });
                    GraphTexture Smooth(string entry, GraphTexture noisy)
                    {
                        var smooth = Light(entry);
                        FullscreenPass.Add(graph, session, new FullscreenPassSpec
                        {
                            Name = $"ssil_smooth_{entry}",
                            Key = $"icicle.ssil.smooth.{entry}",
                            Shader = static () => SmoothShader,
                            Fragment = new FragmentStageState { EntryPoint = entry, Targets = [new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float }] },
                            Color = [smooth],
                            Bindings = new Dictionary<uint, PassBinding>
                            {
                                [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                                [1] = GraphAccess.Read(noisy, GraphTextureUsage.Sampled),
                                [2] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                                [3] = GraphAccess.Read(normal.Value, GraphTextureUsage.Sampled),
                            },
                        });
                        return smooth;
                    }
                    apply[5] = GraphAccess.Read(Smooth("down", Smooth("across", gathered)), GraphTextureUsage.Sampled);
                    apply[6] = GraphAccess.Read(surfaces, GraphTextureUsage.Sampled);
                }

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "ssao_apply",
                    Key = surface is null ? "icicle.ssao.apply" : "icicle.ssil.apply",
                    Shader = static () => ApplyShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = surface is null ? "fs" : "fs_light",
                        Targets =
                        [
                            new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float },
                            new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm },
                        ],
                    },
                    Color = [color.Value, sceneAo],
                    Bindings = apply,
                });

                graph.Publish(PublishedResources.SceneAo, sceneAo);
            });
}
