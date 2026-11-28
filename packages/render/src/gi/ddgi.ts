import type { Optional } from "@icicle-engine/core";
import type { GpuSession, GraphBuffer, GraphBuilder, GraphTexture } from "@icicle-engine/gpu";
import type { Lighting } from "../forward-plus/forward-plus.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import {
  DDGI_DISTANCE_TILE,
  DDGI_IRRADIANCE_TILE,
  DDGI_UNIFORM_BYTES,
  ddgiBindResources,
  ddgiCommonWesl,
  deterministicRayRotation,
} from "./ddgi-binding.ts";
import type { GlobalSdfGraphHandles } from "./global-sdf.ts";
import { globalSdfWesl } from "./global-sdf.wesl.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** `DdgiUniforms` buffer for the current frame. */
    "icicle.ddgiUniforms": GraphBuffer;
    /** `rgba16float` 2D-array octahedral irradiance atlas (6x6 inner + 1px wrap border). */
    "icicle.ddgiIrradiance": GraphTexture;
    /** `rgba16float` 2D-array octahedral distance moments atlas (14x14 inner + 1px wrap border). */
    "icicle.ddgiDistance": GraphTexture;
    /** Probe state storage buffer (`vec4f(offset.xyz, state)` per probe). */
    "icicle.ddgiProbes": GraphBuffer;
  }
}

export type GiPreset = "test" | "low" | "medium" | "high";

export interface GiPresetSpec {
  readonly cascadeCount: number;
  readonly sdfResolution: number;
  readonly probeDims: readonly [number, number, number];
  readonly baseSpacing: number;
  readonly cascadeRadii: readonly number[];
  readonly raysPerProbe: number;
}

export const giPresets: Readonly<Record<GiPreset, GiPresetSpec>> = {
  test: {
    cascadeCount: 1,
    sdfResolution: 32,
    probeDims: [8, 4, 8],
    baseSpacing: 1.0,
    cascadeRadii: [8],
    raysPerProbe: 32,
  },
  low: {
    cascadeCount: 2,
    sdfResolution: 48,
    probeDims: [8, 6, 8],
    baseSpacing: 1.0,
    cascadeRadii: [8, 24],
    raysPerProbe: 96,
  },
  medium: {
    cascadeCount: 2,
    sdfResolution: 64,
    probeDims: [16, 8, 16],
    baseSpacing: 1.0,
    cascadeRadii: [8, 24],
    raysPerProbe: 128,
  },
  high: {
    cascadeCount: 3,
    sdfResolution: 80,
    probeDims: [16, 8, 16],
    baseSpacing: 1.0,
    cascadeRadii: [8, 24, 72],
    raysPerProbe: 192,
  },
};

export interface DdgiOptions {
  readonly session: GpuSession;
  readonly preset?: Optional<GiPreset>;
  readonly cascadeRadii?: Optional<readonly number[]>;
}

export interface DdgiFrameParams {
  readonly cameraPos: readonly [number, number, number];
  readonly cameraForward?: Optional<readonly [number, number, number]>;
  readonly lighting: Lighting;
  readonly frameIndex: number;
  readonly giIntensity: number;
  readonly hysteresis: number;
  readonly normalBias: number;
  readonly viewBias: number;
  readonly bounceIntensity: number;
  readonly relocationEnabled: boolean;
}

export interface DdgiGraphHandles {
  readonly uniforms: GraphBuffer;
  readonly irradiance: GraphTexture;
  readonly distance: GraphTexture;
  readonly probes: GraphBuffer;
}

export interface DdgiStats {
  readonly preset: GiPreset;
  readonly cascadeCount: number;
  readonly probeDims: readonly [number, number, number];
  readonly totalProbes: number;
  readonly raysPerProbe: number;
  readonly frameIndex: number;
}

export interface Ddgi {
  readonly preset: GiPreset;
  readonly uniformBuffer: GPUBuffer;
  readonly probeBuffer: GPUBuffer;
  readonly currentIrradiance: GPUTexture;
  readonly currentDistance: GPUTexture;
  stats(): DdgiStats;
  reconfigure(preset: GiPreset, cascadeRadii?: readonly number[]): void;
  reset(): void;
  update(params: DdgiFrameParams): void;
  /** Records `gi.ddgi_relocate`, `gi.ddgi_fallback`, `gi.ddgi_trace` and `gi.ddgi_update`, publishing DDGI resources. */
  record(
    graph: GraphBuilder,
    globalSdf: GlobalSdfGraphHandles,
    markOutputs?: boolean,
  ): DdgiGraphHandles;
  ready(): Promise<void>;
  destroy(): void;
}

const computeStage = 4;

const ddgiRayDirWesl = /* wgsl */ `
const two_pi = 6.28318530718;
const golden_ratio = 1.61803398875;

fn spherical_fibonacci(i: u32, n: u32) -> vec3f {
  let phi = two_pi * fract(f32(i) / golden_ratio);
  let cos_theta = 1.0 - (2.0 * f32(i) + 1.0) / f32(n);
  let sin_theta = sqrt(saturate(1.0 - cos_theta * cos_theta));
  return vec3f(cos(phi) * sin_theta, sin(phi) * sin_theta, cos_theta);
}

fn ddgi_hash_u32(x: u32) -> u32 {
  var h = x * 0x9e3779b9u;
  h ^= h >> 16u;
  h *= 0x85ebca6bu;
  h ^= h >> 13u;
  h *= 0xc2b2ae35u;
  h ^= h >> 16u;
  return h;
}

fn ddgi_probe_quat(grid_coord: vec3i) -> vec4f {
  let seed = ddgi_hash_u32(
    (bitcast<u32>(grid_coord.x) * 73856093u) ^
    (bitcast<u32>(grid_coord.y) * 19349663u) ^
    (bitcast<u32>(grid_coord.z) * 83492791u),
  );
  let u1 = f32(seed & 0xffffu) / 65536.0;
  let u2 = f32((seed >> 16u) & 0xffffu) / 65536.0;
  let u3 = f32(ddgi_hash_u32(seed ^ 0x6c62272eu) & 0xffffu) / 65536.0;
  let a = sqrt(max(0.0, 1.0 - u1));
  let b = sqrt(max(0.0, u1));
  let t2 = two_pi * u2;
  let t3 = two_pi * u3;
  return vec4f(a * sin(t2), a * cos(t2), b * sin(t3), b * cos(t3));
}

fn ddgi_rotate_quat(v: vec3f, q: vec4f) -> vec3f {
  let t = 2.0 * cross(q.xyz, v);
  return v + q.w * t + cross(q.xyz, t);
}

fn probe_ray_dir(ray_idx: u32, ray_count: u32, grid_coord: vec3i) -> vec3f {
  let base = spherical_fibonacci(ray_idx, ray_count);
  let per_probe = ddgi_rotate_quat(base, ddgi_probe_quat(grid_coord));
  return normalize(vec3f(
    dot(ddgi.ray_rot0.xyz, per_probe),
    dot(ddgi.ray_rot1.xyz, per_probe),
    dot(ddgi.ray_rot2.xyz, per_probe),
  ));
}
`;

const traceShader = /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_slot_to_grid,
  ddgi_select_cascade_ex,
  ddgi_sample_cascade_ex,
};
import icicle_ddgi_sdf::{
  GlobalSdfUniforms,
  trace_global_sdf,
  trace_global_sdf_shadow,
  sample_global_sdf_gradient,
  sample_global_surface,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf: texture_3d<f32>;
@group(0) @binding(3) var global_surface: texture_3d<f32>;
@group(0) @binding(4) var sdf_sampler: sampler;
@group(0) @binding(5) var prev_irradiance: texture_2d_array<f32>;
@group(0) @binding(6) var prev_distance: texture_2d_array<f32>;
@group(0) @binding(7) var ddgi_sampler: sampler;
@group(0) @binding(8) var<storage, read> probes: array<vec4f>;
@group(0) @binding(9) var<storage, read_write> rays: array<vec4f>;

const pi = 3.14159265359;
${ddgiRayDirWesl}
@compute @workgroup_size(64) fn trace(@builtin(global_invocation_id) id: vec3u) {
  let rays_per_probe = ddgi.info.y;
  let probes_per_cascade = ddgi.grid_dims.w;
  let total_probes = ddgi.info.x * probes_per_cascade;
  let total_rays = total_probes * rays_per_probe;
  let idx = id.x;
  if (idx >= total_rays) { return; }

  let probe_global = idx / rays_per_probe;
  let ray_idx = idx - probe_global * rays_per_probe;
  let p_state = probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let cascade = probe_global / probes_per_cascade;
  let local_probe = probe_global - cascade * probes_per_cascade;

  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let row = local_probe / cols;
  let col = local_probe - row * cols;
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let spacing = ddgi.cascade_origins[cascade].w;
  let min_grid = origin_i - dims / 2;
  let grid_coord = ddgi_slot_to_grid(slot, min_grid, dims);

  let probe_pos = vec3f(grid_coord) * spacing + p_state.xyz;
  let ray_dir = probe_ray_dir(ray_idx, rays_per_probe, grid_coord);
  let max_dist = spacing * f32(max(dims.x, dims.z)) * ddgi.tuning.w;

  let hit = trace_global_sdf(global_sdf, sdf_sampler, sdf_cfg, probe_pos, ray_dir, 0.02, max_dist, 48u);
  if (!hit.hit) {
    let sky = mix(ddgi.ground.rgb, ddgi.sky.rgb, saturate(ray_dir.y * 0.5 + 0.5));
    rays[idx] = vec4f(sky, max_dist);
    return;
  }

  if (hit.backface) {
    rays[idx] = vec4f(0.0, 0.0, 0.0, -max(hit.t, 0.02));
    return;
  }

  let voxel = sdf_cfg.cascades[min(hit.cascade, max(sdf_cfg.info.x, 1u) - 1u)].w;
  let n_hit = sample_global_sdf_gradient(global_sdf, sdf_sampler, sdf_cfg, hit.position, 0.5 * voxel);
  let surf = sample_global_surface(global_surface, global_sdf, sdf_sampler, sdf_cfg, hit.position);
  let albedo = min(surf.albedo, vec3f(0.9));

  // Direct sun contribution with Global SDF soft shadow visibility.
  let sun_dir = normalize(ddgi.sun_direction.xyz);
  let ndl = max(dot(n_hit, sun_dir), 0.0);
  var sun_vis = 0.0;
  if (ndl > 0.0) {
    sun_vis = trace_global_sdf_shadow(
      global_sdf,
      sdf_sampler,
      sdf_cfg,
      hit.position + n_hit * (0.75 * voxel),
      sun_dir,
      max_dist,
      16u,
    );
  }
  let direct = (ddgi.sun_color.rgb * ndl * sun_vis) / pi;

  // Energy-conserving multi-bounce feedback from previous-frame DDGI irradiance (unscaled by giIntensity).
  var indirect = vec3f(0.0);
  let bounce = min(ddgi.tuning.z, 0.9);
  if (ddgi.info.z > 0u && (ddgi.info.w & 2u) == 0u && bounce > 0.0) {
    let prev_c = ddgi_select_cascade_ex(ddgi, hit.position, true);
    if (prev_c < ddgi.info.x) {
      let prev = ddgi_sample_cascade_ex(
        ddgi,
        prev_irradiance,
        prev_distance,
        ddgi_sampler,
        &probes,
        prev_c,
        hit.position,
        n_hit,
        -ray_dir,
        n_hit,
        true,
      );
      if (prev.w > 1e-5) {
        indirect = prev.rgb * bounce;
      }
    }
  }

  let radiance = (direct + indirect) * albedo + surf.emissive;
  let ray_dist = max(hit.t + 0.5 * voxel, 0.0) + 0.05 * spacing;
  rays[idx] = vec4f(max(radiance, vec3f(0.0)), ray_dist);
}
`;

const makeUpdateShader = (distanceFormat: "rgba16float" | "rg16float") => /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_oct_decode,
  ddgi_oct_border_source,
  ddgi_slot_to_grid,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<storage, read> rays: array<vec4f>;
@group(0) @binding(2) var<storage, read> probes: array<vec4f>;
@group(0) @binding(3) var prev_irradiance: texture_2d_array<f32>;
@group(0) @binding(4) var prev_distance: texture_2d_array<f32>;
@group(0) @binding(5) var curr_irradiance: texture_storage_2d_array<rgba16float, write>;
@group(0) @binding(6) var curr_distance: texture_storage_2d_array<${distanceFormat}, write>;

var<workgroup> irrad_tile: array<vec3f, 64>;
var<workgroup> dist_tile: array<vec2f, 256>;
${ddgiRayDirWesl}
fn probe_grid_coord(cascade: u32, col: u32, row: u32) -> vec3i {
  let dims = vec3i(ddgi.grid_dims.xyz);
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  return ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
}

fn probe_is_new(cascade: u32, grid_coord: vec3i) -> bool {
  if (ddgi.info.z == 0u || (ddgi.info.w & 2u) != 0u || ddgi.prev_origins[cascade].w > 0.5) {
    return true;
  }
  let dims = vec3i(ddgi.grid_dims.xyz);
  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let prev_min = prev_origin_i - dims / 2;
  let prev_max = prev_min + dims - vec3i(1);
  return any(grid_coord < prev_min) || any(grid_coord > prev_max);
}

@compute @workgroup_size(8, 8, 1) fn update_irradiance(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let col = wg.x;
  let row = wg.y;
  let cascade = wg.z;
  if (col >= cols || row >= dims.y || cascade >= ddgi.info.x) { return; }

  let probe_global = cascade * ddgi.grid_dims.w + row * cols + col;
  let p_state = probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let grid_coord = probe_grid_coord(cascade, col, row);
  let force_reset = probe_is_new(cascade, grid_coord) || (p_state.w > 1.5 && p_state.w < 2.5);
  let is_inner = lid.x >= 1u && lid.x <= 6u && lid.y >= 1u && lid.y <= 6u;

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 6.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_rad = vec3f(0.0);
    var sum_w = 0.0;
    for (var i = 0u; i < ray_count; i++) {
      let r = rays[ray_base + i];
      if (r.w < 0.0) { continue; }
      let ray_dir = probe_ray_dir(i, ray_count, grid_coord);
      let w = max(dot(dir, ray_dir), 0.0);
      if (w > 1e-5) {
        sum_rad += r.rgb * w;
        sum_w += w;
      }
    }

    let coord = vec2u(col * ${DDGI_IRRADIANCE_TILE}u + lid.x, row * ${DDGI_IRRADIANCE_TILE}u + lid.y);
    let prev_lin = max(textureLoad(prev_irradiance, coord, cascade, 0).rgb, vec3f(0.0));
    var out_lin = prev_lin;

    if (sum_w > 1e-5) {
      let new_lin = max(sum_rad / sum_w, vec3f(0.0));
      if (force_reset) {
        out_lin = new_lin;
      } else {
        let h = ddgi.params.x;
        if (h > 0.5) {
          let prev_max = max(prev_lin.x, max(prev_lin.y, prev_lin.z));
          var delta = new_lin - prev_lin;
          let max_delta = max(abs(delta.x), max(abs(delta.y), abs(delta.z)));
          let thresh = max(prev_max * 0.25, 0.1);
          if (ddgi.info.z >= 12u && max_delta > thresh) {
            // Softly damp single-frame Monte Carlo fireflies from thin emissive strips without stalling convergence.
            delta *= (thresh + (max_delta - thresh) * 0.2) / max_delta;
          }
          // Progressive moving-average ramp over the first ~20 frames lets multi-bounce reach steady state quickly.
          let ramp = f32(ddgi.info.z) / f32(ddgi.info.z + 1u);
          let h_eff = min(max(h, 0.985), ramp);
          out_lin = max(prev_lin + delta * (1.0 - h_eff), vec3f(0.0));
        } else {
          out_lin = mix(new_lin, prev_lin, h);
        }
      }
    } else if (force_reset) {
      out_lin = vec3f(0.0);
    }
    irrad_tile[lid.y * 8u + lid.x] = out_lin;
  }

  workgroupBarrier();

  var final_val: vec3f;
  if (is_inner) {
    final_val = irrad_tile[lid.y * 8u + lid.x];
  } else {
    let src = ddgi_oct_border_source(lid.xy, ${DDGI_IRRADIANCE_TILE}u);
    final_val = irrad_tile[src.y * 8u + src.x];
  }
  let out_coord = vec2u(col * ${DDGI_IRRADIANCE_TILE}u + lid.x, row * ${DDGI_IRRADIANCE_TILE}u + lid.y);
  textureStore(curr_irradiance, out_coord, cascade, vec4f(final_val, 1.0));
}

@compute @workgroup_size(16, 16, 1) fn update_distance(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let col = wg.x;
  let row = wg.y;
  let cascade = wg.z;
  if (col >= cols || row >= dims.y || cascade >= ddgi.info.x) { return; }

  let probe_global = cascade * ddgi.grid_dims.w + row * cols + col;
  let p_state = probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let spacing = ddgi.cascade_origins[cascade].w;
  let max_d = 1.5 * spacing;
  let sharpness = ddgi.tuning.y;
  let grid_coord = probe_grid_coord(cascade, col, row);
  let force_reset = probe_is_new(cascade, grid_coord) || (p_state.w > 1.5 && p_state.w < 2.5);
  let is_inner = lid.x >= 1u && lid.x <= 14u && lid.y >= 1u && lid.y <= 14u;

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 14.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_d = 0.0;
    var sum_d2 = 0.0;
    var sum_w = 0.0;
    for (var i = 0u; i < ray_count; i++) {
      let r = rays[ray_base + i];
      let ray_dir = probe_ray_dir(i, ray_count, grid_coord);
      let ndr = max(dot(dir, ray_dir), 0.0);
      let w = pow(ndr, sharpness);
      if (w > 1e-9) {
        let d = min(abs(r.w), max_d);
        sum_d += d * w;
        sum_d2 += d * d * w;
        sum_w += w;
      }
    }

    let coord = vec2u(col * ${DDGI_DISTANCE_TILE}u + lid.x, row * ${DDGI_DISTANCE_TILE}u + lid.y);
    let prev_m = textureLoad(prev_distance, coord, cascade, 0).rg;
    var out_m = prev_m;
    if (sum_w > 1e-9) {
      let new_m = vec2f(sum_d / sum_w, sum_d2 / sum_w);
      var h = select(ddgi.params.x, 0.0, force_reset);
      if (!force_reset && h > 0.5) {
        let ramp = f32(ddgi.info.z) / f32(ddgi.info.z + 1u);
        h = min(max(h, 0.985), ramp);
      }
      out_m = mix(new_m, prev_m, h);
    } else if (force_reset) {
      out_m = vec2f(max_d, max_d * max_d);
    }
    dist_tile[lid.y * 16u + lid.x] = out_m;
  }

  workgroupBarrier();

  var final_m: vec2f;
  if (is_inner) {
    final_m = dist_tile[lid.y * 16u + lid.x];
  } else {
    let src = ddgi_oct_border_source(lid.xy, ${DDGI_DISTANCE_TILE}u);
    final_m = dist_tile[src.y * 16u + src.x];
  }
  let out_coord = vec2u(col * ${DDGI_DISTANCE_TILE}u + lid.x, row * ${DDGI_DISTANCE_TILE}u + lid.y);
  textureStore(curr_distance, out_coord, cascade, vec4f(final_m.x, final_m.y, 0.0, 1.0));
}
`;

const relocateShader = /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_slot_to_grid,
};
import icicle_ddgi_sdf::{
  GlobalSdfUniforms,
  global_sdf_select_cascade,
  sample_global_sdf,
  sample_global_sdf_gradient,
  trace_global_sdf,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf: texture_3d<f32>;
@group(0) @binding(3) var sdf_sampler: sampler;
@group(0) @binding(4) var<storage, read_write> probes: array<vec4f>;

@compute @workgroup_size(64) fn relocate(@builtin(global_invocation_id) id: vec3u) {
  let probes_per_cascade = ddgi.grid_dims.w;
  let total_probes = ddgi.info.x * probes_per_cascade;
  let probe_global = id.x;
  if (probe_global >= total_probes) { return; }

  let cascade = probe_global / probes_per_cascade;
  let local_probe = probe_global - cascade * probes_per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let row = local_probe / cols;
  let col = local_probe - row * cols;
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let spacing = ddgi.cascade_origins[cascade].w;
  let grid_coord = ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let prev_min = prev_origin_i - dims / 2;
  let prev_max = prev_min + dims - vec3i(1);
  let is_new = ddgi.info.z == 0u || (ddgi.info.w & 2u) != 0u ||
    ddgi.prev_origins[cascade].w > 0.5 || any(grid_coord < prev_min) || any(grid_coord > prev_max);

  let p_state = probes[probe_global];
  let was_active = !is_new && ddgi_probe_is_active(p_state.w);
  let prev_offset = select(vec3f(0.0), p_state.xyz, was_active);
  let base_pos = vec3f(grid_coord) * spacing;

  if (sdf_cfg.info.x == 0u) {
    probes[probe_global] = vec4f(vec3f(0.0), select(0.0, 2.0, !was_active));
    return;
  }

  let sdf_ci = global_sdf_select_cascade(sdf_cfg, base_pos, 0.5);
  let sdf_voxel = select(
    sdf_cfg.cascades[sdf_cfg.info.x - 1u].w,
    sdf_cfg.cascades[sdf_ci].w,
    sdf_ci < sdf_cfg.info.x,
  );
  let voxel_limit = 0.8 * sdf_voxel;
  let relocate_limit = 0.45 * spacing;

  if ((ddgi.info.w & 1u) == 0u) {
    let base_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos);
    if (base_sdf < -0.05 * spacing) {
      probes[probe_global] = vec4f(0.0, 0.0, 0.0, 1.0);
    } else {
      probes[probe_global] = vec4f(0.0, 0.0, 0.0, select(0.0, 2.0, !was_active));
    }
    return;
  }

  let cur_pos = base_pos + prev_offset;
  let cur_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, cur_pos);

  // Deadzone lock: active probes already clear of geometry never drift or oscillate.
  if (was_active && cur_sdf > voxel_limit) {
    probes[probe_global] = vec4f(prev_offset, 0.0);
    return;
  }
  if (!was_active && cur_sdf > voxel_limit) {
    probes[probe_global] = vec4f(0.0, 0.0, 0.0, 2.0);
    return;
  }

  let grad = sample_global_sdf_gradient(global_sdf, sdf_sampler, sdf_cfg, cur_pos, 0.5 * sdf_voxel);
  let push = max(voxel_limit * 1.15 - cur_sdf, 0.0);
  var best_offset = clamp(prev_offset + grad * push, vec3f(-relocate_limit), vec3f(relocate_limit));
  var best_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos + best_offset);

  if (best_sdf <= voxel_limit) {
    // Prefer the closest valid point on the gradient side of thin walls so probes never jump across walls outside.
    var found_same_side = false;
    var found_valid = false;
    var best_valid_dist = 1e6;
    for (var gx = 0; gx < 4; gx++) {
      let fx = (f32(gx) / 1.5 - 1.0) * relocate_limit;
      for (var gy = 0; gy < 4; gy++) {
        let fy = (f32(gy) / 1.5 - 1.0) * relocate_limit;
        for (var gz = 0; gz < 4; gz++) {
          let fz = (f32(gz) / 1.5 - 1.0) * relocate_limit;
          let try_off = vec3f(fx, fy, fz);
          let d = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos + try_off);
          let dist_from_home = length(try_off);
          let same_side = dot(try_off - prev_offset, grad) >= -0.05 * relocate_limit;
          if (d > voxel_limit) {
            if (same_side) {
              if (!found_same_side || dist_from_home < best_valid_dist) {
                found_same_side = true;
                found_valid = true;
                best_valid_dist = dist_from_home;
                best_sdf = d;
                best_offset = try_off;
              }
            } else if (!found_same_side && (!found_valid || dist_from_home < best_valid_dist)) {
              found_valid = true;
              best_valid_dist = dist_from_home;
              best_sdf = d;
              best_offset = try_off;
            }
          } else if (!found_valid && d > best_sdf) {
            best_sdf = d;
            best_offset = try_off;
          }
        }
      }
    }
  }

  if (best_sdf <= voxel_limit * 0.5) {
    probes[probe_global] = vec4f(0.0, 0.0, 0.0, 1.0);
    return;
  }

  var state = select(0.0, 2.0, !was_active);
  if (was_active) {
    let delta = best_offset - prev_offset;
    let move_dist = length(delta);
    if (move_dist > 0.25 * spacing) {
      let hit = trace_global_sdf(
        global_sdf,
        sdf_sampler,
        sdf_cfg,
        cur_pos,
        delta / move_dist,
        0.02,
        move_dist,
        16u,
      );
      if (hit.hit && hit.t < move_dist) {
        state = 2.0;
      }
    }
  }
  probes[probe_global] = vec4f(best_offset, state);
}
`;

const fallbackShader = /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_toroidal_slot,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> jfa: vec4u;
@group(0) @binding(2) var<storage, read> fb_in: array<vec4i>;
@group(0) @binding(3) var<storage, read_write> fb_out: array<vec4i>;
@group(0) @binding(4) var<storage, read_write> probes: array<vec4f>;

fn local_to_probe_index(cascade: u32, local_coord: vec3i) -> u32 {
  let dims = vec3i(ddgi.grid_dims.xyz);
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let min_grid = origin_i - dims / 2;
  let slot = ddgi_toroidal_slot(min_grid + local_coord, dims);
  let cols = u32(dims.x * dims.z);
  let col = u32(slot.x + slot.z * dims.x);
  let row = u32(slot.y);
  return cascade * ddgi.grid_dims.w + row * cols + col;
}

@compute @workgroup_size(64) fn fallback_init(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);

  let p_idx = local_to_probe_index(cascade, local_coord);
  let p_state = probes[p_idx];
  if (ddgi_probe_is_active(p_state.w)) {
    fb_out[lin] = vec4i(local_coord, 1);
  } else {
    fb_out[lin] = vec4i(0, 0, 0, 0);
  }
}

@compute @workgroup_size(64) fn fallback_step(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);
  let step = i32(jfa.x);
  let base = cascade * per_cascade;

  var best = fb_in[lin];
  var best_d2 = 0x7fffffff;
  if (best.w != 0) {
    let diff = best.xyz - local_coord;
    best_d2 = diff.x * diff.x + diff.y * diff.y + diff.z * diff.z;
  }

  for (var oz = -1; oz <= 1; oz++) {
    let nz = lz + oz * step;
    if (nz < 0 || nz >= dims.z) { continue; }
    for (var oy = -1; oy <= 1; oy++) {
      let ny = ly + oy * step;
      if (ny < 0 || ny >= dims.y) { continue; }
      for (var ox = -1; ox <= 1; ox++) {
        let nx = lx + ox * step;
        if (nx < 0 || nx >= dims.x) { continue; }
        let nb_lin = base + (u32(nz) * dy + u32(ny)) * dx + u32(nx);
        let cand = fb_in[nb_lin];
        if (cand.w == 0) { continue; }
        let diff = cand.xyz - local_coord;
        let d2 = diff.x * diff.x + diff.y * diff.y + diff.z * diff.z;
        if (d2 < best_d2) {
          best_d2 = d2;
          best = cand;
        }
      }
    }
  }
  fb_out[lin] = best;
}

@compute @workgroup_size(64) fn fallback_apply(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);

  let p_idx = local_to_probe_index(cascade, local_coord);
  let p_state = probes[p_idx];
  if (ddgi_probe_is_active(p_state.w)) { return; }

  let best = fb_in[lin];
  if (best.w == 0) {
    probes[p_idx] = vec4f(0.0, 0.0, 0.0, 3.0);
    return;
  }

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let min_grid = origin_i - dims / 2;
  let fb_slot = ddgi_toroidal_slot(min_grid + best.xyz, dims);
  let fb_col = u32(fb_slot.x + fb_slot.z * dims.x);
  let fb_row = u32(fb_slot.y);
  let fb_dist = length(vec3f(best.xyz - local_coord));
  probes[p_idx] = vec4f(f32(fb_col), f32(fb_row), fb_dist, 1.0);
}
`;

export function createDdgi(options: DdgiOptions): Ddgi {
  const { session } = options;
  const { device, tier } = session;
  const distanceFormat: "rgba16float" | "rg16float" = device.features.has("texture-formats-tier1")
    ? "rg16float"
    : "rgba16float";
  let preset: GiPreset = options.preset ?? "test";
  let spec = giPresets[preset];
  let cascadeRadii: number[] = spec.cascadeRadii.map((fallback, i) => {
    const v = options.cascadeRadii?.[i];
    return typeof v === "number" && v > 0 ? v : fallback;
  });
  let ping = 0;
  let resetPending = true;
  let frameIndex = 0;
  let params: DdgiFrameParams = {
    cameraPos: [0, 0, 0],
    lighting: {
      sunDirection: [0.4, 1, 0.3],
      sunColor: [3, 3, 3],
      sky: [0.3, 0.35, 0.4],
      ground: [0.1, 0.08, 0.06],
    },
    frameIndex: 0,
    giIntensity: 1,
    hysteresis: 0.95,
    normalBias: 0.04,
    viewBias: 0.1,
    bounceIntensity: 0.85,
    relocationEnabled: true,
  };
  let prevOrigins: [number, number, number][] = [
    [0, 0, 0],
    [0, 0, 0],
    [0, 0, 0],
    [0, 0, 0],
  ];

  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle_ddgi_common",
    edition: "2026_pre",
    modules: { "./lib.wesl": ddgiCommonWesl },
  });
  libraries.register({
    name: "icicle_ddgi_sdf",
    edition: "2026_pre",
    modules: { "./lib.wesl": globalSdfWesl },
  });
  libraries.register({
    name: "icicle_ddgi_passes",
    edition: "2026_pre",
    modules: {
      "./trace.wesl": traceShader,
      "./update.wesl": makeUpdateShader(distanceFormat),
      "./relocate.wesl": relocateShader,
      "./fallback.wesl": fallbackShader,
    },
  });

  const traceLayout = device.createBindGroupLayout({
    label: "icicle.gi.ddgiTrace",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "uniform" } },
      {
        binding: 2,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "3d" },
      },
      {
        binding: 3,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "3d" },
      },
      { binding: 4, visibility: computeStage, sampler: { type: "filtering" } },
      {
        binding: 5,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      {
        binding: 6,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      { binding: 7, visibility: computeStage, sampler: { type: "filtering" } },
      { binding: 8, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 9, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });

  const updateLayout = device.createBindGroupLayout({
    label: "icicle.gi.ddgiUpdate",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      {
        binding: 3,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      {
        binding: 4,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      {
        binding: 5,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "rgba16float", viewDimension: "2d-array" },
      },
      {
        binding: 6,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: distanceFormat, viewDimension: "2d-array" },
      },
    ],
  });

  const relocateLayout = device.createBindGroupLayout({
    label: "icicle.gi.ddgiRelocate",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "uniform" } },
      {
        binding: 2,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "3d" },
      },
      { binding: 3, visibility: computeStage, sampler: { type: "filtering" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });

  const fallbackLayout = device.createBindGroupLayout({
    label: "icicle.gi.ddgiFallback",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });
  const fallbackPipelineLayout = device.createPipelineLayout({
    bindGroupLayouts: [fallbackLayout],
  });

  const link = (root: string) => libraries.link({ root, tier, features: device.features });
  const tracePipe = session.pipelines.compute(`icicle.gi.ddgi_trace/${tier}`, {
    shader: () => link("icicle_ddgi_passes::trace"),
    descriptor: {
      label: "icicle.gi.ddgi_trace",
      layout: device.createPipelineLayout({ bindGroupLayouts: [traceLayout] }),
      compute: { entryPoint: "trace" },
    },
  });
  const updateIrradPipe = session.pipelines.compute(
    `icicle.gi.ddgi_update_irrad/${tier}/${distanceFormat}`,
    {
      shader: () => link("icicle_ddgi_passes::update"),
      descriptor: {
        label: "icicle.gi.ddgi_update_irradiance",
        layout: device.createPipelineLayout({ bindGroupLayouts: [updateLayout] }),
        compute: { entryPoint: "update_irradiance" },
      },
    },
  );
  const updateDistPipe = session.pipelines.compute(
    `icicle.gi.ddgi_update_dist/${tier}/${distanceFormat}`,
    {
      shader: () => link("icicle_ddgi_passes::update"),
      descriptor: {
        label: "icicle.gi.ddgi_update_distance",
        layout: device.createPipelineLayout({ bindGroupLayouts: [updateLayout] }),
        compute: { entryPoint: "update_distance" },
      },
    },
  );
  const relocatePipe = session.pipelines.compute(`icicle.gi.ddgi_relocate/${tier}`, {
    shader: () => link("icicle_ddgi_passes::relocate"),
    descriptor: {
      label: "icicle.gi.ddgi_relocate",
      layout: device.createPipelineLayout({ bindGroupLayouts: [relocateLayout] }),
      compute: { entryPoint: "relocate" },
    },
  });
  const fallbackInitPipe = session.pipelines.compute(`icicle.gi.ddgi_fallback_init/${tier}`, {
    shader: () => link("icicle_ddgi_passes::fallback"),
    descriptor: {
      label: "icicle.gi.ddgi_fallback_init",
      layout: fallbackPipelineLayout,
      compute: { entryPoint: "fallback_init" },
    },
  });
  const fallbackStepPipe = session.pipelines.compute(`icicle.gi.ddgi_fallback_step/${tier}`, {
    shader: () => link("icicle_ddgi_passes::fallback"),
    descriptor: {
      label: "icicle.gi.ddgi_fallback_step",
      layout: fallbackPipelineLayout,
      compute: { entryPoint: "fallback_step" },
    },
  });
  const fallbackApplyPipe = session.pipelines.compute(`icicle.gi.ddgi_fallback_apply/${tier}`, {
    shader: () => link("icicle_ddgi_passes::fallback"),
    descriptor: {
      label: "icicle.gi.ddgi_fallback_apply",
      layout: fallbackPipelineLayout,
      compute: { entryPoint: "fallback_apply" },
    },
  });

  const jfaStepBuffers = new Map<number, GPUBuffer>();
  for (const step of [1, 2, 4, 8, 16]) {
    const b = session.createBuffer({
      label: `icicle.ddgiJfaStep.${step}`,
      size: 16,
      usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
    });
    device.queue.writeBuffer(b, 0, new Uint32Array([step, 0, 0, 0]));
    jfaStepBuffers.set(step, b);
  }

  const sdfSampler = device.createSampler({
    label: "icicle.gi.sdfSampler",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
    addressModeW: "clamp-to-edge",
  });
  const ddgiSampler = ddgiBindResources(session).sampler;

  const uniformBuffer = session.createBuffer({
    label: "icicle.ddgiUniforms",
    size: DDGI_UNIFORM_BYTES,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });

  const createResources = (s: GiPresetSpec) => {
    const [dx, dy, dz] = s.probeDims;
    const cols = dx * dz;
    const rows = dy;
    const probesPerCascade = dx * dy * dz;
    const totalProbes = probesPerCascade * s.cascadeCount;
    const usage =
      GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.STORAGE_BINDING | GPUTextureUsage.COPY_SRC;
    const makePair = (
      name: string,
      tileSize: number,
      format: "rgba16float" | "rg16float",
    ): [GPUTexture, GPUTexture] => [
      session.createTexture({
        label: `icicle.ddgi.${name}.0`,
        format,
        size: [cols * tileSize, rows * tileSize, s.cascadeCount],
        usage,
      }),
      session.createTexture({
        label: `icicle.ddgi.${name}.1`,
        format,
        size: [cols * tileSize, rows * tileSize, s.cascadeCount],
        usage,
      }),
    ];
    return {
      irradiance: makePair("irradiance", DDGI_IRRADIANCE_TILE, "rgba16float"),
      distance: makePair("distance", DDGI_DISTANCE_TILE, distanceFormat),
      probes: session.createBuffer({
        label: "icicle.ddgiProbes",
        size: Math.max(16, totalProbes * 16),
        usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
      }),
      fallback: [
        session.createBuffer({
          label: "icicle.ddgiFallback.0",
          size: Math.max(16, totalProbes * 16),
          usage: GPUBufferUsage.STORAGE,
        }),
        session.createBuffer({
          label: "icicle.ddgiFallback.1",
          size: Math.max(16, totalProbes * 16),
          usage: GPUBufferUsage.STORAGE,
        }),
      ] as [GPUBuffer, GPUBuffer],
      rays: session.createBuffer({
        label: "icicle.ddgiRays",
        size: Math.max(16, totalProbes * s.raysPerProbe * 16),
        usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
      }),
      cols,
      rows,
      probesPerCascade,
      totalProbes,
    };
  };

  let res = createResources(spec);

  function writeUniforms(): void {
    const buf = new ArrayBuffer(DDGI_UNIFORM_BYTES);
    const u32 = new Uint32Array(buf);
    const f32 = new Float32Array(buf);
    const [dx, dy, dz] = spec.probeDims;
    const flags = (params.relocationEnabled ? 1 : 0) | (resetPending ? 2 : 0);
    u32[0] = spec.cascadeCount;
    u32[1] = spec.raysPerProbe;
    u32[2] = frameIndex >>> 0;
    u32[3] = flags;
    u32[4] = dx;
    u32[5] = dy;
    u32[6] = dz;
    u32[7] = res.probesPerCascade;

    const fwd = params.cameraForward ?? [0, 0, 0];
    const nextOrigins: [number, number, number][] = [];
    for (let c = 0; c < 4; c++) {
      const defaultRadius = spec.cascadeRadii[c] ?? (spec.cascadeRadii[0] ?? 8) * 3 ** c;
      const radius = cascadeRadii[c] ?? defaultRadius;
      const spacing = spec.baseSpacing * 3 ** c * (radius / Math.max(defaultRadius, 1e-4));
      const probeHalf = 0.5 * (Math.max(dx, dz) - 1) * spacing;
      // Shift cascade forward along camera view while keeping coarser cascades anchored around the camera.
      const shift =
        c === 0
          ? Math.min(0.58 * radius, 1.35 * probeHalf)
          : Math.min(0.45 * radius, 0.6 * probeHalf);
      const ox = Math.round((params.cameraPos[0] + fwd[0] * shift) / spacing);
      const oy = Math.round((params.cameraPos[1] + fwd[1] * shift * 0.5) / spacing);
      const oz = Math.round((params.cameraPos[2] + fwd[2] * shift) / spacing);
      nextOrigins.push([ox, oy, oz]);
      const oBase = 8 + c * 4;
      f32[oBase] = ox;
      f32[oBase + 1] = oy;
      f32[oBase + 2] = oz;
      f32[oBase + 3] = spacing;

      const prev = prevOrigins[c] ?? [ox, oy, oz];
      const pBase = 24 + c * 4;
      f32[pBase] = prev[0];
      f32[pBase + 1] = prev[1];
      f32[pBase + 2] = prev[2];
      f32[pBase + 3] = resetPending ? 1 : 0;
    }
    prevOrigins = nextOrigins;

    // params (words 40..43)
    f32[40] = Math.max(0, Math.min(0.99, params.hysteresis));
    f32[41] = params.normalBias;
    f32[42] = params.viewBias;
    f32[43] = params.giIntensity;
    // tuning (words 44..47)
    f32[44] = 2.0; // spatial sqrt/square blending gamma
    f32[45] = 10.0; // depth sharpness
    f32[46] = params.bounceIntensity;
    f32[47] = 1.5; // max ray distance multiplier
    // deterministic per-frame ray rotation rows (words 48..59)
    const rot = deterministicRayRotation(frameIndex);
    f32.set([rot[0], rot[1], rot[2], 0], 48);
    f32.set([rot[3], rot[4], rot[5], 0], 52);
    f32.set([rot[6], rot[7], rot[8], 0], 56);
    // lighting (words 60..75)
    const { sunDirection, sunColor, sky, ground } = params.lighting;
    f32.set([sunDirection[0], sunDirection[1], sunDirection[2], 0], 60);
    f32.set([sunColor[0], sunColor[1], sunColor[2], 0], 64);
    f32.set([sky[0], sky[1], sky[2], 0], 68);
    f32.set([ground[0], ground[1], ground[2], 0], 72);

    device.queue.writeBuffer(uniformBuffer, 0, buf);
    resetPending = false;
  }

  function record(
    graph: GraphBuilder,
    globalSdf: GlobalSdfGraphHandles,
    markOutputs = false,
  ): DdgiGraphHandles {
    writeUniforms();
    const prevIdx = ping;
    const currIdx = 1 - ping;
    ping = currIdx;

    const uniforms = graph.importBuffer("icicle.ddgiUniforms", uniformBuffer);
    const probes = graph.importBuffer("icicle.ddgiProbes", res.probes);
    const rays = graph.importBuffer("icicle.ddgiRays", res.rays);
    const prevIrrad = graph.importTexture(
      "icicle.ddgiPrevIrradiance",
      res.irradiance[prevIdx] as GPUTexture,
    );
    const prevDist = graph.importTexture(
      "icicle.ddgiPrevDistance",
      res.distance[prevIdx] as GPUTexture,
    );
    const currIrrad = graph.importTexture(
      "icicle.ddgiIrradiance",
      res.irradiance[currIdx] as GPUTexture,
    );
    const currDist = graph.importTexture(
      "icicle.ddgiDistance",
      res.distance[currIdx] as GPUTexture,
    );

    const probeGroups = Math.ceil(res.totalProbes / 64);
    const totalRays = res.totalProbes * spec.raysPerProbe;

    // 1) Deterministic Global SDF probe classification and relocation (before trace/update).
    graph.computePass(
      "gi.ddgi_relocate",
      {
        reads: [
          [uniforms, "uniform"],
          [globalSdf.uniforms, "uniform"],
          [globalSdf.sdf, "sampled"],
        ],
        writes: [[probes, "storage"]],
      },
      (pass, r) => {
        if (!relocatePipe.pipeline) return;
        const bg = device.createBindGroup({
          label: "icicle.gi.ddgiRelocate",
          layout: relocateLayout,
          entries: [
            { binding: 0, resource: { buffer: r.buffer(uniforms) } },
            { binding: 1, resource: { buffer: r.buffer(globalSdf.uniforms) } },
            { binding: 2, resource: r.texture(globalSdf.sdf).createView() },
            { binding: 3, resource: sdfSampler },
            { binding: 4, resource: { buffer: r.buffer(probes) } },
          ],
        });
        pass.setPipeline(relocatePipe.pipeline);
        pass.setBindGroup(0, bg);
        pass.dispatchWorkgroups(probeGroups);
      },
    );

    // 2) Lightweight 3D Jump Flood to map every inactive probe to the nearest active probe in its cascade.
    graph.computePass(
      "gi.ddgi_fallback",
      {
        reads: [[uniforms, "uniform"]],
        writes: [[probes, "storage"]],
      },
      (pass, r) => {
        if (
          !fallbackInitPipe.pipeline ||
          !fallbackStepPipe.pipeline ||
          !fallbackApplyPipe.pipeline
        ) {
          return;
        }
        const uBuf = r.buffer(uniforms);
        const pBuf = r.buffer(probes);
        const makeBg = (step: number, src: GPUBuffer, dst: GPUBuffer) =>
          device.createBindGroup({
            label: `icicle.gi.ddgiFallback.${step}`,
            layout: fallbackLayout,
            entries: [
              { binding: 0, resource: { buffer: uBuf } },
              { binding: 1, resource: { buffer: jfaStepBuffers.get(step) as GPUBuffer } },
              { binding: 2, resource: { buffer: src } },
              { binding: 3, resource: { buffer: dst } },
              { binding: 4, resource: { buffer: pBuf } },
            ],
          });

        pass.setPipeline(fallbackInitPipe.pipeline);
        pass.setBindGroup(0, makeBg(1, res.fallback[1], res.fallback[0]));
        pass.dispatchWorkgroups(probeGroups);

        const maxDim = Math.max(spec.probeDims[0], spec.probeDims[1], spec.probeDims[2]);
        const steps = maxDim > 8 ? [8, 4, 2, 1] : [4, 2, 1];
        let cur = 0;
        pass.setPipeline(fallbackStepPipe.pipeline);
        for (const step of steps) {
          const next = 1 - cur;
          pass.setBindGroup(
            0,
            makeBg(step, res.fallback[cur] as GPUBuffer, res.fallback[next] as GPUBuffer),
          );
          pass.dispatchWorkgroups(probeGroups);
          cur = next;
        }

        pass.setPipeline(fallbackApplyPipe.pipeline);
        pass.setBindGroup(
          0,
          makeBg(1, res.fallback[cur] as GPUBuffer, res.fallback[1 - cur] as GPUBuffer),
        );
        pass.dispatchWorkgroups(probeGroups);
      },
    );

    // 3) Ray trace active probes from their up-to-date positions.
    graph.computePass(
      "gi.ddgi_trace",
      {
        reads: [
          [uniforms, "uniform"],
          [globalSdf.uniforms, "uniform"],
          [globalSdf.sdf, "sampled"],
          [globalSdf.surface, "sampled"],
          [prevIrrad, "sampled"],
          [prevDist, "sampled"],
          [probes, "storage"],
        ],
        writes: [[rays, "storage"]],
      },
      (pass, r) => {
        if (!tracePipe.pipeline) return;
        const bg = device.createBindGroup({
          label: "icicle.gi.ddgiTrace",
          layout: traceLayout,
          entries: [
            { binding: 0, resource: { buffer: r.buffer(uniforms) } },
            { binding: 1, resource: { buffer: r.buffer(globalSdf.uniforms) } },
            { binding: 2, resource: r.texture(globalSdf.sdf).createView() },
            { binding: 3, resource: r.texture(globalSdf.surface).createView() },
            { binding: 4, resource: sdfSampler },
            { binding: 5, resource: r.texture(prevIrrad).createView({ dimension: "2d-array" }) },
            { binding: 6, resource: r.texture(prevDist).createView({ dimension: "2d-array" }) },
            { binding: 7, resource: ddgiSampler },
            { binding: 8, resource: { buffer: r.buffer(probes) } },
            { binding: 9, resource: { buffer: r.buffer(rays) } },
          ],
        });
        pass.setPipeline(tracePipe.pipeline);
        pass.setBindGroup(0, bg);
        pass.dispatchWorkgroups(Math.ceil(totalRays / 64));
      },
    );

    // 4) Update linear irradiance and Chebyshev distance moments for active probes.
    graph.computePass(
      "gi.ddgi_update",
      {
        reads: [
          [uniforms, "uniform"],
          [rays, "storage"],
          [probes, "storage"],
          [prevIrrad, "sampled"],
          [prevDist, "sampled"],
        ],
        writes: [
          [currIrrad, "storage"],
          [currDist, "storage"],
        ],
      },
      (pass, r) => {
        if (!updateIrradPipe.pipeline || !updateDistPipe.pipeline) return;
        const bg = device.createBindGroup({
          label: "icicle.gi.ddgiUpdate",
          layout: updateLayout,
          entries: [
            { binding: 0, resource: { buffer: r.buffer(uniforms) } },
            { binding: 1, resource: { buffer: r.buffer(rays) } },
            { binding: 2, resource: { buffer: r.buffer(probes) } },
            { binding: 3, resource: r.texture(prevIrrad).createView({ dimension: "2d-array" }) },
            { binding: 4, resource: r.texture(prevDist).createView({ dimension: "2d-array" }) },
            { binding: 5, resource: r.texture(currIrrad).createView({ dimension: "2d-array" }) },
            { binding: 6, resource: r.texture(currDist).createView({ dimension: "2d-array" }) },
          ],
        });
        pass.setBindGroup(0, bg);
        pass.setPipeline(updateIrradPipe.pipeline);
        pass.dispatchWorkgroups(res.cols, res.rows, spec.cascadeCount);
        pass.setPipeline(updateDistPipe.pipeline);
        pass.dispatchWorkgroups(res.cols, res.rows, spec.cascadeCount);
      },
    );

    graph.publish("icicle.ddgiUniforms", uniforms);
    graph.publish("icicle.ddgiIrradiance", currIrrad);
    graph.publish("icicle.ddgiDistance", currDist);
    graph.publish("icicle.ddgiProbes", probes);
    if (markOutputs) {
      graph.output(currIrrad);
      graph.output(currDist);
      graph.output(probes);
    }
    return { uniforms, irradiance: currIrrad, distance: currDist, probes };
  }

  function destroyResources(): void {
    res.irradiance[0].destroy();
    res.irradiance[1].destroy();
    res.distance[0].destroy();
    res.distance[1].destroy();
    res.probes.destroy();
    res.fallback[0].destroy();
    res.fallback[1].destroy();
    res.rays.destroy();
  }

  return {
    get preset() {
      return preset;
    },
    uniformBuffer,
    get probeBuffer() {
      return res.probes;
    },
    get currentIrradiance() {
      return res.irradiance[ping] as GPUTexture;
    },
    get currentDistance() {
      return res.distance[ping] as GPUTexture;
    },
    stats() {
      return {
        preset,
        cascadeCount: spec.cascadeCount,
        probeDims: spec.probeDims,
        totalProbes: res.totalProbes,
        raysPerProbe: spec.raysPerProbe,
        frameIndex,
      };
    },
    reconfigure(nextPreset, nextRadii) {
      const nextSpec = giPresets[nextPreset];
      const resolvedRadii = nextSpec.cascadeRadii.map((fallback, i) => {
        const v = nextRadii?.[i];
        return typeof v === "number" && v > 0 ? v : fallback;
      });
      const radiiChanged =
        resolvedRadii.length !== cascadeRadii.length ||
        resolvedRadii.some((v, i) => v !== cascadeRadii[i]);
      if (nextPreset === preset && !radiiChanged) return;
      cascadeRadii = resolvedRadii;
      if (nextPreset !== preset) {
        preset = nextPreset;
        spec = nextSpec;
        destroyResources();
        res = createResources(spec);
        ping = 0;
      }
      resetPending = true;
    },
    reset() {
      resetPending = true;
    },
    update(next) {
      params = next;
      frameIndex = next.frameIndex;
    },
    record,
    async ready() {
      await session.pipelines.ready();
    },
    destroy() {
      destroyResources();
      for (const b of jfaStepBuffers.values()) b.destroy();
      uniformBuffer.destroy();
    },
  };
}
