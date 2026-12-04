import {
  type Access,
  type GpuSession,
  type GraphBuilder,
  type GraphTexture,
  rawShader,
} from "@icicle-engine/gpu";
import { createWgslRcas, type WgslRcas } from "./wgsl-fsr1.ts";

const tsrShader = rawShader(
  "icicle.upscale.tsr",
  /* wgsl */ `
struct TsrParams {
  render_size: vec2f,
  display_size: vec2f,
  jitter_px: vec2f,
  inv_display_size: vec2f,
  /** x: resetHistory (0 or 1), y: unused, z: unused, w: unused. */
  flags: vec4u,
}

@group(0) @binding(0) var<uniform> params: TsrParams;
@group(0) @binding(1) var src_color: texture_2d<f32>;
@group(0) @binding(2) var src_depth: texture_depth_2d;
@group(0) @binding(3) var src_motion: texture_2d<f32>;
@group(0) @binding(4) var src_reactive: texture_2d<f32>;
@group(0) @binding(5) var prev_history: texture_2d<f32>;
@group(0) @binding(6) var prev_meta: texture_2d<f32>;
@group(0) @binding(7) var linear_sampler: sampler;
@group(0) @binding(8) var dst_history: texture_storage_2d<rgba16float, write>;
@group(0) @binding(9) var dst_meta: texture_storage_2d<rgba16float, write>;

const SAMPLE_COUNT_SCALE = 64.0;
const VELOCITY_META_SCALE = 64.0;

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

/** 5-tap Catmull-Rom bicubic reprojection clamped against local tap extrema to suppress negative-lobe ringing. */
fn sample_catmull_rom_clamped(tex: texture_2d<f32>, smp: sampler, pos: vec2f, tex_size: vec2f) -> vec4f {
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

  let st = textureSampleLevel(tex, smp, vec2f(tc12.x, tc0.y), 0.0);
  let sl = textureSampleLevel(tex, smp, vec2f(tc0.x, tc12.y), 0.0);
  let sc = textureSampleLevel(tex, smp, vec2f(tc12.x, tc12.y), 0.0);
  let sr = textureSampleLevel(tex, smp, vec2f(tc3.x, tc12.y), 0.0);
  let sb = textureSampleLevel(tex, smp, vec2f(tc12.x, tc3.y), 0.0);

  let wt = w12.x * w0.y;
  let wl = w0.x * w12.y;
  let wc = w12.x * w12.y;
  let wr = w3.x * w12.y;
  let wb = w12.x * w3.y;

  let wsum = max(wt + wl + wc + wr + wb, 1e-5);
  let raw = (st * wt + sl * wl + sc * wc + sr * wr + sb * wb) / wsum;
  let tap_min = min(sc, min(min(st, sb), min(sl, sr)));
  let tap_max = max(sc, max(max(st, sb), max(sl, sr)));
  return max(clamp(raw, tap_min, tap_max), vec4f(0.0));
}

/** Ray-to-AABB clip pulling history along the segment toward the neighborhood center. */
fn clip_aabb(history: vec3f, center: vec3f, box_min: vec3f, box_max: vec3f) -> vec3f {
  let ray = history - center;
  let inv_ray = vec3f(
    select(1e6, 1.0 / ray.x, abs(ray.x) > 1e-6),
    select(1e6, 1.0 / ray.y, abs(ray.y) > 1e-6),
    select(1e6, 1.0 / ray.z, abs(ray.z) > 1e-6),
  );
  let t0 = (box_min - center) * inv_ray;
  let t1 = (box_max - center) * inv_ray;
  let tmax = max(t0, t1);
  let t = clamp(min(tmax.x, min(tmax.y, tmax.z)), 0.0, 1.0);
  let inside = all(history >= box_min) && all(history <= box_max);
  return select(center + ray * t, history, inside);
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
  let center_clamped = clamp(center_i, vec2i(0), render_dims - vec2i(1));

  // 3x3 neighborhood: closest-depth velocity dilation (Reversed-Z), Karis Blackman-Harris input
  // reconstruction, and blended 3x3 box + 5-tap cross YCoCg variance hull.
  var best_depth = -1.0;
  var best_px = center_clamped;
  var min_depth = 2.0;
  var max_reactive = 0.0;

  var recon_rgb = vec3f(0.0);
  var recon_w_rgb = 0.0;
  var recon_a = 0.0;
  var recon_w_a = 0.0;
  var min_rgb = vec3f(1e20);
  var max_rgb = vec3f(-1e20);

  var m1_box = vec3f(0.0);
  var m2_box = vec3f(0.0);
  var min_box = vec3f(1e20);
  var max_box = vec3f(-1e20);

  var m1_cross = vec3f(0.0);
  var m2_cross = vec3f(0.0);
  var min_cross = vec3f(1e20);
  var max_cross = vec3f(-1e20);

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
      m1_box += yc;
      m2_box += yc * yc;
      min_box = min(min_box, yc);
      max_box = max(max_box, yc);
      if (abs(dx) + abs(dy) <= 1) {
        m1_cross += yc;
        m2_cross += yc * yc;
        min_cross = min(min_cross, yc);
        max_cross = max(max_cross, yc);
      }

      // Smooth Gaussian fit to Blackman-Harris over 3x3 support with Karis HDR weight.
      let sample_pos = vec2f(sp) + 0.5 - params.jitter_px;
      let delta = sample_pos - render_pos;
      let bh = exp(-2.29 * dot(delta, delta));
      let kw = bh / (1.0 + luma(rgb));
      recon_rgb += rgb * kw;
      recon_w_rgb += kw;
      recon_a += c.a * bh;
      recon_w_a += bh;
    }
  }

  let center_col = textureLoad(src_color, center_clamped, 0);
  let center_depth = textureLoad(src_depth, center_clamped, 0);
  let curr_rgb = select(
    max(center_col.rgb, vec3f(0.0)),
    clamp(recon_rgb / max(recon_w_rgb, 1e-5), min_rgb, max_rgb),
    recon_w_rgb > 1e-5,
  );
  let curr_a = select(
    center_col.a,
    clamp(recon_a / max(recon_w_a, 1e-5), 0.0, 1.0),
    recon_w_a > 1e-5,
  );

  let mv_render = textureLoad(src_motion, best_px, 0).xy;
  let mv_display = mv_render * (params.display_size / max(params.render_size, vec2f(1.0)));
  let mv_len = length(mv_display);
  let mv_meta = saturate(mv_len / VELOCITY_META_SCALE);

  if (params.flags.x != 0u) {
    textureStore(dst_history, gid.xy, vec4f(curr_rgb, curr_a));
    textureStore(dst_meta, gid.xy, vec4f(center_depth, 1.0 / SAMPLE_COUNT_SCALE, 0.0, mv_meta));
    return;
  }

  let prev_pos = dst_pos + mv_display;
  let in_bounds = all(prev_pos >= vec2f(0.0)) && all(prev_pos <= params.display_size);
  if (!in_bounds) {
    textureStore(dst_history, gid.xy, vec4f(curr_rgb, curr_a));
    textureStore(dst_meta, gid.xy, vec4f(center_depth, 1.0 / SAMPLE_COUNT_SCALE, 0.0, mv_meta));
    return;
  }

  let hist = sample_catmull_rom_clamped(prev_history, linear_sampler, prev_pos, params.display_size);
  let prev_px = clamp(vec2i(floor(prev_pos)), vec2i(0), vec2i(dst_dims) - vec2i(1));
  let prev_m = textureLoad(prev_meta, prev_px, 0);
  let prev_depth = prev_m.r;
  let prev_samples_raw = clamp(prev_m.g * SAMPLE_COUNT_SCALE, 0.0, SAMPLE_COUNT_SCALE);
  let prev_instability = saturate(prev_m.b);
  let prev_mv_len = prev_m.a * VELOCITY_META_SCALE;

  // Depth and velocity-parallax disocclusion detection (Reversed-Z).
  let max_d = max(prev_depth, center_depth);
  let depth_diff = abs(prev_depth - center_depth);
  let depth_thresh = max(0.015, 0.12 * max_d);
  let depth_disocc = select(
    0.0,
    saturate((depth_diff - depth_thresh) / max(depth_thresh, 1e-4)),
    max_d > 1e-4,
  );
  let mv_diff = abs(mv_len - prev_mv_len);
  let mv_thresh = max(1.5, 0.45 * max(mv_len, prev_mv_len));
  let parallax_disocc = saturate((mv_diff - mv_thresh) / 4.0);
  let disocclusion = max(depth_disocc, parallax_disocc * 0.75);

  // Rounded hull combining full 3x3 box and tighter 5-tap cross variance moments.
  let mu_box = m1_box * (1.0 / 9.0);
  let mu_cross = m1_cross * 0.2;
  let mu = 0.5 * (mu_box + mu_cross);
  let sig_box = sqrt(max(m2_box * (1.0 / 9.0) - mu_box * mu_box, vec3f(0.0)));
  let sig_cross = sqrt(max(m2_cross * 0.2 - mu_cross * mu_cross, vec3f(0.0)));
  let sigma = 0.5 * (sig_box + sig_cross);
  let hull_min = 0.5 * (min_box + min_cross);
  let hull_max = 0.5 * (max_box + max_cross);

  let curr_tone = karis_forward(curr_rgb);
  let curr_yc = rgb_to_ycocg(curr_tone);
  let hist_yc = rgb_to_ycocg(karis_forward(hist.rgb));

  let center_reactive = textureLoad(src_reactive, center_clamped, 0).r;
  let reactive = max(center_reactive, max_reactive * 0.5);
  let depth_edge = saturate((best_depth - min_depth) * 16.0);
  let motion_factor = saturate(mv_len * 0.25);

  // Track sub-pixel temporal luminance oscillation to stabilize static high-contrast edges.
  let luma_delta = abs(hist_yc.x - curr_yc.x);
  let static_confidence = (1.0 - motion_factor) * (1.0 - disocclusion) * (1.0 - reactive);
  let instab_sample = saturate(luma_delta / max(sigma.x + 0.04, 0.04) - 0.65) * static_confidence;
  let instability = mix(prev_instability * (1.0 - disocclusion * 0.8), instab_sample, 0.25);

  let dynamic_factor = saturate(
    motion_factor + reactive + disocclusion + motion_factor * depth_edge * 0.35,
  );
  let gamma = mix(2.2 + instability * 0.5, 0.65, dynamic_factor);
  let lo_bound = min(min_box, hull_min);
  let hi_bound = max(max_box, hull_max);
  let box_min = clamp(mu - sigma * gamma, lo_bound, max(lo_bound, hull_min));
  let box_max = clamp(mu + sigma * gamma, min(hi_bound, hull_max), hi_bound);
  let clip_center = clamp(mu, box_min, max(box_min, box_max));
  let clipped_yc = clip_aabb(hist_yc, clip_center, box_min, box_max);

  // Jitter-proximity effective sample-count accumulation.
  let clip_dist = length(clipped_yc - hist_yc) / max(length(sigma) + 0.04, 0.04);
  let clip_reject = saturate((clip_dist - 0.15) * mix(0.2, 0.9, dynamic_factor));
  let scale_ratio = max(1.0, params.display_size.x / max(params.render_size.x, 1.0));
  let static_cap = clamp(12.0 * scale_ratio * scale_ratio, 12.0, 48.0);
  let moving_cap = clamp(5.0 * scale_ratio, 4.0, 14.0);
  let target_cap = mix(static_cap, moving_cap, motion_factor);

  var retained = prev_samples_raw;
  retained *= 1.0 - disocclusion * 0.92;
  retained *= 1.0 - reactive * 0.88;
  retained *= 1.0 - clip_reject * 0.65;
  retained = min(retained, target_cap);

  let center_delta = (vec2f(center_clamped) + 0.5 - params.jitter_px) - render_pos;
  let subpixel_hit = exp(-2.8 * dot(center_delta, center_delta));
  let sample_weight = mix(0.45, 1.35, subpixel_hit);
  let new_samples = min(retained + sample_weight, target_cap);

  let flicker_damp = 1.0 - instability * static_confidence * 0.35;
  var alpha = clamp((sample_weight / max(new_samples, 1e-4)) * flicker_damp, 0.02, 0.96);
  alpha = max(alpha, clip_reject * mix(0.08, 0.38, dynamic_factor));
  alpha = max(alpha, disocclusion * 0.92);
  alpha = mix(alpha, 0.92, reactive);

  let clipped_tone = max(ycocg_to_rgb(clipped_yc), vec3f(0.0));
  let blended_tone = mix(clipped_tone, curr_tone, alpha);
  let out_rgb = max(karis_inverse(blended_tone), vec3f(0.0));
  let out_a = clamp(mix(hist.a, curr_a, alpha), 0.0, 1.0);

  textureStore(dst_history, gid.xy, vec4f(out_rgb, out_a));
  textureStore(
    dst_meta,
    gid.xy,
    vec4f(center_depth, clamp(new_samples / SAMPLE_COUNT_SCALE, 0.0, 1.0), instability, mv_meta),
  );
}
`,
);

/** Per-frame dispatch arguments for the pure WGSL Temporal Super Resolution upscaler. */
export interface WgslTsrDispatch {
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

/** Pure WGSL Temporal Super Resolution (`tsr`) upscaler using Core-WebGPU `rgba16float` histories. */
export interface WgslTsr {
  encode(graph: GraphBuilder, dispatch: WgslTsrDispatch): GraphTexture;
  /** Begins compiling the accumulation pipeline so a fallback frame never stalls or blanks. */
  warmUp(): void;
}

/** Creates the Core-WebGPU pure WGSL Temporal Super Resolution upscaler (`tsr`). */
export function createWgslTsr(session: GpuSession, rcas?: WgslRcas): WgslTsr {
  const { device, tier } = session;
  const getAccumulatePipe = () =>
    session.pipelines.compute(`icicle.upscale.tsr.accumulate/${tier}`, {
      shader: () => tsrShader,
      descriptor: {
        label: "icicle.upscale.tsr.accumulate",
        layout: "auto",
        compute: { entryPoint: "accumulate" },
      },
    });
  const linearSampler = device.createSampler({
    label: "icicle.upscale.tsr.linear",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
  });
  const sharedRcas = rcas ?? createWgslRcas(session);

  return {
    warmUp() {
      getAccumulatePipe();
    },
    encode(graph, dispatch) {
      const accumulatePipe = getAccumulatePipe();
      const [rw, rh] = dispatch.renderSize;
      const [dw, dh] = dispatch.displaySize;
      const history = graph.history("icicle.tsrHistory", {
        format: "rgba16float",
        size: [dw, dh],
      });
      const metadata = graph.history("icicle.tsrMetadata", {
        format: "rgba16float",
        size: [dw, dh],
      });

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
      uints[8] = dispatch.resetHistory || !history.state ? 1 : 0;
      uints[9] = 0;
      uints[10] = 0;
      uints[11] = 0;

      const uniform = graph.uploadBuffer("tsrParams", data);

      const reads: Access[] = [
        [uniform, "uniform"],
        [dispatch.color, "sampled"],
        [dispatch.depth, "sampled"],
        [dispatch.motionVectors, "sampled"],
        [dispatch.reactiveMask, "sampled"],
        [history.previous, "sampled"],
        [metadata.previous, "sampled"],
      ];
      graph.computePass(
        "upscale.tsr.accumulate",
        {
          reads,
          writes: [
            [history.current, "storage"],
            [metadata.current, "storage"],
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
                { binding: 6, resource: r.texture(metadata.previous).createView() },
                { binding: 7, resource: linearSampler },
                { binding: 8, resource: r.texture(history.current).createView() },
                { binding: 9, resource: r.texture(metadata.current).createView() },
              ],
            }),
          );
          pass.dispatchWorkgroups(Math.ceil(dw / 8), Math.ceil(dh / 8));
        },
      );

      if (dispatch.sharpness <= 1e-4) {
        return history.current;
      }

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
