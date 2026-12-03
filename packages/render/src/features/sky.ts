import { type GpuSession, rawShader, type ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import type { FrameInputs } from "../extract/scene-lighting.ts";
import { fromAffine, invert, multiply } from "../forward-plus/view-math.ts";
import { fullscreenPass, fullscreenVertex } from "./fullscreen.ts";

const skyShader = rawShader(
  "icicle.sky",
  /* wgsl */ `
struct SkyUniforms {
  inv_view_proj: mat4x4f,
  zenith_mode: vec4f,      // rgb = zenithColor, w = mode (0=procedural, 1=gradient, 2=solid)
  horizon_size: vec4f,     // rgb = horizonColor, w = sunDiscSize (radians)
  ground_intensity: vec4f, // rgb = groundColor, w = sunDiscIntensity
  sun_dir_amb: vec4f,      // xyz = normalized sunDir, w = ambientIntensity
}

@group(0) @binding(0) var<uniform> sky: SkyUniforms;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  let dims = vec2f(textureDimensions(scene_depth));
  let px = min(vec2u(in.uv * dims), textureDimensions(scene_depth) - vec2u(1u));
  let depth = textureLoad(scene_depth, px, 0);
  // Reversed-Z: 0.0 is the far plane (background); any > 0 pixel has opaque geometry.
  if (depth > 0.0) { discard; }

  let mode = u32(sky.zenith_mode.w + 0.5);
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
    // Horizon to zenith curve.
    let t = pow(saturate(up), 0.55);
    col = mix(sky.horizon_size.rgb, sky.zenith_mode.rgb, t);
  } else {
    let t = pow(saturate(-up), 0.45);
    col = mix(sky.horizon_size.rgb, sky.ground_intensity.rgb, t);
  }

  if (mode == 0u) {
    let sun_dir = normalize(sky.sun_dir_amb.xyz);
    let cos_angle = dot(dir, sun_dir);
    let angle = acos(clamp(cos_angle, -1.0, 1.0));
    let sun_radius = max(sky.horizon_size.w, 1e-4);
    let sun_intensity = sky.ground_intensity.w;
    // Soft Mie glow around the sun.
    let halo = pow(saturate(cos_angle), 24.0) * 0.35 + pow(saturate(cos_angle), 256.0) * 0.8;
    // Crisp solar disc attenuated below the horizon.
    let horizon_fade = smoothstep(-0.05, 0.05, dir.y);
    let disc = (1.0 - smoothstep(sun_radius * 0.85, sun_radius * 1.15, angle)) * sun_intensity;
    let sun_tint = vec3f(1.0, 0.96, 0.88);
    col += sun_tint * (halo + disc) * horizon_fade;
  }

  return vec4f(col, 1.0);
}
${fullscreenVertex}`,
);

/**
 * `icicle.sky`: draws a procedural, gradient, or solid sky dome into `icicle.sceneColor` wherever
 * `icicle.sceneDepth == 0.0` (Reversed-Z background). Adds zero passes when no `SkyEnvironment`
 * entity is active.
 */
export function skyFeature(session: GpuSession, frame: FrameInputs): ViewFeature {
  return {
    id: "icicle.sky",
    after: ["icicle.opaque", "icicle.visResolve", "icicle.outline", "icicle.visOutline"],
    before: ["icicle.upscale", "icicle.tonemap"],
    setup(graph, context) {
      const sky = frame.sky;
      if (!sky) return;
      const color = graph.tryPublished("icicle.sceneColor");
      const depth = graph.tryPublished("icicle.sceneDepth");
      if (!color || !depth) return;

      const view = cameraView(context);
      const viewFromWorld = invert(fromAffine(view.transform));
      const clipFromWorld = multiply(view.projection, viewFromWorld);
      const invViewProj = invert(clipFromWorld);

      const modeNum = sky.mode === "solid" ? 2 : sky.mode === "gradient" ? 1 : 0;
      const [sx, sy, sz] = frame.lighting.sunDirection;
      const sLen = Math.hypot(sx, sy, sz) || 1;

      const data = new Float32Array(32);
      data.set(invViewProj, 0);
      data.set([sky.zenithColor[0], sky.zenithColor[1], sky.zenithColor[2], modeNum], 16);
      data.set(
        [sky.horizonColor[0], sky.horizonColor[1], sky.horizonColor[2], sky.sunDiscSize],
        20,
      );
      data.set(
        [sky.groundColor[0], sky.groundColor[1], sky.groundColor[2], sky.sunDiscIntensity],
        24,
      );
      data.set([sx / sLen, sy / sLen, sz / sLen, sky.ambientIntensity], 28);

      const uniforms = graph.uploadBuffer("icicle.sky.uniforms", data);
      fullscreenPass(graph, session, {
        name: "sky",
        key: "icicle.sky",
        shader: () => skyShader,
        fragment: { targets: [{ format: "rgba16float" }] },
        color: [color],
        bindings: {
          0: [uniforms, "uniform"],
          1: [depth, "sampled"],
        },
      });
    },
  };
}
