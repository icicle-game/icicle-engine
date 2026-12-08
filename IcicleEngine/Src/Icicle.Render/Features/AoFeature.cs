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
/// contact darkening to <c>icicle.sceneColor</c>. Emits zero passes when <c>aoEnabled == 0</c>.
/// </summary>
public static class AoFeature
{
    public const string FeatureId = "icicle.ssao";

    private const string CommonWgsl = """
struct AoParams {
  inv_proj: mat4x4f,
  // x = radius (m), y = intensity, z = power, w = proj_scale_y (0.5 * proj[1][1] * height)
  params0: vec4f,
  // x = is_ortho (1 or 0), yzw = unused
  params1: vec4f,
}

fn view_pos_at(px: vec2i, dims: vec2f, inv_proj: mat4x4f, depth: f32) -> vec3f {
  let uv = (vec2f(px) + vec2f(0.5)) / dims;
  let ndc = vec2f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0);
  let p = inv_proj * vec4f(ndc, depth, 1.0);
  return p.xyz / p.w;
}
""";

    private static readonly ShaderSource GtaoShader = ShaderSource.RawShader(
        "icicle.ssao.gtao",
        CommonWgsl + """
@group(0) @binding(0) var<uniform> ao: AoParams;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_normal: texture_2d<f32>;

fn integrate_arc(h: f32, gamma: f32, sin_gamma: f32, cos_gamma: f32) -> f32 {
  return 0.25 * (-cos(2.0 * h - gamma) + cos_gamma + 2.0 * h * sin_gamma);
}

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2i(textureDimensions(scene_depth));
  let dims_f = vec2f(dims);
  let px = clamp(vec2i(in.position.xy), vec2i(0), dims - vec2i(1));

  let dc = textureLoad(scene_depth, px, 0);
  if (dc <= 0.0) { return vec4f(1.0, 0.0, 0.0, 1.0); }

  let n_raw = textureLoad(scene_normal, px, 0).xyz;
  if (dot(n_raw, n_raw) < 1e-6) { return vec4f(1.0, 0.0, 0.0, 1.0); }
  let n = normalize(n_raw);

  let p_center = view_pos_at(px, dims_f, ao.inv_proj, dc);
  let is_ortho = ao.params1.x > 0.5;
  let v = select(normalize(-p_center), vec3f(0.0, 0.0, 1.0), is_ortho);
  let depth_dist = max(-p_center.z, 0.05);
  let radius = max(ao.params0.x, 0.05);

  let screen_r_raw = select(radius * ao.params0.w / depth_dist, radius * ao.params0.w, is_ortho);
  if (screen_r_raw < 1.5) { return vec4f(1.0, 0.0, 0.0, 1.0); }
  let screen_r = min(screen_r_raw, 64.0);

  let p_origin = p_center + n * clamp(depth_dist * 0.003, 0.001, 0.015);
  let noise_rot = fract(52.9829189 * fract(0.06711056 * f32(px.x) + 0.00583715 * f32(px.y)));
  let noise_step = fract(0.7548776662 * f32(px.x) + 0.5698402910 * f32(px.y));

  let falloff_start = radius * 0.2;
  let inv_falloff_span = 1.0 / max(radius * 0.8, 1e-4);
  let half_pi = 1.57079633;

  var vis_sum = 0.0;
  var weight_sum = 0.0;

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

    var max_cos1 = -1.0;
    var max_cos2 = -1.0;

    for (var s = 0u; s < 4u; s += 1u) {
      let step_frac = (f32(s) + 0.25 + 0.75 * noise_step) / 4.0;
      let dist_px = max(1.0, step_frac * step_frac * screen_r);
      let offset = vec2i(round(omega * dist_px));

      let sp1 = px + offset;
      if (all(sp1 >= vec2i(0)) && all(sp1 < dims)) {
        let sd1 = textureLoad(scene_depth, sp1, 0);
        if (sd1 > 0.0) {
          let diff = view_pos_at(sp1, dims_f, ao.inv_proj, sd1) - p_origin;
          let d2 = dot(diff, diff);
          if (d2 > 1e-6) {
            let inv_d = inverseSqrt(d2);
            let dist = d2 * inv_d;
            let fall = saturate((dist - falloff_start) * inv_falloff_span);
            let h_cos = mix(dot(diff, v) * inv_d, -1.0, fall * fall);
            max_cos1 = max(max_cos1, h_cos);
          }
        }
      }

      let sp2 = px - offset;
      if (all(sp2 >= vec2i(0)) && all(sp2 < dims)) {
        let sd2 = textureLoad(scene_depth, sp2, 0);
        if (sd2 > 0.0) {
          let diff = view_pos_at(sp2, dims_f, ao.inv_proj, sd2) - p_origin;
          let d2 = dot(diff, diff);
          if (d2 > 1e-6) {
            let inv_d = inverseSqrt(d2);
            let dist = d2 * inv_d;
            let fall = saturate((dist - falloff_start) * inv_falloff_span);
            let h_cos = mix(dot(diff, v) * inv_d, -1.0, fall * fall);
            max_cos2 = max(max_cos2, h_cos);
          }
        }
      }
    }

    let h1 = clamp(acos(clamp(max_cos1, -1.0, 1.0)), gamma - half_pi, gamma + half_pi);
    let h2 = clamp(-acos(clamp(max_cos2, -1.0, 1.0)), gamma - half_pi, gamma + half_pi);
    let vis = integrate_arc(h1, gamma, sin_gamma, cos_gamma) + integrate_arc(h2, gamma, sin_gamma, cos_gamma);
    let max_vis = cos_gamma + gamma * sin_gamma;
    vis_sum += proj_n_len * vis;
    weight_sum += proj_n_len * max_vis;
  }

  let raw_ao = select(1.0, saturate(vis_sum / max(weight_sum, 1e-4)), weight_sum > 1e-4);
  return vec4f(raw_ao, 0.0, 0.0, 1.0);
}
""" + FullscreenPass.VertexShader);

    private static readonly ShaderSource ApplyShader = ShaderSource.RawShader(
        "icicle.ssao.apply",
        CommonWgsl + """
@group(0) @binding(0) var<uniform> ao: AoParams;
@group(0) @binding(1) var raw_ao: texture_2d<f32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;
@group(0) @binding(3) var scene_normal: texture_2d<f32>;
@group(0) @binding(4) var scene_color_src: texture_2d<f32>;

struct AoApplyOut {
  @location(0) color: vec4f,
  @location(1) ao: vec4f,
}

@fragment fn fs(in: Fullscreen) -> AoApplyOut {
  let dims = vec2i(textureDimensions(scene_depth));
  let dims_f = vec2f(dims);
  let px = clamp(vec2i(in.position.xy), vec2i(0), dims - vec2i(1));
  let src = textureLoad(scene_color_src, px, 0);

  let dc = textureLoad(scene_depth, px, 0);
  if (dc <= 0.0) {
    return AoApplyOut(src, vec4f(1.0, 0.0, 0.0, 1.0));
  }

  let nc_raw = textureLoad(scene_normal, px, 0).xyz;
  let nc = select(vec3f(0.0, 0.0, 1.0), normalize(nc_raw), dot(nc_raw, nc_raw) > 1e-6);
  let zc = max(-view_pos_at(px, dims_f, ao.inv_proj, dc).z, 0.05);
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

  let blurred = select(textureLoad(raw_ao, px, 0).r, ao_sum / w_sum, w_sum > 1e-4);
  let ao_shaped = pow(saturate(blurred), max(ao.params0.z, 0.25));
  let ao_final = saturate(1.0 - (1.0 - ao_shaped) * max(ao.params0.y, 0.0));

  // Protect bright HDR emissive strips and intense specular highlights from unnatural AO darkening.
  let luma = dot(max(src.rgb, vec3f(0.0)), vec3f(0.2126, 0.7152, 0.0722));
  let protect = saturate((luma - 1.2) / 3.0) * 0.85;
  let ao_mul = mix(ao_final, 1.0, protect);

  return AoApplyOut(vec4f(src.rgb * ao_mul, src.a), vec4f(ao_final, 0.0, 0.0, 1.0));
}
""" + FullscreenPass.VertexShader);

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
                if (post?.AoEnabled != true) return;

                var view = CameraView.FromContext(context);
                if (modeOf is not null)
                {
                    var mode = modeOf(view.Id);
                    if (mode is ViewMode.Unlit or ViewMode.Wireframe or ViewMode.GiIrradiance or ViewMode.Lightmap or ViewMode.LightmapDensity)
                        return;
                }

                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                var normal = graph.TryPublished<GraphTexture>(PublishedResources.SceneNormal);
                if (color is null || depth is null || normal is null) return;

                var (w, h) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                if (w == 0u || h == 0u) return;

                var proj = view.JitteredProjection ?? view.Projection;
                var invProj = proj.Length == 16 ? ViewMath.Invert(proj) : ViewMath.Identity4x4;
                var isOrtho = proj.Length == 16 && MathF.Abs(proj[11]) < 1e-5f && MathF.Abs(proj[15] - 1f) < 1e-5f;
                var projScaleY = proj.Length == 16 ? MathF.Abs(proj[5]) * 0.5f * h : 0.5f * h;

                Span<float> data = stackalloc float[24];
                invProj.CopyTo(data);
                data[16] = Math.Clamp(post.AoRadius, 0.05f, 10f);
                data[17] = Math.Clamp(post.AoIntensity, 0f, 4f);
                data[18] = Math.Clamp(post.AoPower, 0.25f, 8f);
                data[19] = projScaleY;
                data[20] = isOrtho ? 1f : 0f;
                var uniforms = graph.UploadBuffer<float>("icicle.ssao.uniforms", data);

                var rawAo = graph.CreateTexture("icicle.ssao.raw", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.R8Unorm,
                    Size = [w, h],
                });
                var sceneAo = graph.CreateTexture(PublishedResources.SceneAo, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.R8Unorm,
                    Size = [w, h],
                });
                var colorCopy = graph.CreateTexture("icicle.ssao.colorSrc", new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [w, h],
                });

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "ssao_gtao",
                    Key = "icicle.ssao.gtao",
                    Shader = static () => GtaoShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets = [new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm }],
                    },
                    Color = [rawAo],
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(normal.Value, GraphTextureUsage.Sampled),
                    },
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

                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "ssao_apply",
                    Key = "icicle.ssao.apply",
                    Shader = static () => ApplyShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float },
                            new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm },
                        ],
                    },
                    Color = [color.Value, sceneAo],
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(rawAo, GraphTextureUsage.Sampled),
                        [2] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                        [3] = GraphAccess.Read(normal.Value, GraphTextureUsage.Sampled),
                        [4] = GraphAccess.Read(colorCopy, GraphTextureUsage.Sampled),
                    },
                });

                graph.Publish(PublishedResources.SceneAo, sceneAo);
            });
}
