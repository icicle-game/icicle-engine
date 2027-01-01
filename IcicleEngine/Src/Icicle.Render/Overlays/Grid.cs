using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

/// <summary>
/// <c>icicle.grid</c>: after <c>icicle.view_mode</c>, draws the infinite fading Ground Grid (<c>xz</c>/<c>xy</c>/<c>yz</c>)
/// configured for a View's Window over its target with anti-aliased multi-level spacing and axis coloring.
/// </summary>
public static class GridFeature
{
    public const string FeatureId = "icicle.grid";

    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        FeatureId,
        """
override decode_srgb: bool;

struct Params {
  world_from_clip: mat4x4f,
  clip_from_world: mat4x4f,
  viewport: vec4f,
  eye: vec4f,
  grid: vec4f,
  axes: vec4u,
  jitter: vec4f,
}

@group(0) @binding(0) var<uniform> params: Params;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

fn unproject(ndc: vec2f, depth: f32) -> vec3f {
  let p = params.world_from_clip * vec4f(ndc, depth, 1.0);
  return p.xyz / p.w;
}

fn coverage(d: vec2f, width: f32) -> f32 {
  let c = saturate(width * 0.5 + 0.5 - d);
  return max(c.x, c.y);
}

@fragment fn fs(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let local = position.xy - params.viewport.xy;
  let ndc = local / params.viewport.zw * vec2f(2.0, -2.0) + vec2f(-1.0, 1.0);
  let near = unproject(ndc, 1.0);
  let ray = unproject(ndc, 0.5) - near;
  let axes = params.axes;
  let along = ray[axes.z];
  let t = -near[axes.z] / select(along, 1e-30, along == 0.0);
  let hit = near + ray * t;
  let uv = vec2f(hit[axes.x], hit[axes.y]);
  let clip = params.clip_from_world * vec4f(hit, 1.0);
  let grid_z = clip.z / select(clip.w, 1e-30, abs(clip.w) < 1e-30);
  let fw = max(fwidth(uv), vec2f(1e-12));
  let depth_slope = fwidth(grid_z);

  let facing = abs(along) / length(ray);
  if (t <= 0.0 || facing < 0.05) { discard; }

  let cell = params.grid.x;
  let sub = params.grid.y;
  let w = max(fw.x, fw.y);
  let first = max(0.0, ceil(log(4.0 * w / cell) / log(sub)));
  var line = 0.0;
  for (var i = 0.0; i < 3.0; i += 1.0) {
    let s = cell * pow(sub, first + i);
    let px = s / w;
    let major = saturate(log(px / 32.0) / log(sub));
    let fade = saturate((px - 4.0) / 28.0);
    let d = abs(fract(uv / s - 0.5) - 0.5) * s / fw;
    line = max(line, coverage(d, mix(1.0, 1.5, major)) * fade * mix(0.25, 0.5, major));
  }

  var colors = array<vec3f, 3>(vec3f(1.0, 0.353, 0.373), vec3f(0.494, 0.827, 0.129), vec3f(0.298, 0.612, 1.0));
  let on_v = saturate(1.25 - abs(uv.x) / fw.x);
  let on_u = saturate(1.25 - abs(uv.y) / fw.y);
  let axis = max(on_u, on_v);
  let axis_color = select(colors[axes.y], colors[axes.x], on_u >= on_v);
  let covered = axis + line * (1.0 - axis);
  let color = (axis_color * axis + vec3f(0.55) * line * (1.0 - axis)) / max(covered, 1e-6);

  let foot = hit - params.eye.xyz;
  let far = params.eye.w;
  let reach = length(vec2f(foot[axes.x], foot[axes.y]));
  let alpha = covered * smoothstep(0.05, 0.2, facing) * (1.0 - smoothstep(0.6 * far, far, reach));
  if (alpha <= 0.0) { discard; }

  let depth_dims = vec2f(textureDimensions(scene_depth));
  let max_texel = vec2i(depth_dims) - vec2i(1);
  let depth_uv = local / max(params.viewport.zw, vec2f(1.0));
  let scale = max(
    params.viewport.z / max(depth_dims.x, 1.0),
    params.viewport.w / max(depth_dims.y, 1.0),
  );
  let is_upscaled = scale > 1.001 || any(params.jitter.xy != vec2f(0.0));
  var visibility = 1.0;
  if (is_upscaled) {
    let depth_px = depth_uv * depth_dims + params.jitter.xy;
    let base_f = floor(depth_px - 0.5);
    let frac = clamp(depth_px - 0.5 - base_f, vec2f(0.0), vec2f(1.0));
    let base = vec2i(base_f);
    let z_test = grid_z + 0.75 * scale * depth_slope + 1e-5;
    let v00 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(0, 0), vec2i(0), max_texel), 0));
    let v10 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(1, 0), vec2i(0), max_texel), 0));
    let v01 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(0, 1), vec2i(0), max_texel), 0));
    let v11 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(1, 1), vec2i(0), max_texel), 0));
    visibility = mix(mix(v00, v10, frac.x), mix(v01, v11, frac.x), frac.y);
    if (visibility <= 0.0) { discard; }
  } else {
    let depth_at = clamp(vec2i(depth_uv * depth_dims), vec2i(0), max_texel);
    if (grid_z < textureLoad(scene_depth, depth_at, 0)) { discard; }
  }

  let linear = select(pow((color + 0.055) / 1.055, vec3f(2.4)), color / 12.92, color <= vec3f(0.04045));
  return vec4f(select(color, linear, decode_srgb), alpha * visibility);
}
""" + FullscreenPass.VertexShader);

    private static (uint X, uint Y, uint Z) PlaneAxes(string plane) => plane switch
    {
        "xy" => (0u, 1u, 2u),
        "yz" => (1u, 2u, 0u),
        _ => (0u, 2u, 1u),
    };

    public static RenderFeatureEntry Entry { get; } = RenderFeatureEntry.Define(
        FeatureId,
        static ctx => new DelegateViewFeature(
            FeatureId,
            point: ScenePoint.AfterTonemap,
            after: ["icicle.view_mode"],
            before: ["icicle.highlight"],
            setup: (graph, context) =>
            {
                var views = ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource);
                var view = CameraView.FromContext(context);
                if (views?.TakesOverlays(view) != true || !views.Grids.TryGetValue(view.Window!, out var grid))
                    return;

                var format = view.Target.Format;
                var clip = CameraComponents.ClipFromWorld(view);
                var invClip = ViewMath.Invert(clip);
                var axes = PlaneAxes(grid.Plane);
                var p = view.Projection;
                var t = view.Transform;
                float[] eye = [t[3], t[7], t[11]];
                var height = p[15] == 0f ? MathF.Abs(eye[axes.Z]) : 2f / MathF.Abs(p[5]);
                var cell = grid.Cell;

                var bytes = new byte[208];
                var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
                var words = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
                invClip.CopyTo(floats.Slice(0, 16));
                clip.CopyTo(floats.Slice(16, 16));
                floats[32] = view.Viewport.X;
                floats[33] = view.Viewport.Y;
                floats[34] = view.Viewport.Width;
                floats[35] = view.Viewport.Height;
                floats[36] = eye[0];
                floats[37] = eye[1];
                floats[38] = eye[2];
                floats[39] = MathF.Max(100f * cell, 30f * height);
                floats[40] = cell;
                floats[41] = grid.Subdivisions;
                words[44] = axes.X;
                words[45] = axes.Y;
                words[46] = axes.Z;
                floats[48] = view.JitterPx?.X ?? 0f;
                floats[49] = view.JitterPx?.Y ?? 0f;

                FullscreenPass.Add(graph, ctx.Session, new FullscreenPassSpec
                {
                    Name = "grid",
                    Key = $"icicle.grid/{format}",
                    Shader = static () => Shader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = format,
                                Blend = new GpuBlendState
                                {
                                    Color = new(GpuBlendOperation.Add, GpuBlendFactor.SrcAlpha, GpuBlendFactor.OneMinusSrcAlpha),
                                    Alpha = new(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha),
                                },
                            },
                        ],
                        Constants = new Dictionary<string, double>(StringComparer.Ordinal)
                        {
                            ["decode_srgb"] = FullscreenPass.IsSrgbFormat(format) ? 1.0 : 0.0,
                        },
                    },
                    Color = [context.Target],
                    Viewport = view.Viewport,
                    Bindings = new Dictionary<uint, PassBinding>
                    {
                        [0] = GraphAccess.Read(graph.UploadBuffer("gridParams", bytes), GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(CameraComponents.DepthOrFar(graph), GraphTextureUsage.Sampled),
                    },
                });
            }),
        runsIn: RenderPathKind.Scene3D);
}
