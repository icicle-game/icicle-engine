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
    raysPerProbe: 48,
  },
  medium: {
    cascadeCount: 2,
    sdfResolution: 64,
    probeDims: [16, 8, 16],
    baseSpacing: 1.0,
    cascadeRadii: [8, 24],
    raysPerProbe: 64,
  },
  high: {
    cascadeCount: 3,
    sdfResolution: 80,
    probeDims: [16, 8, 16],
    baseSpacing: 1.0,
    cascadeRadii: [8, 24, 72],
    raysPerProbe: 128,
  },
};

export interface DdgiOptions {
  readonly session: GpuSession;
  readonly preset?: Optional<GiPreset>;
  readonly cascadeRadii?: Optional<readonly number[]>;
}

export interface DdgiFrameParams {
  readonly cameraPos: readonly [number, number, number];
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
  /** Records `gi.ddgi_trace`, `gi.ddgi_update` and `gi.ddgi_relocate`, publishing DDGI resources. */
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

fn rotate_ray(d: vec3f) -> vec3f {
  return normalize(vec3f(
    dot(ddgi.ray_rot0.xyz, d),
    dot(ddgi.ray_rot1.xyz, d),
    dot(ddgi.ray_rot2.xyz, d),
  ));
}
`;

const traceShader = /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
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

  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let prev_min = prev_origin_i - dims / 2;
  let prev_max = prev_min + dims - vec3i(1);
  let is_new = ddgi.prev_origins[cascade].w > 0.5 || any(grid_coord < prev_min) || any(grid_coord > prev_max);

  let p_state = probes[probe_global];
  let offset = select(p_state.xyz, vec3f(0.0), is_new);
  let was_inactive = !is_new && p_state.w > 0.5;
  let active_rays = select(rays_per_probe, min(rays_per_probe, 16u), was_inactive);
  // Inactive probes trace only the first 16 rays for wake-up detection; update & relocate read the same range.
  if (ray_idx >= active_rays) { return; }

  let probe_pos = vec3f(grid_coord) * spacing + offset;
  let ray_dir = rotate_ray(spherical_fibonacci(ray_idx, rays_per_probe));
  let max_dist = spacing * f32(max(dims.x, dims.z)) * ddgi.tuning.w;

  let hit = trace_global_sdf(global_sdf, sdf_sampler, sdf_cfg, probe_pos, ray_dir, 0.02, max_dist, 48u);
  if (!hit.hit) {
    let sky = mix(ddgi.ground.rgb, ddgi.sky.rgb, saturate(ray_dir.y * 0.5 + 0.5));
    rays[idx] = vec4f(sky, max_dist);
    return;
  }

  if (hit.backface) {
    rays[idx] = vec4f(0.0, 0.0, 0.0, -0.2 * max(hit.t, 0.02));
    return;
  }

  let voxel = sdf_cfg.cascades[min(hit.cascade, max(sdf_cfg.info.x, 1u) - 1u)].w;
  let n_hit = sample_global_sdf_gradient(global_sdf, sdf_sampler, sdf_cfg, hit.position, 0.5 * voxel);
  let surf = sample_global_surface(global_surface, global_sdf, sdf_sampler, sdf_cfg, hit.position);
  let albedo = min(surf.albedo, vec3f(0.95));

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

  // Multi-bounce feedback from previous-frame DDGI irradiance using previous cascade origins.
  var indirect = vec3f(0.0);
  if (ddgi.info.z > 0u && (ddgi.info.w & 2u) == 0u && ddgi.tuning.z > 0.0) {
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
        indirect = prev.rgb * ddgi.tuning.z;
      }
    }
  }

  let radiance = (direct + indirect) * albedo + surf.emissive;
  rays[idx] = vec4f(max(radiance, vec3f(0.0)), hit.t);
}
`;

const makeUpdateShader = (distanceFormat: "rgba16float" | "rg16float") => /* wgsl */ `
import icicle_ddgi_common::{
  DdgiUniforms,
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
fn probe_is_new(cascade: u32, col: u32, row: u32) -> bool {
  if (ddgi.info.z == 0u || (ddgi.info.w & 2u) != 0u || ddgi.prev_origins[cascade].w > 0.5) {
    return true;
  }
  let dims = vec3i(ddgi.grid_dims.xyz);
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let grid_coord = ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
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
  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let is_new = probe_is_new(cascade, col, row);
  let was_inactive = !is_new && probes[probe_global].w > 0.5;
  let active_rays = select(ray_count, min(ray_count, 16u), was_inactive);
  let is_inner = lid.x >= 1u && lid.x <= 6u && lid.y >= 1u && lid.y <= 6u;

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 6.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_rad = vec3f(0.0);
    var sum_w = 0.0;
    var backfaces = 0u;
    for (var i = 0u; i < active_rays; i++) {
      let r = rays[ray_base + i];
      if (r.w < 0.0) {
        backfaces += 1u;
        continue;
      }
      let ray_dir = rotate_ray(spherical_fibonacci(i, ray_count));
      let w = max(dot(dir, ray_dir), 0.0);
      if (w > 1e-5) {
        sum_rad += r.rgb * w;
        sum_w += w;
      }
    }

    let coord = vec2u(col * ${DDGI_IRRADIANCE_TILE}u + lid.x, row * ${DDGI_IRRADIANCE_TILE}u + lid.y);
    let prev_enc = textureLoad(prev_irradiance, coord, cascade, 0).rgb;
    var out_enc = prev_enc;

    // Skip integration when too many rays hit backfaces (inside geometry), unless probe is brand new.
    let too_many_backfaces = f32(backfaces) / f32(max(active_rays, 1u)) > 0.25;
    if (sum_w > 1e-5 && (!too_many_backfaces || is_new)) {
      let linear = sum_rad / sum_w;
      let inv_gamma = 1.0 / ddgi.tuning.x;
      let new_enc = pow(max(linear, vec3f(0.0)), vec3f(inv_gamma));
      var h = select(ddgi.params.x, 0.0, is_new);
      if (!is_new) {
        let diff = abs(new_enc - prev_enc);
        let delta = max(diff.x, max(diff.y, diff.z));
        if (delta > 0.25) {
          h = max(0.0, h - 0.15);
        }
      }
      out_enc = mix(new_enc, prev_enc, h);
    } else if (is_new) {
      out_enc = vec3f(0.0);
    }
    irrad_tile[lid.y * 8u + lid.x] = out_enc;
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
  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let spacing = ddgi.cascade_origins[cascade].w;
  let max_d = 1.5 * spacing;
  let sharpness = ddgi.tuning.y;
  let is_new = probe_is_new(cascade, col, row);
  let was_inactive = !is_new && probes[probe_global].w > 0.5;
  let active_rays = select(ray_count, min(ray_count, 16u), was_inactive);
  let is_inner = lid.x >= 1u && lid.x <= 14u && lid.y >= 1u && lid.y <= 14u;

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 14.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_d = 0.0;
    var sum_d2 = 0.0;
    var sum_w = 0.0;
    for (var i = 0u; i < active_rays; i++) {
      let r = rays[ray_base + i];
      let ray_dir = rotate_ray(spherical_fibonacci(i, ray_count));
      let ndr = max(dot(dir, ray_dir), 0.0);
      let w = pow(ndr, sharpness);
      if (w > 1e-6) {
        let d = select(min(r.w, max_d), 0.0, r.w < 0.0);
        sum_d += d * w;
        sum_d2 += d * d * w;
        sum_w += w;
      }
    }

    let coord = vec2u(col * ${DDGI_DISTANCE_TILE}u + lid.x, row * ${DDGI_DISTANCE_TILE}u + lid.y);
    let prev_m = textureLoad(prev_distance, coord, cascade, 0).rg;
    var out_m = prev_m;
    if (sum_w > 1e-6) {
      let new_m = vec2f(sum_d / sum_w, sum_d2 / sum_w);
      let h = select(ddgi.params.x, 0.0, is_new);
      out_m = mix(new_m, prev_m, h);
    } else if (is_new) {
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
import icicle_ddgi_common::{DdgiUniforms, ddgi_slot_to_grid};
import icicle_ddgi_sdf::{GlobalSdfUniforms, sample_global_sdf, sample_global_sdf_gradient};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf: texture_3d<f32>;
@group(0) @binding(3) var sdf_sampler: sampler;
@group(0) @binding(4) var<storage, read> rays: array<vec4f>;
@group(0) @binding(5) var<storage, read_write> probes: array<vec4f>;
${ddgiRayDirWesl}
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
  let is_new = ddgi.prev_origins[cascade].w > 0.5 || any(grid_coord < prev_min) || any(grid_coord > prev_max);

  let p_state = probes[probe_global];
  var offset = select(p_state.xyz, vec3f(0.0), is_new);
  let was_inactive = !is_new && p_state.w > 0.5;
  let active_rays = select(ddgi.info.y, min(ddgi.info.y, 16u), was_inactive);
  let ray_base = probe_global * ddgi.info.y;
  let check_count = min(active_rays, 32u);

  var backfaces = 0u;
  var closest_back_d = 1e6;
  var closest_back_dir = vec3f(0.0);
  var closest_front_d = 1e6;
  var farthest_front_d = 0.0;
  var farthest_front_dir = vec3f(0.0);

  for (var i = 0u; i < check_count; i++) {
    let r = rays[ray_base + i];
    let dir = rotate_ray(spherical_fibonacci(i, ddgi.info.y));
    if (r.w < 0.0) {
      backfaces += 1u;
      let bd = -r.w * 5.0;
      if (bd < closest_back_d) {
        closest_back_d = bd;
        closest_back_dir = dir;
      }
    } else {
      if (r.w < closest_front_d) {
        closest_front_d = r.w;
      }
      if (r.w > farthest_front_d) {
        farthest_front_d = r.w;
        farthest_front_dir = dir;
      }
    }
  }

  let backface_ratio = f32(backfaces) / f32(max(check_count, 1u));
  let base_pos = vec3f(grid_coord) * spacing;
  let probe_pos = base_pos + offset;
  let sdf_d = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, probe_pos);
  let max_offset = 0.45 * spacing;

  if ((ddgi.info.w & 1u) != 0u) {
    if (sdf_d < 0.0 || backface_ratio > 0.25) {
      // Escape geometry using Global SDF outward gradient combined with backface direction.
      let grad = sample_global_sdf_gradient(global_sdf, sdf_sampler, sdf_cfg, probe_pos, 0.25 * spacing);
      let push = max(-sdf_d + 0.15 * spacing, min(closest_back_d, 0.25 * spacing));
      let escape_dir = select(grad, normalize(grad + closest_back_dir * 0.5), length(closest_back_dir) > 0.5);
      offset += escape_dir * min(push, 0.35 * spacing);
    } else if (closest_front_d < 0.2 * spacing && farthest_front_d > 0.3 * spacing) {
      offset += farthest_front_dir * min(0.1 * spacing, 0.2 * spacing - closest_front_d);
    } else if (closest_front_d > 0.5 * spacing && backface_ratio == 0.0) {
      // Gently drift back toward home lattice point when open.
      offset *= 0.9;
    }
    offset = clamp(offset, vec3f(-max_offset), vec3f(max_offset));
  } else {
    offset = vec3f(0.0);
  }

  let new_pos = base_pos + offset;
  let new_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, new_pos);
  let inactive = backface_ratio > 0.8 && new_sdf < -0.05 * spacing;
  probes[probe_global] = vec4f(offset, select(0.0, 1.0, inactive));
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
    hysteresis: 0.97,
    normalBias: 0.2,
    viewBias: 0.08,
    bounceIntensity: 1,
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
      { binding: 4, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 5, visibility: computeStage, buffer: { type: "storage" } },
    ],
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

    const nextOrigins: [number, number, number][] = [];
    for (let c = 0; c < 4; c++) {
      const defaultRadius = spec.cascadeRadii[c] ?? (spec.cascadeRadii[0] ?? 8) * 3 ** c;
      const radius = cascadeRadii[c] ?? defaultRadius;
      const spacing = spec.baseSpacing * 3 ** c * (radius / Math.max(defaultRadius, 1e-4));
      const ox = Math.floor(params.cameraPos[0] / spacing);
      const oy = Math.floor(params.cameraPos[1] / spacing);
      const oz = Math.floor(params.cameraPos[2] / spacing);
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
    f32[44] = 5.0; // irradiance gamma
    f32[45] = 50.0; // depth sharpness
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

    const totalRays = res.totalProbes * spec.raysPerProbe;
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

    graph.computePass(
      "gi.ddgi_relocate",
      {
        reads: [
          [uniforms, "uniform"],
          [globalSdf.uniforms, "uniform"],
          [globalSdf.sdf, "sampled"],
          [rays, "storage"],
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
            { binding: 4, resource: { buffer: r.buffer(rays) } },
            { binding: 5, resource: { buffer: r.buffer(probes) } },
          ],
        });
        pass.setPipeline(relocatePipe.pipeline);
        pass.setBindGroup(0, bg);
        pass.dispatchWorkgroups(Math.ceil(res.totalProbes / 64));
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
      uniformBuffer.destroy();
    },
  };
}
