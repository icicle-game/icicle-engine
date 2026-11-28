import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  GpuSession,
  GraphBuilder,
  GraphTexture,
  ShaderSource,
} from "@icicle-engine/gpu";
import { createWgslRcas, type WgslRcas } from "./wgsl-fsr1.ts";

const temporalFsrCode = /* wgsl */ `
struct TemporalParams {
  render_size: vec2f,
  display_size: vec2f,
  jitter_px: vec2f,
  inv_display_size: vec2f,
  /** x: resetHistory (0 or 1), y: unused, z: unused, w: unused. */
  flags: vec4u,
}

@group(0) @binding(0) var<uniform> params: TemporalParams;
@group(0) @binding(1) var src_color: texture_2d<f32>;
@group(0) @binding(2) var src_depth: texture_depth_2d;
@group(0) @binding(3) var src_motion: texture_2d<f32>;
@group(0) @binding(4) var src_reactive: texture_2d<f32>;
@group(0) @binding(5) var prev_history: texture_2d<f32>;
@group(0) @binding(6) var linear_sampler: sampler;
@group(0) @binding(7) var dst_history: texture_storage_2d<rgba16float, write>;
@group(0) @binding(8) var prev_depth_history: texture_2d<f32>;
@group(0) @binding(9) var dst_depth_history: texture_storage_2d<r32float, write>;

const PI = 3.14159265359;

fn luma(c: vec3f) -> f32 {
  return dot(c, vec3f(0.2126, 0.7152, 0.0722));
}

fn karis_forward(c: vec3f) -> vec3f {
  let x = max(c, vec3f(0.0));
  return x / (1.0 + luma(x));
}

fn karis_inverse(c: vec3f) -> vec3f {
  let x = max(c, vec3f(0.0));
  return x / max(1.0 - luma(x), 1e-4);
}

fn rgb_to_ycocg(c: vec3f) -> vec3f {
  let y = 0.25 * c.r + 0.5 * c.g + 0.25 * c.b;
  let co = 0.5 * c.r - 0.5 * c.b;
  let cg = -0.25 * c.r + 0.5 * c.g - 0.25 * c.b;
  return vec3f(y, co, cg);
}

fn ycocg_to_rgb(c: vec3f) -> vec3f {
  let t = c.x - c.z;
  return vec3f(t + c.y, c.x + c.z, t - c.y);
}

fn lanczos2(x: f32) -> f32 {
  let ax = abs(x);
  if (ax < 1e-4) { return 1.0; }
  if (ax >= 2.0) { return 0.0; }
  let px = PI * ax;
  return (sin(px) * sin(px * 0.5)) / (px * px * 0.5);
}

/** 5-tap Catmull-Rom bicubic sampling using hardware bilinear fetches for sharp history reprojection. */
fn sample_catmull_rom(tex: texture_2d<f32>, smp: sampler, pos: vec2f, tex_size: vec2f) -> vec4f {
  let inv_size = vec2f(1.0) / tex_size;
  let tc = floor(pos - 0.5) + 0.5;
  let f = pos - tc;
  let f2 = f * f;
  let f3 = f2 * f;

  let w0 = f2 - 0.5 * (f3 + f);
  let w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
  let w3 = 0.5 * (f3 - f2);
  let w2 = 1.0 - w0 - w1 - w3;

  let w12 = w1 + w2;
  let tc0 = (tc - 1.0) * inv_size;
  let tc3 = (tc + 2.0) * inv_size;
  let tc12 = (tc + w2 / max(w12, vec2f(1e-5))) * inv_size;

  var result = vec4f(0.0);
  var weight_sum = 0.0;

  let wt = w12.x * w0.y;
  result += textureSampleLevel(tex, smp, vec2f(tc12.x, tc0.y), 0.0) * wt;
  weight_sum += wt;

  let wl = w0.x * w12.y;
  result += textureSampleLevel(tex, smp, vec2f(tc0.x, tc12.y), 0.0) * wl;
  weight_sum += wl;

  let wc = w12.x * w12.y;
  result += textureSampleLevel(tex, smp, vec2f(tc12.x, tc12.y), 0.0) * wc;
  weight_sum += wc;

  let wr = w3.x * w12.y;
  result += textureSampleLevel(tex, smp, vec2f(tc3.x, tc12.y), 0.0) * wr;
  weight_sum += wr;

  let wb = w12.x * w3.y;
  result += textureSampleLevel(tex, smp, vec2f(tc12.x, tc3.y), 0.0) * wb;
  weight_sum += wb;

  return max(result / max(weight_sum, 1e-5), vec4f(0.0));
}

/** Clips history sample toward neighborhood mean against the variance AABB [box_min, box_max]. */
fn clip_aabb(history: vec3f, center: vec3f, box_min: vec3f, box_max: vec3f) -> vec3f {
  let p_clip = 0.5 * (box_max + box_min);
  let e_clip = max(0.5 * (box_max - box_min), vec3f(1e-4));
  let v_clip = history - p_clip;
  let v_unit = v_clip / e_clip;
  let a_unit = abs(v_unit);
  let ma_unit = max(a_unit.x, max(a_unit.y, a_unit.z));
  if (ma_unit > 1.0) {
    return p_clip + v_clip / ma_unit;
  }
  return history;
}

@compute @workgroup_size(8, 8)
fn accumulate(@builtin(global_invocation_id) gid: vec3u) {
  let dst_dims = vec2u(u32(params.display_size.x), u32(params.display_size.y));
  if (gid.x >= dst_dims.x || gid.y >= dst_dims.y) { return; }

  let render_dims = vec2i(textureDimensions(src_color));
  let dst_pos = vec2f(gid.xy) + 0.5;
  let uv = dst_pos * params.inv_display_size;
  let render_pos = uv * params.render_size;
  let center_i = vec2i(floor(render_pos + params.jitter_px));

  // 3x3 neighborhood: closest-depth MV dilation, jitter-aware Lanczos2 reconstruction, YCoCg variance stats.
  var best_depth = -1.0;
  var best_px = clamp(center_i, vec2i(0), render_dims - vec2i(1));
  var min_depth = 2.0;
  var max_reactive = 0.0;

  var recon_rgb = vec3f(0.0);
  var recon_a = 0.0;
  var recon_w = 0.0;
  var min_rgb = vec3f(1e20);
  var max_rgb = vec3f(-1e20);

  var m1 = vec3f(0.0);
  var m2 = vec3f(0.0);
  var min_yc = vec3f(1e20);
  var max_yc = vec3f(-1e20);

  for (var dy = -1; dy <= 1; dy += 1) {
    for (var dx = -1; dx <= 1; dx += 1) {
      let sp = clamp(center_i + vec2i(dx, dy), vec2i(0), render_dims - vec2i(1));
      let c = textureLoad(src_color, sp, 0);
      let rgb = max(c.rgb, vec3f(0.0));
      let d = textureLoad(src_depth, sp, 0);
      let r = textureLoad(src_reactive, sp, 0).r;

      if (d > best_depth) {
        best_depth = d;
        best_px = sp;
      }
      min_depth = min(min_depth, d);
      max_reactive = max(max_reactive, r);

      min_rgb = min(min_rgb, rgb);
      max_rgb = max(max_rgb, rgb);

      let yc = rgb_to_ycocg(karis_forward(rgb));
      m1 += yc;
      m2 += yc * yc;
      min_yc = min(min_yc, yc);
      max_yc = max(max_yc, yc);

      // Unjittered render-space coordinate represented by texel sp.
      let sample_pos = vec2f(sp) + 0.5 - params.jitter_px;
      let delta = sample_pos - render_pos;
      let w = max(lanczos2(delta.x) * lanczos2(delta.y), 0.0);
      recon_rgb += rgb * w;
      recon_a += c.a * w;
      recon_w += w;
    }
  }

  let center_clamped = clamp(center_i, vec2i(0), render_dims - vec2i(1));
  let center_col = textureLoad(src_color, center_clamped, 0);
  let center_depth = textureLoad(src_depth, center_clamped, 0);
  let curr_rgb = select(
    max(center_col.rgb, vec3f(0.0)),
    clamp(recon_rgb / max(recon_w, 1e-5), min_rgb, max_rgb),
    recon_w > 1e-4,
  );
  let curr_a = select(center_col.a, clamp(recon_a / max(recon_w, 1e-5), 0.0, 1.0), recon_w > 1e-4);

  if (params.flags.x != 0u) {
    textureStore(dst_history, gid.xy, vec4f(curr_rgb, curr_a));
    textureStore(dst_depth_history, gid.xy, vec4f(center_depth, 0.0, 0.0, 0.0));
    return;
  }

  let mv_render = textureLoad(src_motion, best_px, 0).xy;
  let mv_display = mv_render * (params.display_size / max(params.render_size, vec2f(1.0)));
  let prev_pos = dst_pos + mv_display;
  let in_bounds = all(prev_pos >= vec2f(0.0)) && all(prev_pos <= params.display_size);

  if (!in_bounds) {
    textureStore(dst_history, gid.xy, vec4f(curr_rgb, curr_a));
    textureStore(dst_depth_history, gid.xy, vec4f(center_depth, 0.0, 0.0, 0.0));
    return;
  }

  let hist = sample_catmull_rom(prev_history, linear_sampler, prev_pos, params.display_size);
  let hist_yc = rgb_to_ycocg(karis_forward(hist.rgb));

  // Depth-based disocclusion detection: when a nearer foreground object moves away (or enters),
  // reject stale history promptly so revealed background pixels do not ghost.
  let prev_depth_px = clamp(vec2i(floor(prev_pos)), vec2i(0), vec2i(dst_dims) - vec2i(1));
  let prev_depth = textureLoad(prev_depth_history, prev_depth_px, 0).r;
  let max_d = max(prev_depth, center_depth);
  let depth_diff = abs(prev_depth - center_depth);
  let depth_thresh = max(0.015, 0.12 * max_d);
  let disocclusion = select(
    0.0,
    saturate((depth_diff - depth_thresh) / max(depth_thresh, 1e-4)),
    max_d > 1e-4,
  );

  let mu = m1 * (1.0 / 9.0);
  let variance = max(m2 * (1.0 / 9.0) - mu * mu, vec3f(0.0));
  let sigma = sqrt(variance);

  let center_reactive = textureLoad(src_reactive, center_clamped, 0).r;
  let reactive = max(center_reactive, max_reactive * 0.5);
  let mv_len = length(mv_display);
  let depth_edge = saturate((best_depth - min_depth) * 16.0);
  let motion_factor = saturate(mv_len * 0.25);

  // Relax variance clamping on static non-reactive pixels so thin lines and checkerboard grids lock
  // stably across Halton jitter phases, while tightening immediately under motion, disocclusion or reactivity.
  let dynamic_factor = saturate(
    motion_factor + reactive + disocclusion + motion_factor * depth_edge * 0.35,
  );
  let gamma = mix(2.0, 0.65, dynamic_factor);
  let box_min = clamp(mu - sigma * gamma, min_yc, max_yc);
  let box_max = clamp(mu + sigma * gamma, min_yc, max_yc);
  let clipped_yc = clip_aabb(hist_yc, mu, box_min, box_max);

  // Disocclusion weight increases when reprojected history lies far outside the current neighborhood.
  let clip_delta = length(clipped_yc - hist_yc) / max(length(sigma) + 0.04, 0.04);
  let scale_ratio = params.display_size.x / max(params.render_size.x, 1.0);
  let static_alpha = clamp(1.0 / (16.0 * scale_ratio * scale_ratio), 0.025, 0.06);
  let moving_alpha = clamp(1.0 / (6.0 * scale_ratio * scale_ratio), 0.07, 0.16);
  let base_alpha = mix(static_alpha, moving_alpha, motion_factor);

  let center_delta = (vec2f(center_clamped) + 0.5 - params.jitter_px) - render_pos;
  let subpixel_hit = exp(-2.5 * dot(center_delta, center_delta));
  var alpha = mix(base_alpha * 0.75, min(0.18, base_alpha * 1.4), subpixel_hit);
  let clip_boost = mix(0.04, 0.28, saturate(motion_factor + reactive + disocclusion));
  alpha = max(alpha, saturate(max(clip_delta - 0.15, 0.0) * clip_boost));
  alpha = max(alpha, disocclusion * 0.92);
  alpha = mix(alpha, 0.92, reactive);

  let clipped_tone = max(ycocg_to_rgb(clipped_yc), vec3f(0.0));
  let curr_tone = karis_forward(curr_rgb);
  let blended_tone = mix(clipped_tone, curr_tone, alpha);
  let out_rgb = max(karis_inverse(blended_tone), vec3f(0.0));
  let out_a = clamp(mix(hist.a, curr_a, alpha), 0.0, 1.0);

  textureStore(dst_history, gid.xy, vec4f(out_rgb, out_a));
  textureStore(dst_depth_history, gid.xy, vec4f(center_depth, 0.0, 0.0, 0.0));
}
`;

const temporalFsrShader: ShaderSource = {
  code: temporalFsrCode,
  locate: (offset) => {
    const before = temporalFsrCode.slice(0, offset);
    return {
      module: "icicle.upscale.fsr",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

/** Per-frame dispatch arguments for the pure WGSL temporal upscaler. */
export interface WgslFsrDispatch {
  readonly viewId?: Optional<string>;
  readonly color: GraphTexture;
  readonly depth: GraphTexture;
  readonly motionVectors: GraphTexture;
  readonly reactiveMask: GraphTexture;
  readonly renderSize: readonly [number, number];
  readonly displaySize: readonly [number, number];
  readonly jitterPx: readonly [number, number];
  readonly resetHistory: boolean;
  readonly sharpness: number;
}

/** Pure WGSL FSR 2/3-class temporal upscaler using Core-WebGPU `rgba16float` history ping-pong. */
export interface WgslFsr {
  encode(graph: GraphBuilder, dispatch: WgslFsrDispatch): GraphTexture;
  /** Begins compiling the accumulation pipeline so a fallback frame never stalls or blanks. */
  warmUp(): void;
}

/** Creates the Core-WebGPU pure WGSL temporal upscaler (`wgsl-fsr`). */
export function createWgslFsr(session: GpuSession, rcas?: WgslRcas): WgslFsr {
  const { device, tier } = session;
  const getAccumulatePipe = () =>
    session.pipelines.compute(`icicle.upscale.fsr.accumulate/${tier}`, {
      shader: () => temporalFsrShader,
      descriptor: {
        label: "icicle.upscale.fsr.accumulate",
        layout: "auto",
        compute: { entryPoint: "accumulate" },
      },
    });
  const linearSampler = device.createSampler({
    label: "icicle.upscale.fsr.linear",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
  });
  const sharedRcas = rcas ?? createWgslRcas(session);
  // Track which views have actually executed a compiled accumulation pass so a resetHistory frame
  // skipped during async pipeline compilation is re-applied on the first real compiled frame.
  const seededViews = new Set<string>();

  return {
    warmUp() {
      getAccumulatePipe();
    },
    encode(graph, dispatch) {
      const accumulatePipe = getAccumulatePipe();
      const [rw, rh] = dispatch.renderSize;
      const [dw, dh] = dispatch.displaySize;
      const history = graph.history("icicle.upscaleHistory", {
        format: "rgba16float",
        size: [dw, dh],
      });
      const depthHistory = graph.history("icicle.upscaleDepthHistory", {
        format: "r32float",
        size: [dw, dh],
      });

      const viewKey = `${dispatch.viewId ?? "default"}:${dw}x${dh}`;
      if (dispatch.resetHistory) seededViews.delete(viewKey);
      const effectiveReset = dispatch.resetHistory || !seededViews.has(viewKey);
      if (accumulatePipe.pipeline) seededViews.add(viewKey);

      const data = new ArrayBuffer(48);
      const floats = new Float32Array(data);
      const uints = new Uint32Array(data);
      floats[0] = rw;
      floats[1] = rh;
      floats[2] = dw;
      floats[3] = dh;
      floats[4] = dispatch.jitterPx[0];
      floats[5] = dispatch.jitterPx[1];
      floats[6] = 1 / Math.max(1, dw);
      floats[7] = 1 / Math.max(1, dh);
      uints[8] = effectiveReset ? 1 : 0;
      uints[9] = 0;
      uints[10] = 0;
      uints[11] = 0;

      const uniform = graph.createBuffer("fsrTemporalParams", { size: 48 });
      graph.copyPass("fsrTemporalParams", { writes: [[uniform, "copy-dst"]] }, (_, r) => {
        r.device.queue.writeBuffer(r.buffer(uniform), 0, data);
      });

      const reads: Access[] = [
        [uniform, "uniform"],
        [dispatch.color, "sampled"],
        [dispatch.depth, "sampled"],
        [dispatch.motionVectors, "sampled"],
        [dispatch.reactiveMask, "sampled"],
        [history.previous, "sampled"],
        [depthHistory.previous, "sampled"],
      ];
      graph.computePass(
        "upscale.fsr.accumulate",
        {
          reads,
          writes: [
            [history.current, "storage"],
            [depthHistory.current, "storage"],
          ],
        },
        (pass, r) => {
          const pipe = accumulatePipe.pipeline;
          if (!pipe) return;
          pass.setPipeline(pipe);
          pass.setBindGroup(
            0,
            r.device.createBindGroup({
              layout: pipe.getBindGroupLayout(0),
              entries: [
                { binding: 0, resource: { buffer: r.buffer(uniform) } },
                { binding: 1, resource: r.texture(dispatch.color).createView() },
                { binding: 2, resource: r.texture(dispatch.depth).createView() },
                { binding: 3, resource: r.texture(dispatch.motionVectors).createView() },
                { binding: 4, resource: r.texture(dispatch.reactiveMask).createView() },
                { binding: 5, resource: r.texture(history.previous).createView() },
                { binding: 6, resource: linearSampler },
                { binding: 7, resource: r.texture(history.current).createView() },
                { binding: 8, resource: r.texture(depthHistory.previous).createView() },
                { binding: 9, resource: r.texture(depthHistory.current).createView() },
              ],
            }),
          );
          pass.dispatchWorkgroups(Math.ceil(dw / 8), Math.ceil(dh / 8));
        },
      );

      if (dispatch.sharpness <= 1e-4) {
        return history.current;
      }

      // Sharpening runs into a separate transient texture so sharpening halos never feed back into history.
      const sharpened = graph.createTexture("icicle.upscaledColor", {
        format: "rgba16float",
        size: [dw, dh],
      });
      sharedRcas.encode(
        graph,
        history.current,
        sharpened,
        dispatch.displaySize,
        dispatch.sharpness,
      );
      return sharpened;
    },
  };
}
