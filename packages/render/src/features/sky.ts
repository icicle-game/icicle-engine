import { type GpuSession, rawShader, type ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import type { FrameInputs } from "../extract/scene-lighting.ts";
import { fromAffine, invert, multiply } from "../forward-plus/view-math.ts";
import { fullscreenPass, fullscreenVertex } from "./fullscreen.ts";

const skyAtmosphereShader = rawShader(
  "icicle.sky",
  /* wgsl */ `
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
${fullscreenVertex}`,
);

const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };

/**
 * `icicle.sky`: pre-upscale HDR atmosphere pass at render resolution on `icicle.sceneColor` +
 * `icicle.sceneDepth`. Draws sky onto background pixels (`depth == 0.0`) when `SkyEnvironment` is
 * active and blends distance fog onto geometry pixels (`depth > 0.0`) when `PostProcess.fogMode`
 * is active. Adds zero passes when neither is active.
 */
export function skyFeature(session: GpuSession, frame: FrameInputs): ViewFeature {
  return {
    id: "icicle.sky",
    after: ["icicle.opaque", "icicle.visResolve", "icicle.outline", "icicle.visOutline"],
    before: ["icicle.upscale", "icicle.tonemap"],
    setup(graph, context) {
      const sky = frame.sky;
      const post = context.options.postProcess === false ? undefined : frame.postProcess;
      const fogModeNum = post?.fogMode === "linear" ? 1 : post?.fogMode === "exp2" ? 2 : 0;
      if (!sky && fogModeNum === 0) return;

      const color = graph.tryPublished("icicle.sceneColor");
      const depth = graph.tryPublished("icicle.sceneDepth");
      if (!color || !depth) return;

      const view = cameraView(context);
      const viewFromWorld = invert(fromAffine(view.transform));
      const clipFromWorld = multiply(view.projection, viewFromWorld);
      const invViewProj = invert(clipFromWorld);
      const invProj =
        view.projection.length === 16
          ? invert(view.projection)
          : [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

      const modeNum = !sky ? 3 : sky.mode === "solid" ? 2 : sky.mode === "gradient" ? 1 : 0;
      const [sx, sy, sz] = frame.lighting.sunDirection;
      const sLen = Math.hypot(sx, sy, sz) || 1;

      const data = new Float32Array(56);
      data.set(invViewProj, 0);
      data.set(invProj, 16);
      data.set(
        [sky?.zenithColor[0] ?? 0, sky?.zenithColor[1] ?? 0, sky?.zenithColor[2] ?? 0, modeNum],
        32,
      );
      data.set(
        [
          sky?.horizonColor[0] ?? 0,
          sky?.horizonColor[1] ?? 0,
          sky?.horizonColor[2] ?? 0,
          sky?.sunDiscSize ?? 0.02,
        ],
        36,
      );
      data.set(
        [
          sky?.groundColor[0] ?? 0,
          sky?.groundColor[1] ?? 0,
          sky?.groundColor[2] ?? 0,
          sky?.sunDiscIntensity ?? 0,
        ],
        40,
      );
      data.set([sx / sLen, sy / sLen, sz / sLen, fogModeNum], 44);
      data.set(
        [
          post?.fogColor[0] ?? 0,
          post?.fogColor[1] ?? 0,
          post?.fogColor[2] ?? 0,
          post?.fogStart ?? 20,
        ],
        48,
      );
      data.set([post?.fogEnd ?? 120, post?.fogDensity ?? 0, 0, 0], 52);

      const uniforms = graph.uploadBuffer("icicle.sky.uniforms", data);
      fullscreenPass(graph, session, {
        name: "sky",
        key: "icicle.sky",
        shader: () => skyAtmosphereShader,
        fragment: { targets: [{ format: "rgba16float", blend: { color: over, alpha: over } }] },
        color: [color],
        bindings: {
          0: [uniforms, "uniform"],
          1: [depth, "sampled"],
        },
      });
    },
  };
}
