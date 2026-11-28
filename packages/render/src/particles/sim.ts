import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  FrameFeature,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
} from "@icicle-engine/gpu";
import { globalSdfWesl } from "../gi/global-sdf.wesl.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import {
  bakeColorCurve,
  bakeSizeCurve,
  type VfxBlendMode,
  type VfxCollisionMode,
  type VfxEmitter,
  type VfxLocalForceKind,
  type VfxRenderMode,
  type VfxShapeKind,
  type VfxSubEmitterTrigger,
} from "./vfx-asset.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** Pooled 64B GPU particle attribute records (`array<Particle>`). */
    "icicle.particlePool": GraphBuffer;
    /** Merged DeadList / AliveA / AliveB index pool (`array<u32>`). */
    "icicle.particleLists": GraphBuffer;
    /** Per-emitter 64B atomic simulation counters (`array<EmitterCounters>`). */
    "icicle.particleCounters": GraphBuffer;
    /** Per-emitter 64B indirect dispatch & draw argument records. */
    "icicle.particleIndirect": GraphBuffer;
    /** Per-emitter 640B packed simulation & rendering config records (`array<EmitterGpuConfig>`). */
    "icicle.particleConfigs": GraphBuffer;
    /** Primary 3D View depth texture carried across frames for screen-space particle collision. */
    "icicle.particleDepthHistory": GraphTexture;
  }
}

export const PARTICLE_BYTES = 64;
export const EMITTER_COUNTER_BYTES = 64;
export const EMITTER_INDIRECT_BYTES = 64;
export const EMITTER_CONFIG_BYTES = 640;
export const FORCE_FIELD_BYTES = 64;
export const SUB_EMITTER_EVENT_BYTES = 48;
export const MAX_FORCE_FIELDS = 64;
export const EVENTS_PER_EMITTER = 256;
export const EMITTER_DISPATCH_STRIDE = 256;

const WORKGROUP_SIZE = 64;
const computeStage = 4;

const FLAG_LOCAL_SPACE = 1 << 0;
const FLAG_ALIGN_TO_VELOCITY = 1 << 1;
const FLAG_KILL_ON_HIT = 1 << 2;
const FLAG_INHERIT_COLOR = 1 << 3;
const FLAG_IS_RIBBON = 1 << 4;
const FLAG_HAS_COLOR_B = 1 << 5;

const SHAPE_INDEX: Record<VfxShapeKind, number> = {
  point: 0,
  sphere: 1,
  hemisphere: 2,
  box: 3,
  cone: 4,
  circle: 5,
  ring: 6,
};

const LOCAL_FORCE_INDEX: Record<VfxLocalForceKind, number> = {
  none: 0,
  attractor: 1,
  vortex: 2,
};

const COLLISION_INDEX: Record<VfxCollisionMode, number> = {
  none: 0,
  plane: 1,
  depthBuffer: 2,
  globalSdf: 3,
};

export const RENDER_MODE_INDEX: Record<VfxRenderMode, number> = {
  billboard: 0,
  stretchedBillboard: 1,
  horizontalBillboard: 2,
  ribbon: 3,
  mesh: 4,
};

const BLEND_INDEX: Record<VfxBlendMode, number> = {
  premultiplied: 0,
  alpha: 1,
  additive: 2,
};

const FORCE_KIND_INDEX = {
  wind: 0,
  attractor: 1,
  repulsor: 2,
  vortex: 3,
  turbulence: 4,
} as const;

const FORCE_SHAPE_INDEX = {
  global: 0,
  sphere: 1,
  box: 2,
} as const;

/** Shared WGSL structs, PRNG, curve evaluation, and 3D Curl Noise used by particle compute & render passes. */
export const particleCommonWesl: string = /* wgsl */ `
const PARTICLE_FLAG_LOCAL_SPACE = ${FLAG_LOCAL_SPACE}u;
const PARTICLE_FLAG_ALIGN_TO_VELOCITY = ${FLAG_ALIGN_TO_VELOCITY}u;
const PARTICLE_FLAG_KILL_ON_HIT = ${FLAG_KILL_ON_HIT}u;
const PARTICLE_FLAG_INHERIT_COLOR = ${FLAG_INHERIT_COLOR}u;
const PARTICLE_FLAG_IS_RIBBON = ${FLAG_IS_RIBBON}u;
const PARTICLE_FLAG_HAS_COLOR_B = ${FLAG_HAS_COLOR_B}u;

struct Particle {
  pos_age: vec4f,
  vel_life: vec4f,
  color: vec4f,
  size: f32,
  rotation: f32,
  angular_vel: f32,
  seed_ribbon: u32,
}

struct EmitterCounters {
  alive_in: u32,
  ping_pong: u32,
  actual_spawn: u32,
  write_start: u32,
  alive_out: atomic<u32>,
  dead_top: atomic<u32>,
  event_count: atomic<u32>,
  ring_head: u32,
  pad0: u32,
  pad1: u32,
  pad2: u32,
  pad3: u32,
  pad4: u32,
  pad5: u32,
  pad6: u32,
  pad7: u32,
}

struct EmitterCountersRead {
  alive_in: u32,
  ping_pong: u32,
  actual_spawn: u32,
  write_start: u32,
  alive_out: u32,
  dead_top: u32,
  event_count: u32,
  ring_head: u32,
  pad0: u32,
  pad1: u32,
  pad2: u32,
  pad3: u32,
  pad4: u32,
  pad5: u32,
  pad6: u32,
  pad7: u32,
}

struct EmitterIndirectArgs {
  // byte 0: dispatchWorkgroupsIndirect for simulate
  sim_x: u32,
  sim_y: u32,
  sim_z: u32,
  pad_sim: u32,
  // byte 16: drawIndirect for rendering
  draw_vertex_count: u32,
  draw_instance_count: u32,
  draw_first_vertex: u32,
  draw_first_instance: u32,
  // byte 32: dispatchWorkgroupsIndirect for spawn
  spawn_x: u32,
  spawn_y: u32,
  spawn_z: u32,
  pad_spawn: u32,
  pad0: u32,
  pad1: u32,
  pad2: u32,
  pad3: u32,
}

struct SubEmitterEvent {
  pos_seed: vec4f,
  vel_type: vec4f,
  color: vec4f,
}

struct ForceFieldGpu {
  pos_strength: vec4f,
  dir_radius: vec4f,
  extents_falloff: vec4f,
  field_params: vec4f,
}

struct EmitterGpuConfig {
  world0: vec4f,
  world1: vec4f,
  world2: vec4f,
  pool: vec4u,
  spawn_u: vec4u,
  child_slots: vec4u,
  child_meta: vec4u,
  render_u: vec4u,
  shape_meta: vec4u,
  shape_params: vec4f,
  shape_extents: vec4f,
  shape_offset: vec4f,
  init_life_speed: vec4f,
  init_size_rot: vec4f,
  init_ang_fb: vec4f,
  init_vel_bias: vec4f,
  init_color_a: vec4f,
  init_color_b: vec4f,
  gravity_turb: vec4f,
  turb_fb: vec4f,
  local_force_pos: vec4f,
  local_force_axis: vec4f,
  collision_plane: vec4f,
  collision_params: vec4f,
  render_params: vec4f,
  size_curve: array<vec4f, 4>,
  color_curve_t: array<vec4f, 2>,
  color_curve_rgba: array<vec4f, 8>,
  extra_params: vec4f,
}

fn pcg_hash(v: u32) -> u32 {
  let state = v * 747796405u + 2891336453u;
  let word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
  return (word >> 22u) ^ word;
}

fn rand_u32(seed: u32, seq: u32, channel: u32) -> u32 {
  return pcg_hash(pcg_hash(seed ^ (seq * 0x9e3779b9u)) ^ (channel * 0x85ebca6bu));
}

fn rand_f32(seed: u32, seq: u32, channel: u32) -> f32 {
  return f32(rand_u32(seed, seq, channel) >> 8u) * (1.0 / 16777216.0);
}

fn size_stop(cfg: EmitterGpuConfig, idx: u32) -> vec2f {
  let v = cfg.size_curve[idx >> 1u];
  return select(v.xy, v.zw, (idx & 1u) != 0u);
}

fn sample_size_curve(cfg: EmitterGpuConfig, u: f32) -> f32 {
  let count = cfg.render_u.w & 0xffu;
  if (count <= 1u) { return size_stop(cfg, 0u).y; }
  let t = saturate(u);
  var prev = size_stop(cfg, 0u);
  if (t <= prev.x) { return prev.y; }
  for (var i = 1u; i < 8u; i++) {
    if (i >= count) { break; }
    let cur = size_stop(cfg, i);
    if (t <= cur.x) {
      let span = max(cur.x - prev.x, 1e-6);
      return mix(prev.y, cur.y, saturate((t - prev.x) / span));
    }
    prev = cur;
  }
  return prev.y;
}

fn color_stop_t(cfg: EmitterGpuConfig, idx: u32) -> f32 {
  let v = cfg.color_curve_t[idx >> 2u];
  let rem = idx & 3u;
  if (rem == 0u) { return v.x; }
  if (rem == 1u) { return v.y; }
  if (rem == 2u) { return v.z; }
  return v.w;
}

fn sample_color_curve(cfg: EmitterGpuConfig, u: f32) -> vec4f {
  let count = (cfg.render_u.w >> 8u) & 0xffu;
  if (count <= 1u) { return cfg.color_curve_rgba[0]; }
  let t = saturate(u);
  var prev_t = color_stop_t(cfg, 0u);
  var prev_c = cfg.color_curve_rgba[0];
  if (t <= prev_t) { return prev_c; }
  for (var i = 1u; i < 8u; i++) {
    if (i >= count) { break; }
    let cur_t = color_stop_t(cfg, i);
    let cur_c = cfg.color_curve_rgba[i];
    if (t <= cur_t) {
      let span = max(cur_t - prev_t, 1e-6);
      return mix(prev_c, cur_c, saturate((t - prev_t) / span));
    }
    prev_t = cur_t;
    prev_c = cur_c;
  }
  return prev_c;
}

fn transform_point(cfg: EmitterGpuConfig, p: vec3f) -> vec3f {
  let q = vec4f(p, 1.0);
  return vec3f(dot(cfg.world0, q), dot(cfg.world1, q), dot(cfg.world2, q));
}

fn transform_vector(cfg: EmitterGpuConfig, v: vec3f) -> vec3f {
  return vec3f(dot(cfg.world0.xyz, v), dot(cfg.world1.xyz, v), dot(cfg.world2.xyz, v));
}

fn inv_transform_vector(cfg: EmitterGpuConfig, v: vec3f) -> vec3f {
  let r0 = cfg.world0.xyz;
  let r1 = cfg.world1.xyz;
  let r2 = cfg.world2.xyz;
  let c0 = cross(r1, r2);
  let c1 = cross(r2, r0);
  let c2 = cross(r0, r1);
  let det = dot(r0, c0);
  if (abs(det) < 1e-8) { return v; }
  return (c0 * v.x + c1 * v.y + c2 * v.z) / det;
}

fn inv_transform_point(cfg: EmitterGpuConfig, p: vec3f) -> vec3f {
  let q = p - vec3f(cfg.world0.w, cfg.world1.w, cfg.world2.w);
  return inv_transform_vector(cfg, q);
}

fn hash3(p: vec3i) -> f32 {
  let h = pcg_hash(u32(p.x) * 374761393u + u32(p.y) * 668265263u + u32(p.z) * 2147483647u);
  return f32(h >> 8u) * (1.0 / 16777216.0) * 2.0 - 1.0;
}

fn value_noise_3d(p: vec3f) -> f32 {
  let i = vec3i(floor(p));
  let f = fract(p);
  let u = f * f * (3.0 - 2.0 * f);
  let n000 = hash3(i + vec3i(0, 0, 0));
  let n100 = hash3(i + vec3i(1, 0, 0));
  let n010 = hash3(i + vec3i(0, 1, 0));
  let n110 = hash3(i + vec3i(1, 1, 0));
  let n001 = hash3(i + vec3i(0, 0, 1));
  let n101 = hash3(i + vec3i(1, 0, 1));
  let n011 = hash3(i + vec3i(0, 1, 1));
  let n111 = hash3(i + vec3i(1, 1, 1));
  let nx00 = mix(n000, n100, u.x);
  let nx10 = mix(n010, n110, u.x);
  let nx01 = mix(n001, n101, u.x);
  let nx11 = mix(n011, n111, u.x);
  return mix(mix(nx00, nx10, u.y), mix(nx01, nx11, u.y), u.z);
}

fn curl_potential(p: vec3f) -> vec3f {
  return vec3f(
    value_noise_3d(p),
    value_noise_3d(p + vec3f(31.416, 17.321, 53.719)),
    value_noise_3d(p + vec3f(73.156, 91.283, 19.637)),
  );
}

fn curl_noise_3d(p: vec3f) -> vec3f {
  let e = 0.01;
  let inv = 0.5 / e;
  let dx = (curl_potential(p + vec3f(e, 0.0, 0.0)) - curl_potential(p - vec3f(e, 0.0, 0.0))) * inv;
  let dy = (curl_potential(p + vec3f(0.0, e, 0.0)) - curl_potential(p - vec3f(0.0, e, 0.0))) * inv;
  let dz = (curl_potential(p + vec3f(0.0, 0.0, e)) - curl_potential(p - vec3f(0.0, 0.0, e))) * inv;
  return vec3f(dy.z - dz.y, dz.x - dx.z, dx.y - dy.x);
}
`;

/** Compute shader for prepare_spawn, prepare_sim, finalize_indirect (direct dispatch, writes indirectArgs). */
const controlWesl = /* wgsl */ `
import icicle_particles_common::{
  Particle, EmitterCounters, EmitterIndirectArgs, EmitterGpuConfig, PARTICLE_FLAG_IS_RIBBON
};

struct ControlUniform {
  emitter_count: u32,
  target_depth: u32,
  pad0: u32,
  pad1: u32,
}

@group(0) @binding(0) var<uniform> ctrl: ControlUniform;
@group(0) @binding(1) var<storage, read> configs: array<EmitterGpuConfig>;
@group(0) @binding(2) var<storage, read> particles: array<Particle>;
@group(0) @binding(3) var<storage, read_write> counters: array<EmitterCounters>;
@group(0) @binding(4) var<storage, read_write> indirect: array<EmitterIndirectArgs>;

@compute @workgroup_size(${WORKGROUP_SIZE}) fn prepare_spawn(@builtin(global_invocation_id) id: vec3u) {
  let e = id.x;
  if (e >= ctrl.emitter_count) { return; }
  let cfg = configs[e];
  let cap = cfg.pool.y;
  if (cap == 0u || u32(cfg.extra_params.w) != ctrl.target_depth) { return; }

  let cpu_req = cfg.spawn_u.x;
  let ev_cap = u32(cfg.shape_offset.w);
  let ev_req = min(atomicLoad(&counters[e].event_count), ev_cap);
  let total_req = cpu_req + ev_req;
  let is_ribbon = (cfg.pool.z & PARTICLE_FLAG_IS_RIBBON) != 0u;

  var actual = 0u;
  if (is_ribbon) {
    actual = min(total_req, cap);
    let old_head = counters[e].ring_head;
    let old_count = counters[e].alive_in;
    let combined = old_count + actual;
    var new_head = old_head;
    var new_count = combined;
    if (combined > cap) {
      new_head = (old_head + (combined - cap)) % cap;
      new_count = cap;
    }
    counters[e].write_start = (old_head + old_count) % cap;
    counters[e].ring_head = new_head;
    counters[e].alive_in = new_count;
  } else {
    let old_top = atomicLoad(&counters[e].dead_top);
    actual = min(total_req, old_top);
    atomicStore(&counters[e].dead_top, old_top - actual);
    let old_alive = counters[e].alive_in;
    counters[e].write_start = old_alive;
    counters[e].alive_in = old_alive + actual;
  }
  counters[e].actual_spawn = actual;
  indirect[e].spawn_x = (actual + ${WORKGROUP_SIZE - 1}u) / ${WORKGROUP_SIZE}u;
  indirect[e].spawn_y = 1u;
  indirect[e].spawn_z = 1u;
}

@compute @workgroup_size(${WORKGROUP_SIZE}) fn prepare_sim(@builtin(global_invocation_id) id: vec3u) {
  let e = id.x;
  if (e >= ctrl.emitter_count) { return; }
  let cfg = configs[e];
  if (cfg.pool.y == 0u || u32(cfg.extra_params.w) != ctrl.target_depth) { return; }

  atomicStore(&counters[e].event_count, 0u);
  atomicStore(&counters[e].alive_out, 0u);
  let count = counters[e].alive_in;
  indirect[e].sim_x = (count + ${WORKGROUP_SIZE - 1}u) / ${WORKGROUP_SIZE}u;
  indirect[e].sim_y = 1u;
  indirect[e].sim_z = 1u;
}

@compute @workgroup_size(${WORKGROUP_SIZE}) fn finalize_indirect(@builtin(global_invocation_id) id: vec3u) {
  let e = id.x;
  if (e >= ctrl.emitter_count) { return; }
  let cfg = configs[e];
  let cap = cfg.pool.y;
  if (cap == 0u) {
    indirect[e].draw_vertex_count = 0u;
    indirect[e].draw_instance_count = 0u;
    indirect[e].draw_first_vertex = 0u;
    indirect[e].draw_first_instance = 0u;
    return;
  }

  let is_ribbon = (cfg.pool.z & PARTICLE_FLAG_IS_RIBBON) != 0u;
  if (is_ribbon) {
    var head = counters[e].ring_head;
    var count = counters[e].alive_in;
    let base = cfg.pool.x;
    for (var k = 0u; k < cap; k++) {
      if (count == 0u) { break; }
      let p = particles[base + head];
      if (p.pos_age.w < p.vel_life.w) { break; }
      head = (head + 1u) % cap;
      count -= 1u;
    }
    counters[e].ring_head = head;
    counters[e].alive_in = count;
    atomicStore(&counters[e].alive_out, count);
    indirect[e].draw_vertex_count = 6u;
    indirect[e].draw_instance_count = select(0u, count - 1u, count > 1u);
    indirect[e].draw_first_vertex = 0u;
    indirect[e].draw_first_instance = 0u;
  } else {
    let alive = atomicLoad(&counters[e].alive_out);
    counters[e].ping_pong = counters[e].ping_pong ^ 1u;
    counters[e].alive_in = alive;
    let clusters = max(cfg.render_u.z, 1u);
    indirect[e].draw_vertex_count = cfg.render_u.y;
    indirect[e].draw_instance_count = alive * clusters;
    indirect[e].draw_first_vertex = 0u;
    indirect[e].draw_first_instance = 0u;
  }
}
`;

/** Compute shader for init_dead, spawn, and simulate (6 storage buffers total <= WebGPU limit of 8). */
const simWesl = /* wgsl */ `
import icicle_particles_common::{
  Particle, EmitterCounters, SubEmitterEvent, ForceFieldGpu, EmitterGpuConfig,
  PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_KILL_ON_HIT, PARTICLE_FLAG_INHERIT_COLOR,
  PARTICLE_FLAG_IS_RIBBON, PARTICLE_FLAG_HAS_COLOR_B,
  pcg_hash, rand_f32, transform_point, transform_vector, inv_transform_point, inv_transform_vector, curl_noise_3d
};
import icicle_global_sdf::{GlobalSdfUniforms, sample_global_sdf, sample_global_sdf_gradient};

struct SimFrameUniform {
  emitter_count: u32,
  force_field_count: u32,
  pad0: u32,
  pad1: u32,
}

struct DispatchEmitterUniform {
  emitter_index: u32,
  pad0: u32,
  pad1: u32,
  pad2: u32,
}

struct DepthCollisionUniform {
  prev_clip_from_world: mat4x4f,
  prev_world_from_clip: mat4x4f,
  prev_camera_pos_valid: vec4f,
  dims_params: vec4f,
  prev_camera_fwd: vec4f,
}

@group(0) @binding(0) var<uniform> sim_frame: SimFrameUniform;
@group(0) @binding(1) var<storage, read> configs: array<EmitterGpuConfig>;
@group(0) @binding(2) var<storage, read> force_fields: array<ForceFieldGpu>;
@group(0) @binding(3) var<storage, read_write> particles: array<Particle>;
@group(0) @binding(4) var<storage, read_write> lists: array<u32>;
@group(0) @binding(5) var<storage, read_write> counters: array<EmitterCounters>;
@group(0) @binding(6) var<storage, read_write> events: array<SubEmitterEvent>;

@group(1) @binding(0) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(1) @binding(1) var global_sdf_tex: texture_3d<f32>;
@group(1) @binding(2) var global_sdf_sampler: sampler;

@group(2) @binding(0) var<uniform> dispatch_em: DispatchEmitterUniform;

@group(3) @binding(0) var<uniform> depth_col: DepthCollisionUniform;
@group(3) @binding(1) var prev_depth: texture_depth_2d;

fn unproject_depth(px: vec2i, z: f32, dims: vec2f) -> vec3f {
  let uv = (vec2f(px) + vec2f(0.5)) / dims;
  let ndc = vec4f(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, z, 1.0);
  let h = depth_col.prev_world_from_clip * ndc;
  return h.xyz / h.w;
}

@compute @workgroup_size(${WORKGROUP_SIZE}) fn init_dead(@builtin(global_invocation_id) id: vec3u) {
  let e = dispatch_em.emitter_index;
  let cfg = configs[e];
  let base = cfg.pool.x;
  let cap = cfg.pool.y;
  let i = id.x;
  if (i >= cap) { return; }

  let dead_base = 3u * base;
  lists[dead_base + i] = base + (cap - 1u - i);
  if (i == 0u) {
    counters[e].alive_in = 0u;
    counters[e].ping_pong = 0u;
    counters[e].actual_spawn = 0u;
    counters[e].write_start = 0u;
    atomicStore(&counters[e].alive_out, 0u);
    atomicStore(&counters[e].dead_top, cap);
    atomicStore(&counters[e].event_count, 0u);
    counters[e].ring_head = 0u;
  }
}

fn sample_shape(
  cfg: EmitterGpuConfig,
  seed: u32,
  seq: u32,
) -> array<vec3f, 2> {
  let kind = cfg.shape_meta.x;
  let radius = cfg.shape_params.x;
  let angle = cfg.shape_params.y;
  let thickness = cfg.shape_params.z;
  let ext = cfg.shape_extents.xyz;
  let off = cfg.shape_offset.xyz;

  let u0 = rand_f32(seed, seq, 0u);
  let u1 = rand_f32(seed, seq, 1u);
  let u2 = rand_f32(seed, seq, 2u);
  let tau = 6.2831853;

  var pos = vec3f(0.0);
  var dir = vec3f(0.0, 1.0, 0.0);

  if (kind == 0u) {
    // point
    let z = u0 * 2.0 - 1.0;
    let r = sqrt(max(0.0, 1.0 - z * z));
    let phi = u1 * tau;
    dir = vec3f(r * cos(phi), z, r * sin(phi));
  } else if (kind == 1u) {
    // sphere
    let z = u0 * 2.0 - 1.0;
    let r_xy = sqrt(max(0.0, 1.0 - z * z));
    let phi = u1 * tau;
    dir = vec3f(r_xy * cos(phi), z, r_xy * sin(phi));
    let rad = radius * mix(1.0 - thickness, 1.0, pow(u2, 1.0 / 3.0));
    pos = dir * rad;
  } else if (kind == 2u) {
    // hemisphere (+Y)
    let y = u0;
    let r_xz = sqrt(max(0.0, 1.0 - y * y));
    let phi = u1 * tau;
    dir = vec3f(r_xz * cos(phi), y, r_xz * sin(phi));
    let rad = radius * mix(1.0 - thickness, 1.0, pow(u2, 1.0 / 3.0));
    pos = dir * rad;
  } else if (kind == 3u) {
    // box
    pos = (vec3f(u0, u1, u2) * 2.0 - 1.0) * ext;
    dir = vec3f(0.0, 1.0, 0.0);
  } else if (kind == 4u) {
    // cone (+Y axis)
    let phi = u0 * tau;
    let radial = sqrt(mix(1.0 - thickness, 1.0, u1));
    let base_r = radius * radial;
    pos = vec3f(cos(phi) * base_r, 0.0, sin(phi) * base_r);
    let cos_max = cos(clamp(angle, 0.0, 1.5707963));
    let cos_theta = mix(1.0, cos_max, u2);
    let sin_theta = sqrt(max(0.0, 1.0 - cos_theta * cos_theta));
    dir = vec3f(cos(phi) * sin_theta, cos_theta, sin(phi) * sin_theta);
  } else if (kind == 5u) {
    // circle (XZ disk sector)
    let phi = u0 * max(angle * 2.0, 1e-4);
    let rad = radius * sqrt(mix(1.0 - thickness, 1.0, u1));
    dir = vec3f(cos(phi), 0.0, sin(phi));
    pos = dir * rad;
  } else {
    // ring (XZ annulus)
    let phi = u0 * tau;
    let rad = radius * mix(1.0 - thickness, 1.0, u1);
    dir = vec3f(cos(phi), 0.0, sin(phi));
    pos = dir * rad;
  }

  return array<vec3f, 2>(pos + off, dir);
}

@compute @workgroup_size(${WORKGROUP_SIZE}) fn spawn(@builtin(global_invocation_id) id: vec3u) {
  let e = dispatch_em.emitter_index;
  let cfg = configs[e];
  let actual = counters[e].actual_spawn;
  let gid = id.x;
  if (gid >= actual) { return; }

  let base = cfg.pool.x;
  let cap = cfg.pool.y;
  let flags = cfg.pool.z;
  let emitter_seed = cfg.pool.w;
  let cpu_req = cfg.spawn_u.x;
  let is_ribbon = (flags & PARTICLE_FLAG_IS_RIBBON) != 0u;
  let local_space = (flags & PARTICLE_FLAG_LOCAL_SPACE) != 0u;

  var slot = 0u;
  if (is_ribbon) {
    slot = base + ((counters[e].write_start + gid) % cap);
  } else {
    let dead_base = 3u * base;
    let new_dead_top = atomicLoad(&counters[e].dead_top);
    slot = lists[dead_base + new_dead_top + gid];
    let alive_base = select(3u * base + cap, 3u * base + 2u * cap, counters[e].ping_pong != 0u);
    lists[alive_base + counters[e].write_start + gid] = slot;
  }

  let from_event = gid >= cpu_req;
  var seq = cfg.spawn_u.y + gid;
  var ev_pos = vec3f(0.0);
  var ev_vel = vec3f(0.0);
  var ev_color = vec4f(1.0);
  var ribbon_id = 0u;
  if (from_event) {
    let ev_idx = gid - cpu_req;
    let ev = events[cfg.spawn_u.w + ev_idx];
    ev_pos = ev.pos_seed.xyz;
    ev_vel = ev.vel_type.xyz;
    ev_color = ev.color;
    let parent_seed = bitcast<u32>(ev.pos_seed.w);
    // Derive child sequence solely from deterministic parent seed + stepCount, independent of atomic append index.
    seq = pcg_hash(parent_seed ^ (cfg.spawn_u.z * 0x9e3779b9u));
    ribbon_id = parent_seed & 0xfffu;
  }

  let sh = sample_shape(cfg, emitter_seed, seq);
  let life = mix(cfg.init_life_speed.x, cfg.init_life_speed.y, rand_f32(emitter_seed, seq, 3u));
  let speed = mix(cfg.init_life_speed.z, cfg.init_life_speed.w, rand_f32(emitter_seed, seq, 4u));
  let size = mix(cfg.init_size_rot.x, cfg.init_size_rot.y, rand_f32(emitter_seed, seq, 5u));
  let rot = mix(cfg.init_size_rot.z, cfg.init_size_rot.w, rand_f32(emitter_seed, seq, 6u));
  let ang_vel = mix(cfg.init_ang_fb.x, cfg.init_ang_fb.y, rand_f32(emitter_seed, seq, 7u));

  var col = cfg.init_color_a;
  if ((flags & PARTICLE_FLAG_HAS_COLOR_B) != 0u) {
    col = mix(cfg.init_color_a, cfg.init_color_b, rand_f32(emitter_seed, seq, 8u));
  }
  if (from_event && (flags & PARTICLE_FLAG_INHERIT_COLOR) != 0u) {
    col = col * ev_color;
  }

  var pos = sh[0];
  var vel = sh[1] * speed + cfg.init_vel_bias.xyz;
  if (from_event) {
    pos = ev_pos + pos;
    vel = vel + ev_vel * cfg.shape_params.w;
  } else if (!local_space) {
    pos = transform_point(cfg, pos);
    vel = transform_vector(cfg, vel);
  }

  let seed_ribbon = (ribbon_id << 20u) | (seq & 0xfffffu);
  particles[slot] = Particle(
    vec4f(pos, 0.0),
    vec4f(vel, max(life, 1e-4)),
    col,
    size,
    rot,
    ang_vel,
    seed_ribbon,
  );
}

fn emit_sub_events(
  cfg: EmitterGpuConfig,
  trigger_type: u32,
  world_pos: vec3f,
  world_vel: vec3f,
  color: vec4f,
  parent_seed: u32,
) {
  for (var c = 0u; c < 4u; c++) {
    let child_slot = cfg.child_slots[c];
    if (child_slot == 0xffffffffu) { continue; }
    let cmeta = cfg.child_meta[c];
    let trig = cmeta >> 16u;
    let count = cmeta & 0xffffu;
    if (trig != trigger_type || count == 0u) { continue; }

    let child_cfg = configs[child_slot];
    let ev_base = child_cfg.spawn_u.w;
    let ev_cap = u32(child_cfg.shape_offset.w);
    for (var k = 0u; k < count; k++) {
      let idx = atomicAdd(&counters[child_slot].event_count, 1u);
      if (idx < ev_cap) {
        let child_seed = pcg_hash(parent_seed ^ (k * 0x85ebca6bu) ^ (trigger_type * 0x9e3779b9u));
        events[ev_base + idx] = SubEmitterEvent(
          vec4f(world_pos, bitcast<f32>(child_seed)),
          vec4f(world_vel, f32(trigger_type)),
          color,
        );
      }
    }
  }
}

fn eval_force_fields(world_pos: vec3f, elapsed: f32) -> vec3f {
  var acc = vec3f(0.0);
  let count = min(sim_frame.force_field_count, ${MAX_FORCE_FIELDS}u);
  for (var i = 0u; i < count; i++) {
    let ff = force_fields[i];
    let kind = u32(ff.field_params.x);
    let shape = u32(ff.field_params.y);
    let strength = ff.pos_strength.w;
    let radius = max(ff.dir_radius.w, 1e-4);
    let falloff = ff.extents_falloff.w;

    var weight = 1.0;
    let to_p = world_pos - ff.pos_strength.xyz;
    if (shape == 1u) {
      let dist = length(to_p);
      if (dist >= radius) { continue; }
      weight = pow(saturate(1.0 - dist / radius), falloff);
    } else if (shape == 2u) {
      let ext = max(ff.extents_falloff.xyz, vec3f(1e-4));
      let rel = abs(to_p) / ext;
      let m = max(rel.x, max(rel.y, rel.z));
      if (m >= 1.0) { continue; }
      weight = pow(saturate(1.0 - m), falloff);
    }

    if (kind == 0u) {
      // wind
      acc += ff.dir_radius.xyz * (strength * weight);
    } else if (kind == 1u) {
      // attractor
      let d = length(to_p);
      if (d > 1e-4) {
        acc -= (to_p / d) * (strength * weight);
      }
    } else if (kind == 2u) {
      // repulsor
      let d = length(to_p);
      if (d > 1e-4) {
        acc += (to_p / d) * (strength * weight);
      }
    } else if (kind == 3u) {
      // vortex
      let axis = normalize(ff.dir_radius.xyz);
      let tang = cross(axis, to_p);
      let t_len = length(tang);
      if (t_len > 1e-4) {
        acc += (tang / t_len) * (strength * weight);
      }
    } else {
      // turbulence
      let freq = ff.field_params.z;
      acc += curl_noise_3d(world_pos * freq + vec3f(0.0, elapsed, 0.0)) * (strength * weight);
    }
  }
  return acc;
}

@compute @workgroup_size(${WORKGROUP_SIZE}) fn simulate(@builtin(global_invocation_id) id: vec3u) {
  let e = dispatch_em.emitter_index;
  let cfg = configs[e];
  let count = counters[e].alive_in;
  let gid = id.x;
  if (gid >= count) { return; }

  let base = cfg.pool.x;
  let cap = cfg.pool.y;
  let flags = cfg.pool.z;
  let is_ribbon = (flags & PARTICLE_FLAG_IS_RIBBON) != 0u;
  let local_space = (flags & PARTICLE_FLAG_LOCAL_SPACE) != 0u;

  var slot = 0u;
  if (is_ribbon) {
    slot = base + ((counters[e].ring_head + gid) % cap);
  } else {
    let alive_in_base = select(3u * base + cap, 3u * base + 2u * cap, counters[e].ping_pong != 0u);
    slot = lists[alive_in_base + gid];
  }

  var p = particles[slot];
  let dt = cfg.shape_extents.w;
  if (dt <= 0.0) {
    if (!is_ribbon) {
      let alive_out_base = select(3u * base + 2u * cap, 3u * base + cap, counters[e].ping_pong != 0u);
      let out_idx = atomicAdd(&counters[e].alive_out, 1u);
      lists[alive_out_base + out_idx] = slot;
    }
    return;
  }
  p.pos_age.w += dt;

  let world_pos0 = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
  let world_vel0 = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

  if (p.pos_age.w >= p.vel_life.w) {
    emit_sub_events(cfg, 0u, world_pos0, world_vel0, p.color, p.seed_ribbon);
    if (is_ribbon) {
      particles[slot] = p;
    } else {
      let dead_base = 3u * base;
      let dst = atomicAdd(&counters[e].dead_top, 1u);
      lists[dead_base + dst] = slot;
    }
    return;
  }

  var pos = p.pos_age.xyz;
  var vel = p.vel_life.xyz;
  let elapsed = cfg.extra_params.z;

  var acc = cfg.gravity_turb.xyz;

  // Local force (attractor / vortex)
  let lf_kind = cfg.shape_meta.y;
  let lf_strength = cfg.local_force_pos.w;
  if (lf_kind != 0u && abs(lf_strength) > 1e-6) {
    let center = select(transform_point(cfg, cfg.local_force_pos.xyz), cfg.local_force_pos.xyz, local_space);
    let rel = pos - center;
    let dist = max(length(rel), 1e-3);
    let atten = 1.0 / pow(1.0 + dist, cfg.local_force_axis.w);
    if (lf_kind == 1u) {
      acc -= (rel / dist) * (lf_strength * atten);
    } else if (lf_kind == 2u) {
      let axis = normalize(cfg.local_force_axis.xyz);
      let tang = cross(axis, rel);
      let t_len = length(tang);
      if (t_len > 1e-4) {
        acc += (tang / t_len) * (lf_strength * atten);
      }
    }
  }

  // 3D Curl Noise turbulence
  let turb_strength = cfg.gravity_turb.w;
  if (turb_strength > 0.0) {
    let freq = cfg.turb_fb.x;
    let scroll = cfg.turb_fb.y * elapsed;
    acc += curl_noise_3d(pos * freq + vec3f(0.0, scroll, 0.0)) * turb_strength;
  }

  // Scene force fields (world space; converted to local space when emitter simulates in local space)
  if (sim_frame.force_field_count > 0u) {
    let wp = select(pos, transform_point(cfg, pos), local_space);
    let ff_acc = eval_force_fields(wp, elapsed);
    acc += select(ff_acc, inv_transform_vector(cfg, ff_acc), local_space);
  }

  vel += acc * dt;
  let drag = cfg.init_vel_bias.w;
  if (drag > 0.0) {
    vel *= max(0.0, 1.0 - drag * dt);
  }
  pos += vel * dt;
  p.rotation += p.angular_vel * dt;

  // Collision (evaluated in world space, mapped back to local space when needed)
  let col_mode = cfg.shape_meta.z;
  let bounce = cfg.collision_params.x;
  let friction = cfg.collision_params.y;
  let thickness = cfg.collision_params.z;
  var hit = false;
  var hit_normal = vec3f(0.0, 1.0, 0.0);
  var w_pos = select(pos, transform_point(cfg, pos), local_space);
  var w_vel = select(vel, transform_vector(cfg, vel), local_space);

  if (col_mode == 1u) {
    // Analytical world plane: dot(w_pos, n) >= d
    let n = normalize(cfg.collision_plane.xyz);
    let d = dot(w_pos, n) - cfg.collision_plane.w;
    if (d < 0.0) {
      w_pos -= n * d;
      hit = true;
      hit_normal = n;
    }
  } else if (col_mode == 2u && depth_col.prev_camera_pos_valid.w > 0.5) {
    // Screen-space collision against previous frame's Reversed-Z depth buffer
    let clip = depth_col.prev_clip_from_world * vec4f(w_pos, 1.0);
    if (clip.w > 1e-5) {
      let ndc = clip.xyz / clip.w;
      let uv = vec2f(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
      if (uv.x >= 0.0 && uv.x < 1.0 && uv.y >= 0.0 && uv.y < 1.0 && ndc.z > 0.0 && ndc.z < 1.0) {
        let dims = depth_col.dims_params.xy;
        let max_px = vec2i(dims) - vec2i(1);
        let px = clamp(vec2i(floor(uv * dims)), vec2i(0), max_px);
        let scene_z = textureLoad(prev_depth, px, 0);
        if (scene_z > 0.0) {
          let surf_w = unproject_depth(px, scene_z, dims);
          let cam_pos = depth_col.prev_camera_pos_valid.xyz;
          let cam_fwd = depth_col.prev_camera_fwd.xyz;
          let is_ortho = depth_col.dims_params.z > 0.5;
          let to_part = w_pos - cam_pos;
          let ray_len = length(to_part);
          let ray_dir = select(
            select(cam_fwd, to_part / ray_len, ray_len > 1e-5),
            cam_fwd,
            is_ortho,
          );
          let dist_part = dot(to_part, ray_dir);
          let dist_surf = dot(surf_w - cam_pos, ray_dir);
          let dist_prev = dot(world_pos0 - cam_pos, ray_dir);
          let penetration = dist_part - dist_surf;
          let thick = max(thickness, 0.01);
          let max_pen = thick + length(w_vel) * dt;
          if (penetration > -thick && penetration <= max_pen && (dist_prev - dist_surf) <= thick) {
            let px_l = vec2i(max(px.x - 1, 0), px.y);
            let px_r = vec2i(min(px.x + 1, max_px.x), px.y);
            let px_u = vec2i(px.x, max(px.y - 1, 0));
            let px_d = vec2i(px.x, min(px.y + 1, max_px.y));

            let z_l = textureLoad(prev_depth, px_l, 0);
            let z_r = textureLoad(prev_depth, px_r, 0);
            let z_u = textureLoad(prev_depth, px_u, 0);
            let z_d = textureLoad(prev_depth, px_d, 0);

            let use_r = (px_r.x != px.x) && (z_r > 0.0) &&
              ((px_l.x == px.x) || (z_l <= 0.0) || (abs(z_r - scene_z) < abs(z_l - scene_z)));
            let use_d = (px_d.y != px.y) && (z_d > 0.0) &&
              ((px_u.y == px.y) || (z_u <= 0.0) || (abs(z_d - scene_z) < abs(z_u - scene_z)));

            var dx = vec3f(0.0);
            if (use_r) {
              dx = unproject_depth(px_r, z_r, dims) - surf_w;
            } else if (px_l.x != px.x && z_l > 0.0) {
              dx = surf_w - unproject_depth(px_l, z_l, dims);
            }
            var dy = vec3f(0.0);
            if (use_d) {
              dy = unproject_depth(px_d, z_d, dims) - surf_w;
            } else if (px_u.y != px.y && z_u > 0.0) {
              dy = surf_w - unproject_depth(px_u, z_u, dims);
            }

            let to_cam_raw = select(cam_pos - surf_w, -cam_fwd, is_ortho);
            let to_cam = select(vec3f(0.0, 0.0, 1.0), normalize(to_cam_raw), length(to_cam_raw) > 1e-5);
            let raw_n = cross(dx, dy);
            let n_len = length(raw_n);
            var n = select(to_cam, raw_n / n_len, n_len > 1e-6);
            if (dot(n, to_cam) < 0.0) {
              n = -n;
            }

            if (penetration > 0.0 || dot(w_vel, n) < 0.0) {
              let push = dot(surf_w - w_pos, n) + thick;
              if (push > 0.0) {
                w_pos += n * push;
              }
              hit = true;
              hit_normal = n;
            }
          }
        }
      }
    }
  } else if (col_mode == 3u && sdf_cfg.info.x > 0u) {
    // Global SDF 3D collision
    let d = sample_global_sdf(global_sdf_tex, global_sdf_sampler, sdf_cfg, w_pos);
    if (d < thickness) {
      let eps = max(sdf_cfg.cascades[0].w * 0.5, 0.02);
      let n = sample_global_sdf_gradient(global_sdf_tex, global_sdf_sampler, sdf_cfg, w_pos, eps);
      w_pos += n * (thickness - d);
      hit = true;
      hit_normal = n;
    }
  }

  if (hit) {
    let vn = dot(w_vel, hit_normal);
    if (vn < 0.0) {
      let v_norm = hit_normal * vn;
      let v_tang = w_vel - v_norm;
      w_vel = v_tang * (1.0 - friction) - v_norm * bounce;
    }
    pos = select(w_pos, inv_transform_point(cfg, w_pos), local_space);
    vel = select(w_vel, inv_transform_vector(cfg, w_vel), local_space);
    emit_sub_events(cfg, 1u, w_pos, w_vel, p.color, p.seed_ribbon);

    if ((flags & PARTICLE_FLAG_KILL_ON_HIT) != 0u) {
      emit_sub_events(cfg, 0u, w_pos, w_vel, p.color, p.seed_ribbon);
      p.pos_age = vec4f(pos, p.vel_life.w);
      p.vel_life = vec4f(vel, p.vel_life.w);
      particles[slot] = p;
      if (!is_ribbon) {
        let dead_base = 3u * base;
        let dst = atomicAdd(&counters[e].dead_top, 1u);
        lists[dead_base + dst] = slot;
      }
      return;
    }
  }

  p.pos_age = vec4f(pos, p.pos_age.w);
  p.vel_life = vec4f(vel, p.vel_life.w);
  particles[slot] = p;

  if (!is_ribbon) {
    let alive_out_base = select(3u * base + 2u * cap, 3u * base + cap, counters[e].ping_pong != 0u);
    let out_idx = atomicAdd(&counters[e].alive_out, 1u);
    lists[alive_out_base + out_idx] = slot;
  }
}
`;

export const particleSimLibrary: ShaderLibrary = {
  name: "icicle_particles_common",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": particleCommonWesl,
  },
};

const particleComputeLibrary: ShaderLibrary = {
  name: "icicle_particles_sim",
  edition: "2026_pre",
  modules: {
    "./control.wesl": controlWesl,
    "./sim.wesl": simWesl,
  },
};

const globalSdfLocalLib: ShaderLibrary = {
  name: "icicle_global_sdf",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": globalSdfWesl,
  },
};

/** Handle identifying one allocated GPU Emitter slot in the particle arena. */
export interface ParticleEmitterHandle {
  readonly emitterSlot: number;
  readonly particleBase: number;
  readonly capacity: number;
}

export interface ParticleSubEmitterLink {
  readonly childHandle: ParticleEmitterHandle;
  readonly trigger: VfxSubEmitterTrigger;
  readonly count: number;
}

export interface ParticleEmitterFrameParams {
  readonly emitter: VfxEmitter;
  readonly world: readonly number[];
  readonly seed: number;
  readonly spawnCount: number;
  readonly spawnSeqBase: number;
  readonly stepCount: number;
  readonly dt: number;
  readonly elapsed: number;
  readonly textureHandle?: Optional<number>;
  readonly drawVertexCount?: Optional<number>;
  readonly clusterCount?: Optional<number>;
  readonly children?: Optional<readonly ParticleSubEmitterLink[]>;
  readonly reset?: Optional<boolean>;
}

export interface ParticleForceFieldInput {
  readonly kind: "wind" | "attractor" | "repulsor" | "vortex" | "turbulence";
  readonly shape: "global" | "sphere" | "box";
  readonly position: readonly [number, number, number];
  readonly direction: readonly [number, number, number];
  readonly halfExtents: readonly [number, number, number];
  readonly strength: number;
  readonly radius: number;
  readonly falloff: number;
  readonly frequency: number;
}

export interface ParticleCounterSnapshot {
  readonly alive: number;
  readonly deadTop: number;
  readonly pingPong: number;
  readonly drawVertexCount: number;
  readonly drawInstanceCount: number;
  readonly eventCount: number;
}

export interface ReadbackParticle {
  readonly x: number;
  readonly y: number;
  readonly z: number;
  readonly age: number;
  readonly vx: number;
  readonly vy: number;
  readonly vz: number;
  readonly lifetime: number;
  readonly color: readonly [number, number, number, number];
  readonly size: number;
  readonly rotation: number;
  readonly angularVelocity: number;
  readonly seedRibbon: number;
}

export interface DepthHistoryCamera {
  readonly viewId: string;
  readonly width: number;
  readonly height: number;
  readonly clipFromWorld: readonly number[];
  readonly worldFromClip: readonly number[];
  readonly cameraPos: readonly [number, number, number];
  readonly cameraForward: readonly [number, number, number];
  readonly isOrtho: boolean;
}

export interface ParticleSimulatorOptions {
  readonly session: GpuSession;
  readonly initialParticleCapacity?: Optional<number>;
  readonly initialEmitters?: Optional<number>;
}

export interface ParticleSimulator {
  readonly session: GpuSession;
  readonly feature: FrameFeature;
  readonly activeEmitterCount: number;
  readonly totalAllocatedCapacity: number;
  readonly gpuBytes: number;
  readonly particlesBuffer: GPUBuffer;
  readonly listsBuffer: GPUBuffer;
  readonly countersBuffer: GPUBuffer;
  readonly indirectBuffer: GPUBuffer;
  readonly configsBuffer: GPUBuffer;
  readonly depthHistoryViewId: Optional<string>;
  readonly depthHistorySize: Optional<readonly [number, number]>;
  allocate(capacity: number): ParticleEmitterHandle;
  free(handle: ParticleEmitterHandle): void;
  setEmitter(handle: ParticleEmitterHandle, params: ParticleEmitterFrameParams): void;
  setForceFields(fields: readonly ParticleForceFieldInput[]): void;
  setDepthHistoryCamera(camera: Optional<DepthHistoryCamera>): void;
  markDepthHistoryWritten(viewId: string, width: number, height: number): void;
  markReset(handle: ParticleEmitterHandle): void;
  readCounters(handle: ParticleEmitterHandle): Promise<ParticleCounterSnapshot>;
  readParticles(handle: ParticleEmitterHandle): Promise<ReadbackParticle[]>;
  ready(): Promise<void>;
  destroy(): void;
}

interface FreeRange {
  base: number;
  length: number;
}

interface EmitterSlotState {
  handle: ParticleEmitterHandle;
  topoDepth: number;
  needsInit: boolean;
  isRibbon: boolean;
  hasDepthCollision: boolean;
}

function packEmitterConfig(
  outF32: Float32Array,
  outU32: Uint32Array,
  wordOffset: number,
  handle: ParticleEmitterHandle,
  params: ParticleEmitterFrameParams,
): void {
  const { emitter, world, seed, spawnCount, spawnSeqBase, stepCount, dt, elapsed } = params;
  const o = wordOffset;
  // Clear 160 words (640B)
  outU32.fill(0, o, o + EMITTER_CONFIG_BYTES / 4);

  // world0..2 (mat3x4f rows)
  for (let i = 0; i < 12; i++) outF32[o + i] = world[i] as number;

  const isRibbon = emitter.render.mode === "ribbon";
  let flags = 0;
  if (emitter.simulationSpace === "local") flags |= FLAG_LOCAL_SPACE;
  if (emitter.update.alignToVelocity) flags |= FLAG_ALIGN_TO_VELOCITY;
  if (emitter.update.collision.killOnHit) flags |= FLAG_KILL_ON_HIT;
  if (emitter.spawn.subEmitter?.inheritColor) flags |= FLAG_INHERIT_COLOR;
  if (isRibbon) flags |= FLAG_IS_RIBBON;
  if (emitter.init.colorB !== undefined) flags |= FLAG_HAS_COLOR_B;

  // vec4[3] pool
  outU32[o + 12] = handle.particleBase >>> 0;
  outU32[o + 13] = handle.capacity >>> 0;
  outU32[o + 14] = flags >>> 0;
  outU32[o + 15] = seed >>> 0;

  // vec4[4] spawn_u
  outU32[o + 16] = Math.max(0, Math.floor(spawnCount)) >>> 0;
  outU32[o + 17] = spawnSeqBase >>> 0;
  outU32[o + 18] = stepCount >>> 0;
  outU32[o + 19] = (handle.emitterSlot * EVENTS_PER_EMITTER) >>> 0;

  // vec4[5..6] child_slots & child_meta
  for (let c = 0; c < 4; c++) {
    const link = params.children?.[c];
    if (link) {
      outU32[o + 20 + c] = link.childHandle.emitterSlot >>> 0;
      const trig = link.trigger === "onCollision" ? 1 : 0;
      outU32[o + 24 + c] = ((trig << 16) | (link.count & 0xffff)) >>> 0;
    } else {
      outU32[o + 20 + c] = 0xffffffff;
      outU32[o + 24 + c] = 0;
    }
  }

  const sizeCurve = bakeSizeCurve(emitter.update.sizeOverLife);
  const colorCurve = bakeColorCurve(emitter.update.colorOverLife);
  const fbCols = Math.max(1, Math.min(255, Math.round(emitter.render.flipbook[0])));
  const fbRows = Math.max(1, Math.min(255, Math.round(emitter.render.flipbook[1])));
  const curveCounts =
    (sizeCurve.count & 0xff) |
    ((colorCurve.count & 0xff) << 8) |
    ((fbCols & 0xff) << 16) |
    ((fbRows & 0xff) << 24);

  // vec4[7] render_u
  outU32[o + 28] = RENDER_MODE_INDEX[emitter.render.mode];
  outU32[o + 29] = (params.drawVertexCount ?? 6) >>> 0;
  outU32[o + 30] = Math.max(1, params.clusterCount ?? 1) >>> 0;
  outU32[o + 31] = curveCounts >>> 0;

  // vec4[8] shape_meta
  outU32[o + 32] = SHAPE_INDEX[emitter.shape.kind];
  outU32[o + 33] = LOCAL_FORCE_INDEX[emitter.update.localForce.kind];
  outU32[o + 34] = COLLISION_INDEX[emitter.update.collision.mode];
  outU32[o + 35] = (params.textureHandle ?? 0) >>> 0;

  // vec4[9] shape_params
  outF32[o + 36] = emitter.shape.radius;
  outF32[o + 37] = emitter.shape.angle;
  outF32[o + 38] = emitter.shape.thickness;
  outF32[o + 39] = emitter.spawn.subEmitter?.inheritVelocity ?? 0;

  // vec4[10] shape_extents + dt
  outF32[o + 40] = emitter.shape.halfExtents[0];
  outF32[o + 41] = emitter.shape.halfExtents[1];
  outF32[o + 42] = emitter.shape.halfExtents[2];
  outF32[o + 43] = Math.max(0, dt);

  // vec4[11] shape_offset + event_capacity
  outF32[o + 44] = emitter.shape.offset[0];
  outF32[o + 45] = emitter.shape.offset[1];
  outF32[o + 46] = emitter.shape.offset[2];
  outF32[o + 47] = EVENTS_PER_EMITTER;

  // vec4[12] init_life_speed
  outF32[o + 48] = emitter.init.lifetime[0];
  outF32[o + 49] = emitter.init.lifetime[1];
  outF32[o + 50] = emitter.init.speed[0];
  outF32[o + 51] = emitter.init.speed[1];

  // vec4[13] init_size_rot
  outF32[o + 52] = emitter.init.size[0];
  outF32[o + 53] = emitter.init.size[1];
  outF32[o + 54] = emitter.init.rotation[0];
  outF32[o + 55] = emitter.init.rotation[1];

  // vec4[14] init_ang_fb
  outF32[o + 56] = emitter.init.angularVelocity[0];
  outF32[o + 57] = emitter.init.angularVelocity[1];
  outF32[o + 58] = emitter.init.flipbookFrame[0];
  outF32[o + 59] = emitter.init.flipbookFrame[1];

  // vec4[15] init_vel_bias + drag
  outF32[o + 60] = emitter.init.velocityBias[0];
  outF32[o + 61] = emitter.init.velocityBias[1];
  outF32[o + 62] = emitter.init.velocityBias[2];
  outF32[o + 63] = emitter.update.drag;

  // vec4[16..17] init_color_a & b
  for (let i = 0; i < 4; i++) outF32[o + 64 + i] = emitter.init.color[i] as number;
  const colB = emitter.init.colorB ?? emitter.init.color;
  for (let i = 0; i < 4; i++) outF32[o + 68 + i] = colB[i] as number;

  // vec4[18] gravity + turb_strength
  outF32[o + 72] = emitter.update.gravity[0];
  outF32[o + 73] = emitter.update.gravity[1];
  outF32[o + 74] = emitter.update.gravity[2];
  outF32[o + 75] = emitter.update.turbulence.strength;

  // vec4[19] turb_fb
  outF32[o + 76] = emitter.update.turbulence.frequency;
  outF32[o + 77] = emitter.update.turbulence.scrollSpeed;
  outF32[o + 78] = emitter.update.flipbookFps;
  outF32[o + 79] = emitter.update.flipbookCycles;

  // vec4[20] local_force_pos
  outF32[o + 80] = emitter.update.localForce.center[0];
  outF32[o + 81] = emitter.update.localForce.center[1];
  outF32[o + 82] = emitter.update.localForce.center[2];
  outF32[o + 83] = emitter.update.localForce.strength;

  // vec4[21] local_force_axis
  outF32[o + 84] = emitter.update.localForce.axis[0];
  outF32[o + 85] = emitter.update.localForce.axis[1];
  outF32[o + 86] = emitter.update.localForce.axis[2];
  outF32[o + 87] = emitter.update.localForce.falloff;

  // vec4[22] collision_plane
  outF32[o + 88] = emitter.update.collision.planeNormal[0];
  outF32[o + 89] = emitter.update.collision.planeNormal[1];
  outF32[o + 90] = emitter.update.collision.planeNormal[2];
  outF32[o + 91] = emitter.update.collision.planeDistance;

  // vec4[23] collision_params + soft_fade
  outF32[o + 92] = emitter.update.collision.bounce;
  outF32[o + 93] = emitter.update.collision.friction;
  outF32[o + 94] = emitter.update.collision.thickness;
  outF32[o + 95] = emitter.render.softParticleFade;

  // vec4[24] render_params
  outF32[o + 96] = emitter.render.velocityStretch;
  outF32[o + 97] = emitter.render.minStretchLength;
  outF32[o + 98] = emitter.render.ribbon?.width ?? 0.15;
  outF32[o + 99] = BLEND_INDEX[emitter.render.blend] + (emitter.render.lit ? 4 : 0);

  // vec4[25..28] size_curve (8 stops -> 16 floats)
  for (let i = 0; i < 8; i++) {
    const s = sizeCurve.stops[i] as readonly [number, number];
    outF32[o + 100 + i * 2] = s[0];
    outF32[o + 100 + i * 2 + 1] = s[1];
  }

  // vec4[29..30] color_curve_t (8 floats)
  for (let i = 0; i < 8; i++) {
    const c = colorCurve.stops[i] as readonly [number, number, number, number, number];
    outF32[o + 116 + i] = c[0];
  }

  // vec4[31..38] color_curve_rgba (32 floats)
  for (let i = 0; i < 8; i++) {
    const c = colorCurve.stops[i] as readonly [number, number, number, number, number];
    outF32[o + 124 + i * 4] = c[1];
    outF32[o + 124 + i * 4 + 1] = c[2];
    outF32[o + 124 + i * 4 + 2] = c[3];
    outF32[o + 124 + i * 4 + 3] = c[4];
  }

  // vec4[39] extra_params
  outF32[o + 156] = emitter.render.ribbon?.uvTileLength ?? 1.0;
  outF32[o + 157] = emitter.render.ribbon?.uvMode === "tile" ? 1 : 0;
  outF32[o + 158] = elapsed;
  outF32[o + 159] = emitter.topoDepth;
}

/** Creates the GPU compute particle simulation arena and `icicle.particles.simulate` FrameFeature. */
export function createParticleSimulator(options: ParticleSimulatorOptions): ParticleSimulator {
  const { session } = options;
  const { device, tier } = session;

  let particleCapacity = Math.max(64, options.initialParticleCapacity ?? 4096);
  let emitterCapacity = Math.max(8, options.initialEmitters ?? 32);

  const freeRanges: FreeRange[] = [{ base: 0, length: particleCapacity }];
  const freeEmitterSlots: number[] = [];
  for (let i = emitterCapacity - 1; i >= 0; i--) freeEmitterSlots.push(i);
  const activeEmitters = new Map<number, EmitterSlotState>();
  let totalAllocatedCapacity = 0;

  let configCpu = new ArrayBuffer(emitterCapacity * EMITTER_CONFIG_BYTES);
  let configF32 = new Float32Array(configCpu);
  let configU32 = new Uint32Array(configCpu);
  let configsDirty = false;
  let pendingSim = false;

  const forceFieldsCpu = new Float32Array((MAX_FORCE_FIELDS * FORCE_FIELD_BYTES) / 4);
  let forceFieldCount = 0;
  let forceFieldsDirty = false;

  const DEPTH_COL_UNIFORM_BYTES = 176; // 2 * mat4x4f + 3 * vec4f
  const depthColCpu = new Float32Array(DEPTH_COL_UNIFORM_BYTES / 4);
  let currentDepthCamera: Optional<DepthHistoryCamera>;
  let prevDepthCamera: Optional<DepthHistoryCamera>;
  let wroteDepthThisFrame = false;
  let wroteDepthDims: Optional<readonly [number, number]>;
  let activeDepthViewId: Optional<string>;
  let activeDepthSize: Optional<readonly [number, number]>;

  const createDispatchUniforms = (eCap: number): GPUBuffer => {
    const buf = session.createBuffer({
      label: "icicle.particles.dispatchUniforms",
      size: eCap * EMITTER_DISPATCH_STRIDE,
      usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
    });
    const init = new Uint32Array((eCap * EMITTER_DISPATCH_STRIDE) / 4);
    for (let i = 0; i < eCap; i++) init[(i * EMITTER_DISPATCH_STRIDE) / 4] = i;
    device.queue.writeBuffer(buf, 0, init);
    return buf;
  };

  const makeArenaBuffers = (pCap: number, eCap: number) => ({
    particles: session.createBuffer({
      label: "icicle.particles.pool",
      size: pCap * PARTICLE_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    }),
    lists: session.createBuffer({
      label: "icicle.particles.lists",
      size: pCap * 3 * 4,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    }),
    counters: session.createBuffer({
      label: "icicle.particles.counters",
      size: eCap * EMITTER_COUNTER_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    }),
    indirect: session.createBuffer({
      label: "icicle.particles.indirect",
      size: eCap * EMITTER_INDIRECT_BYTES,
      usage:
        GPUBufferUsage.STORAGE |
        GPUBufferUsage.INDIRECT |
        GPUBufferUsage.COPY_DST |
        GPUBufferUsage.COPY_SRC,
    }),
    configs: session.createBuffer({
      label: "icicle.particles.configs",
      size: eCap * EMITTER_CONFIG_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    }),
    events: session.createBuffer({
      label: "icicle.particles.events",
      size: eCap * EVENTS_PER_EMITTER * SUB_EMITTER_EVENT_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    }),
    dispatchUniforms: createDispatchUniforms(eCap),
  });

  let arena = makeArenaBuffers(particleCapacity, emitterCapacity);

  const simFrameUniform = session.createBuffer({
    label: "icicle.particles.simFrameUniform",
    size: 16,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const controlUniforms = session.createBuffer({
    label: "icicle.particles.controlUniforms",
    size: 16 * EMITTER_DISPATCH_STRIDE,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const forceFieldsBuf = session.createBuffer({
    label: "icicle.particles.forceFields",
    size: MAX_FORCE_FIELDS * FORCE_FIELD_BYTES,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });

  // Dummy Global SDF resources used when Global SDF is disabled or unavailable.
  const dummySdfUniform = session.createBuffer({
    label: "icicle.particles.dummySdfUniform",
    size: 96,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const dummySdfTex = session.createTexture({
    label: "icicle.particles.dummySdfTex",
    format: "rgba16float",
    size: [1, 1, 1],
    dimension: "3d",
    usage: GPUTextureUsage.TEXTURE_BINDING,
  });
  const sdfSampler = device.createSampler({
    label: "icicle.particles.sdfSampler",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
    addressModeW: "clamp-to-edge",
  });
  const depthCollisionUniform = session.createBuffer({
    label: "icicle.particles.depthCollisionUniform",
    size: DEPTH_COL_UNIFORM_BYTES,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const dummyDepthTex = session.createTexture({
    label: "icicle.particles.dummyDepthTex",
    format: "depth32float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING,
  });

  // Shader compilation
  const libraries = new ShaderLibraries();
  libraries.register(particleSimLibrary);
  libraries.register(globalSdfLocalLib);
  libraries.register(particleComputeLibrary);
  const link = (root: string) => libraries.link({ root, tier, features: device.features });

  const controlGroupLayout = device.createBindGroupLayout({
    label: "icicle.particles.control.g0",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform", hasDynamicOffset: true } },
      { binding: 1, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });
  const simGroup0Layout = device.createBindGroupLayout({
    label: "icicle.particles.sim.g0",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: computeStage, buffer: { type: "read-only-storage" } },
      { binding: 3, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 5, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 6, visibility: computeStage, buffer: { type: "storage" } },
    ],
  });
  const sdfGroup1Layout = device.createBindGroupLayout({
    label: "icicle.particles.sim.g1",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      {
        binding: 1,
        visibility: computeStage,
        texture: { sampleType: "float", viewDimension: "3d" },
      },
      { binding: 2, visibility: computeStage, sampler: { type: "filtering" } },
    ],
  });
  const dispatchGroup2Layout = device.createBindGroupLayout({
    label: "icicle.particles.sim.g2",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform", hasDynamicOffset: true } },
    ],
  });
  const depthGroup3Layout = device.createBindGroupLayout({
    label: "icicle.particles.sim.g3",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      {
        binding: 1,
        visibility: computeStage,
        texture: { sampleType: "depth", viewDimension: "2d" },
      },
    ],
  });

  const dummySdfGroup = device.createBindGroup({
    label: "icicle.particles.dummySdfGroup",
    layout: sdfGroup1Layout,
    entries: [
      { binding: 0, resource: { buffer: dummySdfUniform } },
      { binding: 1, resource: dummySdfTex.createView({ dimension: "3d" }) },
      { binding: 2, resource: sdfSampler },
    ],
  });
  const dummyDepthGroup = device.createBindGroup({
    label: "icicle.particles.dummyDepthGroup",
    layout: depthGroup3Layout,
    entries: [
      { binding: 0, resource: { buffer: depthCollisionUniform } },
      { binding: 1, resource: dummyDepthTex.createView() },
    ],
  });

  const controlPipeLayout = device.createPipelineLayout({
    label: "icicle.particles.controlLayout",
    bindGroupLayouts: [controlGroupLayout],
  });
  const simPipeLayout = device.createPipelineLayout({
    label: "icicle.particles.simLayout",
    bindGroupLayouts: [simGroup0Layout, sdfGroup1Layout, dispatchGroup2Layout, depthGroup3Layout],
  });

  const pipePrepareSpawn = session.pipelines.compute(`icicle.particles.prepare_spawn/${tier}`, {
    shader: () => link("icicle_particles_sim::control"),
    descriptor: { layout: controlPipeLayout, compute: { entryPoint: "prepare_spawn" } },
  });
  const pipePrepareSim = session.pipelines.compute(`icicle.particles.prepare_sim/${tier}`, {
    shader: () => link("icicle_particles_sim::control"),
    descriptor: { layout: controlPipeLayout, compute: { entryPoint: "prepare_sim" } },
  });
  const pipeFinalize = session.pipelines.compute(`icicle.particles.finalize_indirect/${tier}`, {
    shader: () => link("icicle_particles_sim::control"),
    descriptor: { layout: controlPipeLayout, compute: { entryPoint: "finalize_indirect" } },
  });
  const pipeInitDead = session.pipelines.compute(`icicle.particles.init_dead/${tier}`, {
    shader: () => link("icicle_particles_sim::sim"),
    descriptor: { layout: simPipeLayout, compute: { entryPoint: "init_dead" } },
  });
  const pipeSpawn = session.pipelines.compute(`icicle.particles.spawn/${tier}`, {
    shader: () => link("icicle_particles_sim::sim"),
    descriptor: { layout: simPipeLayout, compute: { entryPoint: "spawn" } },
  });
  const pipeSimulate = session.pipelines.compute(`icicle.particles.simulate/${tier}`, {
    shader: () => link("icicle_particles_sim::sim"),
    descriptor: { layout: simPipeLayout, compute: { entryPoint: "simulate" } },
  });

  const allPipelines = [
    pipePrepareSpawn,
    pipePrepareSim,
    pipeFinalize,
    pipeInitDead,
    pipeSpawn,
    pipeSimulate,
  ];

  function growParticles(minAdditional: number): void {
    const oldCap = particleCapacity;
    let nextCap = oldCap * 2;
    while (nextCap - oldCap < minAdditional) nextCap *= 2;
    const oldParticles = arena.particles;
    const oldLists = arena.lists;
    const nextParticles = session.createBuffer({
      label: "icicle.particles.pool",
      size: nextCap * PARTICLE_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
    const nextLists = session.createBuffer({
      label: "icicle.particles.lists",
      size: nextCap * 3 * 4,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
    const enc = device.createCommandEncoder({ label: "icicle.particles.growParticles" });
    enc.copyBufferToBuffer(oldParticles, 0, nextParticles, 0, oldCap * PARTICLE_BYTES);
    enc.copyBufferToBuffer(oldLists, 0, nextLists, 0, oldCap * 3 * 4);
    device.queue.submit([enc.finish()]);
    oldParticles.destroy();
    oldLists.destroy();
    arena = { ...arena, particles: nextParticles, lists: nextLists };
    insertFreeRange(oldCap, nextCap - oldCap);
    particleCapacity = nextCap;
  }

  function growEmitters(): void {
    const oldCap = emitterCapacity;
    const nextCap = oldCap * 2;
    const nextCpu = new ArrayBuffer(nextCap * EMITTER_CONFIG_BYTES);
    new Uint8Array(nextCpu).set(new Uint8Array(configCpu));
    configCpu = nextCpu;
    configF32 = new Float32Array(configCpu);
    configU32 = new Uint32Array(configCpu);
    configsDirty = true;

    const oldCounters = arena.counters;
    const oldIndirect = arena.indirect;
    const oldConfigs = arena.configs;
    const oldEvents = arena.events;
    const oldDispatch = arena.dispatchUniforms;

    const nextCounters = session.createBuffer({
      label: "icicle.particles.counters",
      size: nextCap * EMITTER_COUNTER_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
    const nextIndirect = session.createBuffer({
      label: "icicle.particles.indirect",
      size: nextCap * EMITTER_INDIRECT_BYTES,
      usage:
        GPUBufferUsage.STORAGE |
        GPUBufferUsage.INDIRECT |
        GPUBufferUsage.COPY_DST |
        GPUBufferUsage.COPY_SRC,
    });
    const nextConfigs = session.createBuffer({
      label: "icicle.particles.configs",
      size: nextCap * EMITTER_CONFIG_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
    const nextEvents = session.createBuffer({
      label: "icicle.particles.events",
      size: nextCap * EVENTS_PER_EMITTER * SUB_EMITTER_EVENT_BYTES,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
    const nextDispatch = createDispatchUniforms(nextCap);

    const enc = device.createCommandEncoder({ label: "icicle.particles.growEmitters" });
    enc.copyBufferToBuffer(oldCounters, 0, nextCounters, 0, oldCap * EMITTER_COUNTER_BYTES);
    enc.copyBufferToBuffer(oldIndirect, 0, nextIndirect, 0, oldCap * EMITTER_INDIRECT_BYTES);
    enc.copyBufferToBuffer(oldConfigs, 0, nextConfigs, 0, oldCap * EMITTER_CONFIG_BYTES);
    enc.copyBufferToBuffer(
      oldEvents,
      0,
      nextEvents,
      0,
      oldCap * EVENTS_PER_EMITTER * SUB_EMITTER_EVENT_BYTES,
    );
    device.queue.submit([enc.finish()]);
    oldCounters.destroy();
    oldIndirect.destroy();
    oldConfigs.destroy();
    oldEvents.destroy();
    oldDispatch.destroy();

    arena = {
      ...arena,
      counters: nextCounters,
      indirect: nextIndirect,
      configs: nextConfigs,
      events: nextEvents,
      dispatchUniforms: nextDispatch,
    };
    for (let i = nextCap - 1; i >= oldCap; i--) freeEmitterSlots.push(i);
    emitterCapacity = nextCap;
  }

  function insertFreeRange(base: number, length: number): void {
    freeRanges.push({ base, length });
    freeRanges.sort((a, b) => a.base - b.base);
    for (let i = 0; i + 1 < freeRanges.length; ) {
      const a = freeRanges[i] as FreeRange;
      const b = freeRanges[i + 1] as FreeRange;
      if (a.base + a.length === b.base) {
        a.length += b.length;
        freeRanges.splice(i + 1, 1);
      } else {
        i++;
      }
    }
  }

  function allocateRange(capacity: number): number {
    for (let attempt = 0; attempt < 2; attempt++) {
      for (let i = 0; i < freeRanges.length; i++) {
        const range = freeRanges[i] as FreeRange;
        if (range.length >= capacity) {
          const base = range.base;
          range.base += capacity;
          range.length -= capacity;
          if (range.length === 0) freeRanges.splice(i, 1);
          return base;
        }
      }
      growParticles(capacity);
    }
    throw new Error(`Failed to allocate particle arena range of capacity ${capacity}`);
  }

  function allocate(capacity: number): ParticleEmitterHandle {
    const cap = Math.max(1, Math.floor(capacity));
    if (freeEmitterSlots.length === 0) growEmitters();
    const emitterSlot = freeEmitterSlots.pop() as number;
    const particleBase = allocateRange(cap);
    const handle: ParticleEmitterHandle = { emitterSlot, particleBase, capacity: cap };
    activeEmitters.set(emitterSlot, {
      handle,
      topoDepth: 0,
      needsInit: true,
      isRibbon: false,
      hasDepthCollision: false,
    });
    totalAllocatedCapacity += cap;
    return handle;
  }

  function free(handle: ParticleEmitterHandle): void {
    const slot = activeEmitters.get(handle.emitterSlot);
    if (!slot) return;
    activeEmitters.delete(handle.emitterSlot);
    totalAllocatedCapacity -= handle.capacity;
    insertFreeRange(handle.particleBase, handle.capacity);
    freeEmitterSlots.push(handle.emitterSlot);
    // Zero out config capacity so GPU ignores this slot immediately.
    const wordBase = (handle.emitterSlot * EMITTER_CONFIG_BYTES) / 4;
    configU32.fill(0, wordBase, wordBase + EMITTER_CONFIG_BYTES / 4);
    configsDirty = true;
  }

  function setEmitter(handle: ParticleEmitterHandle, params: ParticleEmitterFrameParams): void {
    const slot = activeEmitters.get(handle.emitterSlot);
    if (!slot) return;
    slot.topoDepth = params.emitter.topoDepth;
    slot.isRibbon = params.emitter.render.mode === "ribbon";
    slot.hasDepthCollision = params.emitter.update.collision.mode === "depthBuffer";
    if (params.reset) slot.needsInit = true;
    packEmitterConfig(
      configF32,
      configU32,
      (handle.emitterSlot * EMITTER_CONFIG_BYTES) / 4,
      handle,
      params,
    );
    configsDirty = true;
    pendingSim = true;
  }

  function setDepthHistoryCamera(camera: Optional<DepthHistoryCamera>): void {
    currentDepthCamera = camera;
  }

  function markDepthHistoryWritten(viewId: string, width: number, height: number): void {
    if (viewId !== activeDepthViewId) return;
    wroteDepthThisFrame = true;
    wroteDepthDims = [width, height];
  }

  function anyDepthCollision(): boolean {
    for (const s of activeEmitters.values()) {
      if (s.hasDepthCollision) return true;
    }
    return false;
  }

  function markReset(handle: ParticleEmitterHandle): void {
    const slot = activeEmitters.get(handle.emitterSlot);
    if (slot) {
      slot.needsInit = true;
      pendingSim = true;
    }
  }

  function setForceFields(fields: readonly ParticleForceFieldInput[]): void {
    const count = Math.min(fields.length, MAX_FORCE_FIELDS);
    forceFieldCount = count;
    for (let i = 0; i < count; i++) {
      const f = fields[i] as ParticleForceFieldInput;
      const o = (i * FORCE_FIELD_BYTES) / 4;
      forceFieldsCpu[o + 0] = f.position[0];
      forceFieldsCpu[o + 1] = f.position[1];
      forceFieldsCpu[o + 2] = f.position[2];
      forceFieldsCpu[o + 3] = f.strength;
      const dx = f.direction[0];
      const dy = f.direction[1];
      const dz = f.direction[2];
      const len = Math.hypot(dx, dy, dz) || 1;
      forceFieldsCpu[o + 4] = dx / len;
      forceFieldsCpu[o + 5] = dy / len;
      forceFieldsCpu[o + 6] = dz / len;
      forceFieldsCpu[o + 7] = f.radius;
      forceFieldsCpu[o + 8] = f.halfExtents[0];
      forceFieldsCpu[o + 9] = f.halfExtents[1];
      forceFieldsCpu[o + 10] = f.halfExtents[2];
      forceFieldsCpu[o + 11] = f.falloff;
      forceFieldsCpu[o + 12] = FORCE_KIND_INDEX[f.kind];
      forceFieldsCpu[o + 13] = FORCE_SHAPE_INDEX[f.shape];
      forceFieldsCpu[o + 14] = f.frequency;
      forceFieldsCpu[o + 15] = 0;
    }
    forceFieldsDirty = true;
  }

  const feature: FrameFeature = {
    id: "icicle.particles.simulate",
    scope: "frame",
    after: ["icicle.gi"],
    publishes: [
      "icicle.particlePool",
      "icicle.particleLists",
      "icicle.particleCounters",
      "icicle.particleIndirect",
      "icicle.particleConfigs",
      "icicle.particleDepthHistory",
    ],
    setup(graph: GraphBuilder) {
      if (activeEmitters.size === 0) {
        wroteDepthThisFrame = false;
        wroteDepthDims = undefined;
        prevDepthCamera = undefined;
        activeDepthViewId = undefined;
        activeDepthSize = undefined;
        return;
      }

      const prevWroteDepth = wroteDepthThisFrame;
      const prevWroteDims = wroteDepthDims;
      wroteDepthThisFrame = false;
      wroteDepthDims = undefined;

      const hasDepthCol = anyDepthCollision();
      const depthCam =
        hasDepthCol &&
        currentDepthCamera &&
        currentDepthCamera.width > 0 &&
        currentDepthCamera.height > 0
          ? currentDepthCamera
          : undefined;
      let prevDepthH: Optional<GraphTexture>;
      let curDepthH: Optional<GraphTexture>;
      if (depthCam) {
        const hist = graph.history("icicle.particleDepthHistory", {
          format: "depth32float",
          size: [depthCam.width, depthCam.height],
        });
        prevDepthH = hist.previous;
        curDepthH = hist.current;
        activeDepthViewId = depthCam.viewId;
        activeDepthSize = [depthCam.width, depthCam.height];
        graph.publish("icicle.particleDepthHistory", curDepthH);
      } else {
        activeDepthViewId = undefined;
        activeDepthSize = undefined;
      }

      const particlesH = graph.importBuffer("particlePool", arena.particles);
      const listsH = graph.importBuffer("particleLists", arena.lists);
      const countersH = graph.importBuffer("particleCounters", arena.counters);
      const indirectH = graph.importBuffer("particleIndirect", arena.indirect);
      const configsH = graph.importBuffer("particleConfigs", arena.configs);
      const eventsH = graph.importBuffer("particleEvents", arena.events);

      // Re-renders without a new Extract (e.g. render.screenshot / pick) republish buffers without re-simulating.
      if (!pendingSim) {
        if (prevDepthH && curDepthH) {
          // Keep the history pair's usage mask identical across redraws so RenderGraph does not recreate it.
          graph.copyPass(
            "particles.depthHistoryKeep",
            {
              reads: [[prevDepthH, "sampled"]],
              writes: [[curDepthH, "copy-dst"]],
            },
            () => {},
          );
        }
        graph.publish("icicle.particlePool", particlesH);
        graph.publish("icicle.particleLists", listsH);
        graph.publish("icicle.particleCounters", countersH);
        graph.publish("icicle.particleIndirect", indirectH);
        graph.publish("icicle.particleConfigs", configsH);
        return;
      }

      const depthValid = Boolean(
        prevDepthH &&
          depthCam &&
          prevWroteDepth &&
          prevDepthCamera &&
          prevWroteDims &&
          prevWroteDims[0] === depthCam.width &&
          prevWroteDims[1] === depthCam.height &&
          prevDepthCamera.width === depthCam.width &&
          prevDepthCamera.height === depthCam.height,
      );
      depthColCpu.fill(0);
      if (depthValid && prevDepthCamera) {
        depthColCpu.set(prevDepthCamera.clipFromWorld, 0);
        depthColCpu.set(prevDepthCamera.worldFromClip, 16);
        depthColCpu[32] = prevDepthCamera.cameraPos[0];
        depthColCpu[33] = prevDepthCamera.cameraPos[1];
        depthColCpu[34] = prevDepthCamera.cameraPos[2];
        depthColCpu[35] = 1.0;
        depthColCpu[36] = prevDepthCamera.width;
        depthColCpu[37] = prevDepthCamera.height;
        depthColCpu[38] = prevDepthCamera.isOrtho ? 1.0 : 0.0;
        depthColCpu[39] = 0.0;
        depthColCpu[40] = prevDepthCamera.cameraForward[0];
        depthColCpu[41] = prevDepthCamera.cameraForward[1];
        depthColCpu[42] = prevDepthCamera.cameraForward[2];
        depthColCpu[43] = 0.0;
      }
      device.queue.writeBuffer(depthCollisionUniform, 0, depthColCpu);
      prevDepthCamera = depthCam;

      // Optional Global SDF collision handles published by `icicle.gi`.
      let sdfTexH: Optional<GraphTexture>;
      let sdfUniformH: Optional<GraphBuffer>;
      try {
        sdfTexH = graph.published("icicle.globalSdf") as GraphTexture;
        sdfUniformH = graph.published("icicle.globalSdfUniforms") as GraphBuffer;
      } catch {
        sdfTexH = undefined;
        sdfUniformH = undefined;
      }

      const activeList = [...activeEmitters.values()].sort(
        (a, b) => a.handle.emitterSlot - b.handle.emitterSlot,
      );
      const maxSlotPlus1 = (activeList[activeList.length - 1]?.handle.emitterSlot ?? 0) + 1;
      let maxDepth = 0;
      for (const s of activeList) {
        if (s.topoDepth > maxDepth) maxDepth = s.topoDepth;
      }
      const depthCount = Math.min(maxDepth + 1, 16);

      // Upload configs, force fields, and uniform tables before compute pass.
      if (configsDirty) {
        device.queue.writeBuffer(
          arena.configs,
          0,
          configCpu,
          0,
          maxSlotPlus1 * EMITTER_CONFIG_BYTES,
        );
        configsDirty = false;
      }
      if (forceFieldsDirty) {
        if (forceFieldCount > 0) {
          device.queue.writeBuffer(
            forceFieldsBuf,
            0,
            forceFieldsCpu.buffer,
            0,
            forceFieldCount * FORCE_FIELD_BYTES,
          );
        }
        forceFieldsDirty = false;
      }
      device.queue.writeBuffer(
        simFrameUniform,
        0,
        new Uint32Array([maxSlotPlus1, forceFieldCount, 0, 0]),
      );
      const ctrlData = new Uint32Array((depthCount * EMITTER_DISPATCH_STRIDE) / 4);
      for (let d = 0; d < depthCount; d++) {
        const w = (d * EMITTER_DISPATCH_STRIDE) / 4;
        ctrlData[w] = maxSlotPlus1;
        ctrlData[w + 1] = d;
      }
      device.queue.writeBuffer(controlUniforms, 0, ctrlData);

      const reads: Access[] = [
        [configsH, "storage"],
        [indirectH, "indirect"],
        ...(sdfTexH ? ([[sdfTexH, "sampled"]] as Access[]) : []),
        ...(sdfUniformH ? ([[sdfUniformH, "uniform"]] as Access[]) : []),
        ...(prevDepthH ? ([[prevDepthH, "sampled"]] as Access[]) : []),
      ];
      const writes: Access[] = [
        [particlesH, "storage"],
        [listsH, "storage"],
        [countersH, "storage"],
        [indirectH, "storage"],
        [eventsH, "storage"],
      ];

      graph.computePass(
        "particles.simulate",
        { reads, writes },
        (pass: GPUComputePassEncoder, resources: PassResources) => {
          const pPrepSpawn = pipePrepareSpawn.pipeline;
          const pPrepSim = pipePrepareSim.pipeline;
          const pFinalize = pipeFinalize.pipeline;
          const pInit = pipeInitDead.pipeline;
          const pSpawn = pipeSpawn.pipeline;
          const pSim = pipeSimulate.pipeline;
          if (!pPrepSpawn || !pPrepSim || !pFinalize || !pInit || !pSpawn || !pSim) return;

          const pBuf = resources.buffer(particlesH);
          const lBuf = resources.buffer(listsH);
          const cBuf = resources.buffer(countersH);
          const iBuf = resources.buffer(indirectH);
          const cfgBuf = resources.buffer(configsH);
          const evBuf = resources.buffer(eventsH);

          const controlGroup = device.createBindGroup({
            label: "icicle.particles.control.bg",
            layout: controlGroupLayout,
            entries: [
              { binding: 0, resource: { buffer: controlUniforms, offset: 0, size: 16 } },
              { binding: 1, resource: { buffer: cfgBuf } },
              { binding: 2, resource: { buffer: pBuf } },
              { binding: 3, resource: { buffer: cBuf } },
              { binding: 4, resource: { buffer: iBuf } },
            ],
          });
          const simGroup0 = device.createBindGroup({
            label: "icicle.particles.sim.bg0",
            layout: simGroup0Layout,
            entries: [
              { binding: 0, resource: { buffer: simFrameUniform } },
              { binding: 1, resource: { buffer: cfgBuf } },
              { binding: 2, resource: { buffer: forceFieldsBuf } },
              { binding: 3, resource: { buffer: pBuf } },
              { binding: 4, resource: { buffer: lBuf } },
              { binding: 5, resource: { buffer: cBuf } },
              { binding: 6, resource: { buffer: evBuf } },
            ],
          });
          const sdfGroup1 =
            sdfTexH && sdfUniformH
              ? device.createBindGroup({
                  label: "icicle.particles.sdf.bg1",
                  layout: sdfGroup1Layout,
                  entries: [
                    { binding: 0, resource: { buffer: resources.buffer(sdfUniformH) } },
                    {
                      binding: 1,
                      resource: resources.texture(sdfTexH).createView({ dimension: "3d" }),
                    },
                    { binding: 2, resource: sdfSampler },
                  ],
                })
              : dummySdfGroup;
          const dispatchGroup2 = device.createBindGroup({
            label: "icicle.particles.dispatch.bg2",
            layout: dispatchGroup2Layout,
            entries: [
              { binding: 0, resource: { buffer: arena.dispatchUniforms, offset: 0, size: 16 } },
            ],
          });
          const depthGroup3 = prevDepthH
            ? device.createBindGroup({
                label: "icicle.particles.depth.bg3",
                layout: depthGroup3Layout,
                entries: [
                  { binding: 0, resource: { buffer: depthCollisionUniform } },
                  { binding: 1, resource: resources.texture(prevDepthH).createView() },
                ],
              })
            : dummyDepthGroup;

          // Pass 0: initialize dead list for newly allocated or reset emitters.
          let boundSim = false;
          for (const slot of activeList) {
            if (!slot.needsInit) continue;
            if (!boundSim) {
              pass.setPipeline(pInit);
              pass.setBindGroup(0, simGroup0);
              pass.setBindGroup(1, sdfGroup1);
              pass.setBindGroup(3, depthGroup3);
              boundSim = true;
            }
            pass.setBindGroup(2, dispatchGroup2, [
              slot.handle.emitterSlot * EMITTER_DISPATCH_STRIDE,
            ]);
            pass.dispatchWorkgroups(Math.ceil(slot.handle.capacity / WORKGROUP_SIZE));
            slot.needsInit = false;
          }

          const ctrlWg = Math.ceil(maxSlotPlus1 / WORKGROUP_SIZE);

          // Topological depth passes for same-frame multi-level sub-emitter cascades.
          for (let d = 0; d < depthCount; d++) {
            const depthEmitters = activeList.filter((s) => s.topoDepth === d);
            if (depthEmitters.length === 0) continue;

            // prepare_spawn(d)
            pass.setPipeline(pPrepSpawn);
            pass.setBindGroup(0, controlGroup, [d * EMITTER_DISPATCH_STRIDE]);
            pass.dispatchWorkgroups(ctrlWg);

            // spawn(d) via indirect dispatch
            pass.setPipeline(pSpawn);
            pass.setBindGroup(0, simGroup0);
            pass.setBindGroup(1, sdfGroup1);
            pass.setBindGroup(3, depthGroup3);
            for (const slot of depthEmitters) {
              const e = slot.handle.emitterSlot;
              pass.setBindGroup(2, dispatchGroup2, [e * EMITTER_DISPATCH_STRIDE]);
              pass.dispatchWorkgroupsIndirect(iBuf, e * EMITTER_INDIRECT_BYTES + 32);
            }

            // prepare_sim(d)
            pass.setPipeline(pPrepSim);
            pass.setBindGroup(0, controlGroup, [d * EMITTER_DISPATCH_STRIDE]);
            pass.dispatchWorkgroups(ctrlWg);

            // simulate(d) via indirect dispatch
            pass.setPipeline(pSim);
            pass.setBindGroup(0, simGroup0);
            pass.setBindGroup(1, sdfGroup1);
            pass.setBindGroup(3, depthGroup3);
            for (const slot of depthEmitters) {
              const e = slot.handle.emitterSlot;
              pass.setBindGroup(2, dispatchGroup2, [e * EMITTER_DISPATCH_STRIDE]);
              pass.dispatchWorkgroupsIndirect(iBuf, e * EMITTER_INDIRECT_BYTES);
            }
          }

          // Pass 5: finalize_indirect (flip ping-pong, trim ribbons, populate drawIndirect args)
          pass.setPipeline(pFinalize);
          pass.setBindGroup(0, controlGroup, [0]);
          pass.dispatchWorkgroups(ctrlWg);
          pendingSim = false;
        },
      );

      graph.output(countersH);
      graph.publish("icicle.particlePool", particlesH);
      graph.publish("icicle.particleLists", listsH);
      graph.publish("icicle.particleCounters", countersH);
      graph.publish("icicle.particleIndirect", indirectH);
      graph.publish("icicle.particleConfigs", configsH);
    },
  };

  async function readBufferU32(
    src: GPUBuffer,
    offset: number,
    bytes: number,
  ): Promise<Uint32Array> {
    const staging = device.createBuffer({
      label: "icicle.particles.readback",
      size: bytes,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const enc = device.createCommandEncoder();
    enc.copyBufferToBuffer(src, offset, staging, 0, bytes);
    device.queue.submit([enc.finish()]);
    await staging.mapAsync(GPUMapMode.READ);
    const copy = new Uint32Array(staging.getMappedRange().slice(0));
    staging.unmap();
    staging.destroy();
    return copy;
  }

  async function readCounters(handle: ParticleEmitterHandle): Promise<ParticleCounterSnapshot> {
    const e = handle.emitterSlot;
    const [c, ind] = await Promise.all([
      readBufferU32(arena.counters, e * EMITTER_COUNTER_BYTES, EMITTER_COUNTER_BYTES),
      readBufferU32(arena.indirect, e * EMITTER_INDIRECT_BYTES, EMITTER_INDIRECT_BYTES),
    ]);
    return {
      alive: c[0] as number,
      pingPong: c[1] as number,
      deadTop: c[5] as number,
      eventCount: c[6] as number,
      drawVertexCount: ind[4] as number,
      drawInstanceCount: ind[5] as number,
    };
  }

  async function readParticles(handle: ParticleEmitterHandle): Promise<ReadbackParticle[]> {
    const snap = await readCounters(handle);
    if (snap.alive === 0) return [];
    const slotState = activeEmitters.get(handle.emitterSlot);
    const isRibbon = slotState?.isRibbon ?? false;
    const base = handle.particleBase;
    const cap = handle.capacity;

    let indices: number[];
    if (isRibbon) {
      const c = await readBufferU32(
        arena.counters,
        handle.emitterSlot * EMITTER_COUNTER_BYTES,
        EMITTER_COUNTER_BYTES,
      );
      const head = c[7] as number;
      indices = Array.from({ length: snap.alive }, (_, i) => base + ((head + i) % cap));
    } else {
      const listOffset = (3 * base + (snap.pingPong === 0 ? cap : 2 * cap)) * 4;
      const aliveList = await readBufferU32(arena.lists, listOffset, snap.alive * 4);
      indices = [...aliveList];
    }

    const rawU32 = await readBufferU32(
      arena.particles,
      base * PARTICLE_BYTES,
      cap * PARTICLE_BYTES,
    );
    const rawF32 = new Float32Array(rawU32.buffer);
    const out: ReadbackParticle[] = [];
    for (const globalSlot of indices) {
      const local = globalSlot - base;
      const w = local * 16;
      out.push({
        x: rawF32[w + 0] as number,
        y: rawF32[w + 1] as number,
        z: rawF32[w + 2] as number,
        age: rawF32[w + 3] as number,
        vx: rawF32[w + 4] as number,
        vy: rawF32[w + 5] as number,
        vz: rawF32[w + 6] as number,
        lifetime: rawF32[w + 7] as number,
        color: [
          rawF32[w + 8] as number,
          rawF32[w + 9] as number,
          rawF32[w + 10] as number,
          rawF32[w + 11] as number,
        ],
        size: rawF32[w + 12] as number,
        rotation: rawF32[w + 13] as number,
        angularVelocity: rawF32[w + 14] as number,
        seedRibbon: rawU32[w + 15] as number,
      });
    }
    // Sort by spawn sequence id for deterministic comparison independent of atomic append order.
    out.sort((a, b) => (a.seedRibbon & 0xfffff) - (b.seedRibbon & 0xfffff));
    return out;
  }

  return {
    session,
    feature,
    get activeEmitterCount() {
      return activeEmitters.size;
    },
    get totalAllocatedCapacity() {
      return totalAllocatedCapacity;
    },
    get gpuBytes() {
      return (
        arena.particles.size +
        arena.lists.size +
        arena.counters.size +
        arena.indirect.size +
        arena.configs.size +
        arena.events.size +
        forceFieldsBuf.size
      );
    },
    get particlesBuffer() {
      return arena.particles;
    },
    get listsBuffer() {
      return arena.lists;
    },
    get countersBuffer() {
      return arena.counters;
    },
    get indirectBuffer() {
      return arena.indirect;
    },
    get configsBuffer() {
      return arena.configs;
    },
    get depthHistoryViewId() {
      return activeDepthViewId;
    },
    get depthHistorySize() {
      return activeDepthSize;
    },
    allocate,
    free,
    setEmitter,
    setForceFields,
    setDepthHistoryCamera,
    markDepthHistoryWritten,
    markReset,
    readCounters,
    readParticles,
    async ready() {
      await session.pipelines.ready();
      for (const p of allPipelines) {
        if (p.status === "failed") {
          const msg = p.diagnostics.map((d) => d.message).join("\n");
          throw new Error(`Particle compute pipeline failed: ${msg}`);
        }
      }
    },
    destroy() {
      arena.particles.destroy();
      arena.lists.destroy();
      arena.counters.destroy();
      arena.indirect.destroy();
      arena.configs.destroy();
      arena.events.destroy();
      arena.dispatchUniforms.destroy();
      simFrameUniform.destroy();
      controlUniforms.destroy();
      forceFieldsBuf.destroy();
      dummySdfUniform.destroy();
      dummySdfTex.destroy();
      depthCollisionUniform.destroy();
      dummyDepthTex.destroy();
    },
  };
}
