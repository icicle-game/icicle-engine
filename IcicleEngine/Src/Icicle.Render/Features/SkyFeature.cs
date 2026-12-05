using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Features;

/// <summary>
/// <c>icicle.sky</c>: pre-upscale HDR atmosphere pass at render resolution on <c>icicle.sceneColor</c> +
/// <c>icicle.sceneDepth</c>. Draws procedural/gradient/solid sky onto background pixels (<c>depth == 0.0</c>)
/// and blends linear/exp2 distance fog onto opaque geometry pixels (<c>depth &gt; 0.0</c>).
/// Adds zero passes when neither is active.
/// </summary>
public static class SkyFeature
{
    public const string FeatureId = "icicle.sky";

    private static readonly ShaderSource SkyAtmosphereShader = ShaderSource.RawShader(
        FeatureId,
        """
struct SkyUniforms {
  inv_view_proj: mat4x4f,
  inv_proj: mat4x4f,
  zenith_mode: vec4f,      // rgb = zenithColor, w = mode (0=procedural, 1=gradient, 2=solid, 3=disabled)
  horizon_size: vec4f,     // rgb = horizonColor, w = sunDiscSize (radians)
  ground_intensity: vec4f, // rgb = groundColor, w = sunDiscIntensity
  sun_dir_fog_mode: vec4f, // xyz = normalized sunDir, w = fogMode (0=none, 1=linear, 2=exp2)
  fog_color_start: vec4f,  // rgb = fogColor, w = fogStart
  fog_params: vec4f,       // x = fogEnd, y = fogDensity, zw = unused
}

@group(0) @binding(0) var<uniform> sky: SkyUniforms;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2f(textureDimensions(scene_depth));
  let px = min(vec2u(in.uv * dims), textureDimensions(scene_depth) - vec2u(1u));
  let depth = textureLoad(scene_depth, px, 0);

  // Reversed-Z: depth > 0.0 is opaque geometry -> apply pre-upscale HDR distance fog.
  if (depth > 0.0) {
    let fog_mode = u32(sky.sun_dir_fog_mode.w + 0.5);
    if (fog_mode == 0u) { discard; }
    let ndc = vec2f(in.uv.x * 2.0 - 1.0, 1.0 - in.uv.y * 2.0);
    let vp = sky.inv_proj * vec4f(ndc, depth, 1.0);
    let dist = length(vp.xyz / vp.w);
    var factor = 0.0;
    if (fog_mode == 1u) {
      factor = saturate((dist - sky.fog_color_start.w) / max(sky.fog_params.x - sky.fog_color_start.w, 1e-4));
    } else {
      let fd = dist * sky.fog_params.y;
      factor = 1.0 - exp(-(fd * fd));
    }
    return vec4f(sky.fog_color_start.rgb * factor, factor);
  }

  // Background pixel (depth == 0.0) -> procedural, gradient, or solid sky dome.
  let mode = u32(sky.zenith_mode.w + 0.5);
  if (mode >= 3u) { discard; }
  if (mode == 2u) {
    return vec4f(sky.horizon_size.rgb, 1.0);
  }

  let ndc = vec2f(in.uv.x * 2.0 - 1.0, 1.0 - in.uv.y * 2.0);
  let p_near = sky.inv_view_proj * vec4f(ndc, 1.0, 1.0);
  let p_mid = sky.inv_view_proj * vec4f(ndc, 0.5, 1.0);
  let dir = normalize(p_mid.xyz / p_mid.w - p_near.xyz / p_near.w);

  let up = dir.y;
  var col: vec3f;
  if (up >= 0.0) {
    let t = pow(saturate(up), 0.55);
    col = mix(sky.horizon_size.rgb, sky.zenith_mode.rgb, t);
  } else {
    let t = pow(saturate(-up), 0.45);
    col = mix(sky.horizon_size.rgb, sky.ground_intensity.rgb, t);
  }

  if (mode == 0u) {
    let sun_dir = normalize(sky.sun_dir_fog_mode.xyz);
    let cos_angle = dot(dir, sun_dir);
    let angle = acos(clamp(cos_angle, -1.0, 1.0));
    let sun_radius = max(sky.horizon_size.w, 1e-4);
    let sun_intensity = sky.ground_intensity.w;
    let halo = pow(saturate(cos_angle), 24.0) * 0.35 + pow(saturate(cos_angle), 256.0) * 0.8;
    let horizon_fade = smoothstep(-0.05, 0.05, dir.y);
    let disc = (1.0 - smoothstep(sun_radius * 0.85, sun_radius * 1.15, angle)) * sun_intensity;
    let sun_tint = vec3f(1.0, 0.96, 0.88);
    col += sun_tint * (halo + disc) * horizon_fade;
  }

  return vec4f(col, 1.0);
}
""" + FullscreenPass.VertexShader, trusted: true);

    private static readonly GpuBlendComponent Over = new(
        GpuBlendOperation.Add,
        GpuBlendFactor.One,
        GpuBlendFactor.OneMinusSrcAlpha);

    public static IViewFeature Create(GpuSession session, IFrameInputs frame) =>
        new DelegateViewFeature(
            FeatureId,
            after: ["icicle.opaque", "icicle.visResolve", "icicle.outline", "icicle.visOutline"],
            before: ["icicle.upscale", "icicle.tonemap"],
            setup: (graph, context) =>
            {
                var sky = frame.Sky;
                var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
                var post = postDisabled ? null : frame.PostProcess;
                var fogModeNum = post?.FogMode switch
                {
                    FogMode.Linear => 1f,
                    FogMode.Exp2 => 2f,
                    _ => 0f,
                };
                if (sky is null && fogModeNum == 0f) return;

                var color = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                var depth = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
                if (color is null || depth is null) return;

                var view = CameraView.FromContext(context);
                var viewFromWorld = ViewMath.Invert(ViewMath.FromAffine(view.Transform));
                var clipFromWorld = ViewMath.Multiply(view.Projection, viewFromWorld);
                var invViewProj = ViewMath.Invert(clipFromWorld);
                var invProj = view.Projection.Length == 16
                    ? ViewMath.Invert(view.Projection)
                    : ViewMath.Identity4x4;

                var modeNum = sky is null
                    ? 3f
                    : sky.Mode switch
                    {
                        SkyMode.Solid => 2f,
                        SkyMode.Gradient => 1f,
                        _ => 0f,
                    };
                var sun = frame.Lighting.SunDirection;
                var sLen = MathF.Sqrt(sun[0] * sun[0] + sun[1] * sun[1] + sun[2] * sun[2]);
                if (sLen <= 0f) sLen = 1f;

                var data = new float[56];
                invViewProj.CopyTo(data, 0);
                invProj.CopyTo(data, 16);
                data[32] = sky?.ZenithColor[0] ?? 0f;
                data[33] = sky?.ZenithColor[1] ?? 0f;
                data[34] = sky?.ZenithColor[2] ?? 0f;
                data[35] = modeNum;
                data[36] = sky?.HorizonColor[0] ?? 0f;
                data[37] = sky?.HorizonColor[1] ?? 0f;
                data[38] = sky?.HorizonColor[2] ?? 0f;
                data[39] = sky?.SunDiscSize ?? 0.02f;
                data[40] = sky?.GroundColor[0] ?? 0f;
                data[41] = sky?.GroundColor[1] ?? 0f;
                data[42] = sky?.GroundColor[2] ?? 0f;
                data[43] = sky?.SunDiscIntensity ?? 0f;
                data[44] = sun[0] / sLen;
                data[45] = sun[1] / sLen;
                data[46] = sun[2] / sLen;
                data[47] = fogModeNum;
                data[48] = post?.FogColor[0] ?? 0f;
                data[49] = post?.FogColor[1] ?? 0f;
                data[50] = post?.FogColor[2] ?? 0f;
                data[51] = post?.FogStart ?? 20f;
                data[52] = post?.FogEnd ?? 120f;
                data[53] = post?.FogDensity ?? 0f;

                var bytes = MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
                var uniforms = graph.UploadBuffer("icicle.sky.uniforms", bytes);
                FullscreenPass.Add(graph, session, new FullscreenPassSpec
                {
                    Name = "sky",
                    Key = FeatureId,
                    Shader = static () => SkyAtmosphereShader,
                    Fragment = new FragmentStageState
                    {
                        EntryPoint = "fs",
                        Targets =
                        [
                            new GpuColorTargetState
                            {
                                Format = GpuTextureFormat.Rgba16Float,
                                Blend = new GpuBlendState { Color = Over, Alpha = Over },
                            },
                        ],
                    },
                    Color = [color.Value],
                    Bindings = new Dictionary<uint, FullscreenBinding>
                    {
                        [0] = GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                        [1] = GraphAccess.Read(depth.Value, GraphTextureUsage.Sampled),
                    },
                });
            });
}
