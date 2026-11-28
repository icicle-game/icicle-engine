import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  CachedPipeline,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
  ViewContext,
  ViewFeature,
} from "@icicle-engine/gpu";
import type { CameraView } from "../extract/camera.ts";
import { clipFromWorld } from "../extract/camera.ts";
import type { Lighting } from "../forward-plus/forward-plus.ts";
import { icicleLibrary } from "../forward-plus/shading-models.ts";
import { fitCascade, invert } from "../forward-plus/view-math.ts";
import { ddgiBindResources, ddgiGraphBinding } from "../gi/ddgi-binding.ts";
import { type GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import type { ViewMode } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";
import {
  type DepthHistoryCamera,
  EMITTER_DISPATCH_STRIDE,
  EMITTER_INDIRECT_BYTES,
  type ParticleEmitterHandle,
  type ParticleSimulator,
  particleSimLibrary,
} from "./sim.ts";
import {
  createParticleBitonicSorter,
  type PlannedSortBatch,
  type SortBatchSpec,
  type SortCamera,
} from "./sort.ts";
import type { VfxBlendMode, VfxRenderMode, VfxSortMode } from "./vfx-asset.ts";

const vertexStage = 1;
const fragmentStage = 2;

const VIEW_UNIFORM_BYTES = 272; // 17 * 16B
const DRAW_UNIFORM_STRIDE = EMITTER_DISPATCH_STRIDE; // 256B dynamic alignment

const SKIP_VIEW_MODES = new Set<ViewMode>([
  "normals",
  "depth",
  "instances",
  "clusters",
  "lod",
  "triangles",
  "giIrradiance",
  "giProbes",
  "globalSdf",
  "motionVectors",
]);

const renderCommonWesl = /* wgsl */ `
import icicle_particles_common::{
  Particle, SortEntry, EmitterCountersRead, EmitterGpuConfig,
  PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_ALIGN_TO_VELOCITY,
  pcg_hash, sample_size_curve, sample_color_curve, transform_point, transform_vector
};
import icicle_texture::sample;
import icicle::gi::{set_hemisphere, set_gi_context, irradiance};

struct ParticleViewUniform {
  clip_from_world: mat4x4f,
  light_clip_from_world: mat4x4f,
  camera_pos: vec4f,
  camera_right: vec4f,
  camera_up: vec4f,
  inv_proj_zw: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  /** x: normal shadow bias, y: depth shadow bias, z: has_depth (0 or 1), w: has_shadow (0 or 1). */
  shadow_flags: vec4f,
}

struct EmitterDrawUniform {
  emitter_index: u32,
  mesh_vertex_base: u32,
  mesh_static_vertex_base: u32,
  mesh_first_cluster: u32,
  mesh_cluster_count: u32,
  unlit_override: u32,
  sort_offset: u32,
  pad1: u32,
}

@group(0) @binding(0) var<uniform> view: ParticleViewUniform;
@group(0) @binding(1) var<storage, read> particles: array<Particle>;
@group(0) @binding(2) var<storage, read> lists: array<u32>;
@group(0) @binding(3) var<storage, read> configs: array<EmitterGpuConfig>;
@group(0) @binding(4) var<storage, read> counters: array<EmitterCountersRead>;
@group(0) @binding(5) var<storage, read> geometry: array<u32>;
@group(0) @binding(6) var scene_depth: texture_depth_2d;
@group(0) @binding(7) var shadow_map: texture_depth_2d_array;
@group(0) @binding(8) var shadow_sampler: sampler_comparison;
@group(0) @binding(9) var<storage, read> sort_entries: array<SortEntry>;

@group(2) @binding(0) var<uniform> draw_em: EmitterDrawUniform;

struct Varyings {
  @builtin(position) clip: vec4f,
  @location(0) world: vec3f,
  @location(1) normal: vec3f,
  @location(2) uv: vec2f,
  @location(3) color: vec4f,
  @location(4) quad_uv: vec2f,
  @location(5) @interpolate(flat) emitter_index: u32,
}

/** Resolves (emitter_index, particle_slot) from either sorted entries or alive list; returns x=0xffffffffu if inactive. */
fn resolve_particle_slot(particle_idx: u32) -> vec2u {
  if (draw_em.sort_offset != 0xffffffffu) {
    let entry = sort_entries[draw_em.sort_offset + particle_idx];
    if (entry.key == 0xffffffffu) { return vec2u(0xffffffffu, 0u); }
    return vec2u(entry.emitter, entry.slot);
  }
  let e = draw_em.emitter_index;
  let cnt = counters[e];
  if (particle_idx >= cnt.alive_in) { return vec2u(0xffffffffu, 0u); }
  let cfg0 = configs[e];
  let base = cfg0.pool.x;
  let cap = cfg0.pool.y;
  let alive_base = select(3u * base + cap, 3u * base + 2u * cap, cnt.ping_pong != 0u);
  return vec2u(e, lists[alive_base + particle_idx]);
}

fn flipbook_uv(cfg: EmitterGpuConfig, base_uv: vec2f, age: f32, life: f32, seed: u32) -> vec2f {
  let cols = max((cfg.render_u.w >> 16u) & 0xffu, 1u);
  let rows = max((cfg.render_u.w >> 24u) & 0xffu, 1u);
  let total = cols * rows;
  if (total <= 1u) { return base_uv; }

  let f_min = cfg.init_ang_fb.z;
  let f_max = cfg.init_ang_fb.w;
  let r0 = f32(pcg_hash(seed ^ 0x45d9f3bu) >> 8u) * (1.0 / 16777216.0);
  var frame = mix(f_min, f_max, r0);
  if (cfg.turb_fb.z > 0.0) {
    frame += age * cfg.turb_fb.z;
  } else if (cfg.turb_fb.w > 0.0) {
    frame += (age / max(life, 1e-4)) * cfg.turb_fb.w * f32(total);
  }
  let idx = u32(max(floor(frame), 0.0)) % total;
  let col = idx % cols;
  let row = idx / cols;
  let cell = vec2f(1.0 / f32(cols), 1.0 / f32(rows));
  return (vec2f(f32(col), f32(row)) + base_uv) * cell;
}

fn linear_depth(ndc_z: f32) -> f32 {
  let vz = view.inv_proj_zw.x * ndc_z + view.inv_proj_zw.y;
  let vw = view.inv_proj_zw.z * ndc_z + view.inv_proj_zw.w;
  return -vz / max(abs(vw), 1e-6) * sign(vw);
}

fn soft_fade(frag_pos: vec4f, fade_dist: f32) -> f32 {
  if (fade_dist <= 0.0 || view.shadow_flags.z < 0.5) { return 1.0; }
  let dims = textureDimensions(scene_depth);
  let px = clamp(vec2i(frag_pos.xy), vec2i(0), vec2i(dims) - vec2i(1));
  let scene_z = textureLoad(scene_depth, px, 0);
  if (scene_z <= 0.0) { return 1.0; }
  let delta = linear_depth(scene_z) - linear_depth(frag_pos.z);
  return saturate(delta / fade_dist);
}

fn particle_sun_shadow(world: vec3f, n: vec3f) -> f32 {
  if (view.shadow_flags.w < 0.5) { return 1.0; }
  let p = view.light_clip_from_world * vec4f(world + n * view.shadow_flags.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(shadow_map, shadow_sampler, at, 0, p.z + view.shadow_flags.y);
}

fn shade_particle(in: Varyings, is_mesh: bool) -> vec4f {
  let cfg = configs[in.emitter_index];
  let tex_handle = cfg.shape_meta.w;
  let texel = select(vec4f(1.0), sample(tex_handle, in.uv, dpdx(in.uv), dpdy(in.uv)), tex_handle != 0u);
  let base_col = texel * in.color;
  let soft = soft_fade(in.clip, cfg.collision_params.w);
  let alpha = base_col.a * soft;
  if (alpha <= 1e-4) { discard; }

  var rgb = base_col.rgb;
  let lit_flag = u32(cfg.render_params.w) >= 4u;
  if (lit_flag && draw_em.unlit_override == 0u) {
    let view_dir = normalize(view.camera_pos.xyz - in.world);
    var n = normalize(in.normal);
    if (!is_mesh) {
      // Soft spherical normal over billboard/ribbon quad for smooth volume shading.
      let q = in.quad_uv * 2.0 - 1.0;
      let cam_fwd = normalize(view.camera_pos.xyz - in.world);
      n = normalize(view.camera_right.xyz * q.x - view.camera_up.xyz * q.y + cam_fwd * 0.7);
    }
    let l_dir = normalize(view.sun_direction.xyz);
    let wrap_ndl = saturate(dot(n, l_dir) * 0.5 + 0.5);
    let shadow = particle_sun_shadow(in.world, n);
    let direct = view.sun_color.rgb * (wrap_ndl * shadow);

    set_hemisphere(view.sky.rgb, view.ground.rgb);
    set_gi_context(in.world, n, view_dir);
    let indirect = irradiance(n);
    rgb = rgb * (direct + indirect);
  }

  let blend_kind = u32(cfg.render_params.w) & 3u;
  if (blend_kind == 2u) {
    // additive encoded in premultiplied pipeline via alpha = 0
    return vec4f(rgb * alpha, 0.0);
  }
  // Both premultiplied and alpha blend share the premultiplied (one, one-minus-src-alpha) pipeline.
  return vec4f(rgb * alpha, alpha);
}
struct ParticleReactiveOut {
  @location(0) color: vec4f,
  @location(1) reactive: vec4f,
}

fn particle_reactive_value(c: vec4f) -> f32 {
  let luma = dot(max(c.rgb, vec3f(0.0)), vec3f(0.2126, 0.7152, 0.0722));
  return saturate(c.a * 0.9 + min(luma, 1.0) * 0.6);
}
`;

const billboardWesl = /* wgsl */ `
import icicle_particles_render::{
  view, particles, configs, resolve_particle_slot, Varyings, flipbook_uv, shade_particle,
  ParticleReactiveOut, particle_reactive_value
};
import icicle_particles_common::{
  PARTICLE_FLAG_LOCAL_SPACE, sample_size_curve, sample_color_curve, transform_point, transform_vector
};

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
  var out: Varyings;
  let resolved = resolve_particle_slot(inst);
  if (resolved.x == 0xffffffffu) { return out; }
  let e = resolved.x;
  let slot = resolved.y;
  let cfg = configs[e];
  let p = particles[slot];

  let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
  let world_pos = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
  let world_vel = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

  let u = saturate(p.pos_age.w / max(p.vel_life.w, 1e-4));
  let sz = p.size * sample_size_curve(cfg, u);
  let col = p.color * sample_color_curve(cfg, u);

  var corners = array<vec2f, 6>(
    vec2f(-0.5, -0.5), vec2f(0.5, -0.5), vec2f(-0.5, 0.5),
    vec2f(-0.5, 0.5), vec2f(0.5, -0.5), vec2f(0.5, 0.5),
  );
  let c = corners[v % 6u];
  let q_uv = vec2f(c.x + 0.5, 0.5 - c.y);

  let mode = cfg.render_u.x;
  var axis_x = view.camera_right.xyz;
  var axis_y = view.camera_up.xyz;
  var half_w = sz;
  var half_h = sz;

  if (mode == 1u) {
    // stretchedBillboard: align Y axis along velocity
    let speed = length(world_vel);
    let to_cam = normalize(view.camera_pos.xyz - world_pos);
    let vel_dir = select(view.camera_up.xyz, world_vel / speed, speed > 1e-4);
    let side_raw = cross(vel_dir, to_cam);
    let side_len = length(side_raw);
    axis_x = select(view.camera_right.xyz, side_raw / side_len, side_len > 1e-4);
    axis_y = vel_dir;
    half_h = max(sz + speed * cfg.render_params.x, cfg.render_params.y);
  } else if (mode == 2u) {
    // horizontalBillboard: flat XZ plane
    let cr = cos(p.rotation);
    let sr = sin(p.rotation);
    axis_x = vec3f(cr, 0.0, sr);
    axis_y = vec3f(-sr, 0.0, cr);
  } else {
    // standard camera-facing billboard with spin
    let cr = cos(p.rotation);
    let sr = sin(p.rotation);
    axis_x = view.camera_right.xyz * cr + view.camera_up.xyz * sr;
    axis_y = -view.camera_right.xyz * sr + view.camera_up.xyz * cr;
  }

  let wp = world_pos + axis_x * (c.x * half_w) + axis_y * (c.y * half_h);
  out.clip = view.clip_from_world * vec4f(wp, 1.0);
  out.world = wp;
  out.normal = normalize(view.camera_pos.xyz - wp);
  out.uv = flipbook_uv(cfg, q_uv, p.pos_age.w, p.vel_life.w, p.seed_ribbon);
  out.color = col;
  out.quad_uv = q_uv;
  out.emitter_index = e;
  return out;
}

@fragment fn fs(in: Varyings) -> @location(0) vec4f {
  return shade_particle(in, false);
}

@fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
  let c = shade_particle(in, false);
  return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
}
`;

const ribbonWesl = /* wgsl */ `
import icicle_particles_render::{
  view, particles, configs, counters, draw_em, Varyings, shade_particle,
  ParticleReactiveOut, particle_reactive_value
};
import icicle_particles_common::{
  Particle, EmitterGpuConfig,
  PARTICLE_FLAG_LOCAL_SPACE, sample_size_curve, sample_color_curve, transform_point
};

fn ribbon_node(cfg: EmitterGpuConfig, head: u32, idx: u32) -> Particle {
  let slot = cfg.pool.x + ((head + idx) % cfg.pool.y);
  return particles[slot];
}

fn node_world(cfg: EmitterGpuConfig, p: Particle) -> vec3f {
  let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
  return select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
}

fn ribbon_side(tangent: vec3f, world_pos: vec3f) -> vec3f {
  let to_cam = normalize(view.camera_pos.xyz - world_pos);
  let c = cross(tangent, to_cam);
  let len = length(c);
  return select(view.camera_right.xyz, c / len, len > 1e-4);
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
  var out: Varyings;
  let e = draw_em.emitter_index;
  let cfg = configs[e];
  let cnt = counters[e];
  let ring_count = cnt.alive_in;
  if (ring_count < 2u || inst + 1u >= ring_count) { return out; }

  let head = cnt.ring_head;
  let i_prev = select(0u, inst - 1u, inst > 0u);
  let i_next = min(inst + 2u, ring_count - 1u);

  let p_prev = ribbon_node(cfg, head, i_prev);
  let p0 = ribbon_node(cfg, head, inst);
  let p1 = ribbon_node(cfg, head, inst + 1u);
  let p_next = ribbon_node(cfg, head, i_next);

  let w_prev = node_world(cfg, p_prev);
  let w0 = node_world(cfg, p0);
  let w1 = node_world(cfg, p1);
  let w_next = node_world(cfg, p_next);

  let t0_raw = w1 - w_prev;
  let t1_raw = w_next - w0;
  let t0 = select(vec3f(0.0, 1.0, 0.0), normalize(t0_raw), length(t0_raw) > 1e-5);
  let t1 = select(t0, normalize(t1_raw), length(t1_raw) > 1e-5);

  let side0 = ribbon_side(t0, w0);
  let side1 = ribbon_side(t1, w1);

  let u0 = saturate(p0.pos_age.w / max(p0.vel_life.w, 1e-4));
  let u1 = saturate(p1.pos_age.w / max(p1.vel_life.w, 1e-4));
  let base_w = cfg.render_params.z;
  let hw0 = 0.5 * base_w * sample_size_curve(cfg, u0);
  let hw1 = 0.5 * base_w * sample_size_curve(cfg, u1);
  let col0 = p0.color * sample_color_curve(cfg, u0);
  let col1 = p1.color * sample_color_curve(cfg, u1);

  // Quad corners: 0=(0,-1), 1=(1,-1), 2=(0,+1), 3=(0,+1), 4=(1,-1), 5=(1,+1)
  var seg_u = array<f32, 6>(0.0, 1.0, 0.0, 0.0, 1.0, 1.0);
  var seg_s = array<f32, 6>(-1.0, -1.0, 1.0, 1.0, -1.0, 1.0);
  let along = seg_u[v % 6u];
  let across = seg_s[v % 6u];

  let wp = select(w0 + side0 * (across * hw0), w1 + side1 * (across * hw1), along > 0.5);
  let col = select(col0, col1, along > 0.5);

  let denom = max(f32(ring_count - 1u), 1.0);
  let uv_u_stretch = (f32(inst) + along) / denom;
  let uv_u_tile = (f32(inst) + along) / max(cfg.extra_params.x, 1e-4);
  let uv_u = select(uv_u_stretch, uv_u_tile, cfg.extra_params.y > 0.5);
  let uv_v = across * 0.5 + 0.5;

  out.clip = view.clip_from_world * vec4f(wp, 1.0);
  out.world = wp;
  out.normal = normalize(view.camera_pos.xyz - wp);
  out.uv = vec2f(uv_u, uv_v);
  out.color = col;
  out.quad_uv = vec2f(along, uv_v);
  out.emitter_index = e;
  return out;
}

@fragment fn fs(in: Varyings) -> @location(0) vec4f {
  return shade_particle(in, false);
}

@fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
  let c = shade_particle(in, false);
  return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
}
`;

const meshWesl = /* wgsl */ `
import icicle_particles_render::{
  view, particles, configs, geometry, draw_em, resolve_particle_slot, Varyings, flipbook_uv, shade_particle,
  ParticleReactiveOut, particle_reactive_value
};
import icicle_particles_common::{
  PARTICLE_FLAG_LOCAL_SPACE, PARTICLE_FLAG_ALIGN_TO_VELOCITY,
  pcg_hash, sample_size_curve, sample_color_curve, transform_point, transform_vector
};
import icicle_geometry::{cluster, cluster_vertex, position, normal, uv};

fn rodrigues(v: vec3f, axis: vec3f, angle: f32) -> vec3f {
  let c = cos(angle);
  let s = sin(angle);
  return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
}

fn deterministic_axis(seed: u32) -> vec3f {
  let h0 = f32(pcg_hash(seed ^ 0x13579bdfu) >> 8u) * (1.0 / 16777216.0);
  let h1 = f32(pcg_hash(seed ^ 0x2468ace0u) >> 8u) * (1.0 / 16777216.0);
  let z = h0 * 2.0 - 1.0;
  let r = sqrt(max(0.0, 1.0 - z * z));
  let phi = h1 * 6.2831853;
  return vec3f(r * cos(phi), z, r * sin(phi));
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> Varyings {
  var out: Varyings;
  let clusters = max(draw_em.mesh_cluster_count, 1u);
  let p_idx = inst / clusters;
  let resolved = resolve_particle_slot(p_idx);
  if (resolved.x == 0xffffffffu) { return out; }
  let e = resolved.x;
  let slot = resolved.y;
  let cfg = configs[e];

  let cluster_idx = draw_em.mesh_first_cluster + (inst % clusters);
  let c = cluster(&geometry, cluster_idx);
  if (v / 3u >= c.triangle_count) { return out; }

  let p = particles[slot];

  let local_space = (cfg.pool.z & PARTICLE_FLAG_LOCAL_SPACE) != 0u;
  let world_pos = select(p.pos_age.xyz, transform_point(cfg, p.pos_age.xyz), local_space);
  let world_vel = select(p.vel_life.xyz, transform_vector(cfg, p.vel_life.xyz), local_space);

  let u = saturate(p.pos_age.w / max(p.vel_life.w, 1e-4));
  let sz = p.size * sample_size_curve(cfg, u);
  let col = p.color * sample_color_curve(cfg, u);

  let corner = cluster_vertex(&geometry, c, v);
  let l_pos = position(&geometry, draw_em.mesh_vertex_base + corner);
  let l_norm = normal(&geometry, draw_em.mesh_vertex_base + corner);
  let l_uv = uv(&geometry, draw_em.mesh_static_vertex_base + corner);

  var r_pos = l_pos;
  var r_norm = l_norm;
  let align_vel = (cfg.pool.z & PARTICLE_FLAG_ALIGN_TO_VELOCITY) != 0u;
  let speed = length(world_vel);
  if (align_vel && speed > 1e-4) {
    let fwd = world_vel / speed;
    let up_ref = select(vec3f(0.0, 1.0, 0.0), vec3f(1.0, 0.0, 0.0), abs(fwd.y) > 0.95);
    let right = normalize(cross(up_ref, fwd));
    let up = cross(fwd, right);
    r_pos = right * l_pos.x + up * l_pos.y + fwd * l_pos.z;
    r_norm = right * l_norm.x + up * l_norm.y + fwd * l_norm.z;
  } else {
    let axis = deterministic_axis(p.seed_ribbon);
    r_pos = rodrigues(l_pos, axis, p.rotation);
    r_norm = rodrigues(l_norm, axis, p.rotation);
  }

  let wp = world_pos + r_pos * sz;
  out.clip = view.clip_from_world * vec4f(wp, 1.0);
  out.world = wp;
  out.normal = normalize(r_norm);
  out.uv = flipbook_uv(cfg, l_uv, p.pos_age.w, p.vel_life.w, p.seed_ribbon);
  out.color = col;
  out.quad_uv = l_uv;
  out.emitter_index = e;
  return out;
}

@fragment fn fs(in: Varyings) -> @location(0) vec4f {
  return shade_particle(in, true);
}

@fragment fn fs_reactive(in: Varyings) -> ParticleReactiveOut {
  let c = shade_particle(in, true);
  return ParticleReactiveOut(c, vec4f(particle_reactive_value(c), 0.0, 0.0, 1.0));
}
`;

const particleRenderLibrary: ShaderLibrary = {
  name: "icicle_particles_render",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": renderCommonWesl,
    "./billboard.wesl": billboardWesl,
    "./ribbon.wesl": ribbonWesl,
    "./mesh.wesl": meshWesl,
  },
};

export interface ParticleMeshBinding {
  readonly vertexBase: number;
  readonly staticVertexBase: number;
  readonly firstCluster: number;
  readonly clusterCount: number;
}

export interface ParticleDrawEntry {
  readonly handle: ParticleEmitterHandle;
  readonly renderMode: VfxRenderMode;
  readonly blendMode: VfxBlendMode;
  readonly sortMode?: Optional<VfxSortMode>;
  readonly mesh?: Optional<ParticleMeshBinding>;
}

export interface ParticleRendererOptions {
  readonly session: GpuSession;
  readonly simulator: ParticleSimulator;
  readonly pages: TexturePages;
  readonly textures: TextureTable;
  readonly geometry?: Optional<GeometryPool>;
  readonly views: {
    readonly views: readonly CameraView[];
    readonly modes?: Optional<ReadonlyMap<string, ViewMode>>;
  };
  readonly shadowDistance?: Optional<number>;
  readonly shadowMapSize?: Optional<number>;
}

export interface ParticleRenderer {
  readonly renderFeature: ViewFeature;
  readonly render2dFeature: ViewFeature;
  lighting: Lighting;
  readonly drawsLastFrame: number;
  setDraws(draws: readonly ParticleDrawEntry[]): void;
  ready(): Promise<void>;
  destroy(): void;
}

const DEFAULT_LIGHTING: Lighting = {
  sunDirection: [0.4, 1.0, 0.3],
  sunColor: [3.0, 3.0, 3.0],
  sky: [0.3, 0.35, 0.4],
  ground: [0.1, 0.08, 0.06],
};

function writeViewUniform(
  out: Float32Array,
  view: CameraView,
  lighting: Lighting,
  hasDepth: boolean,
  hasShadow: boolean,
  shadowDistance: number,
  shadowMapSize: number,
): void {
  const unjitteredClip = clipFromWorld(view);
  const clip = view.jitteredProjection
    ? clipFromWorld({ projection: view.jitteredProjection, transform: view.transform })
    : unjitteredClip;
  const invProj = invert(view.jitteredProjection ?? view.projection);

  let lightClip: ArrayLike<number>;
  let texelMeters = 0.05;
  let depthPerMeter = 0.01;
  if (hasShadow) {
    const cascade = fitCascade(Array.from(unjitteredClip), lighting.sunDirection, {
      distance: shadowDistance,
      casters: shadowDistance,
      size: shadowMapSize,
    });
    lightClip = cascade.clipFromWorld;
    texelMeters = cascade.texel;
    depthPerMeter = cascade.depthPerMeter;
  } else {
    lightClip = new Float32Array(16);
  }

  // mat4 clip_from_world (0..15)
  out.set(clip, 0);
  // mat4 light_clip_from_world (16..31)
  out.set(lightClip, 16);
  // camera_pos (32..35)
  out[32] = view.transform[3] as number;
  out[33] = view.transform[7] as number;
  out[34] = view.transform[11] as number;
  out[35] = 1.0;
  // camera_right (36..39) = column 0 of camWorld (normalized)
  const rx = view.transform[0] as number;
  const ry = view.transform[4] as number;
  const rz = view.transform[8] as number;
  const rLen = Math.hypot(rx, ry, rz) || 1;
  out[36] = rx / rLen;
  out[37] = ry / rLen;
  out[38] = rz / rLen;
  out[39] = 0;
  // camera_up (40..43) = column 1 of camWorld (normalized)
  const ux = view.transform[1] as number;
  const uy = view.transform[5] as number;
  const uz = view.transform[9] as number;
  const uLen = Math.hypot(ux, uy, uz) || 1;
  out[40] = ux / uLen;
  out[41] = uy / uLen;
  out[42] = uz / uLen;
  out[43] = 0;
  // inv_proj_zw (44..47): row 2 & row 3 of invProj for columns 2 & 3
  out[44] = invProj[10] as number;
  out[45] = invProj[14] as number;
  out[46] = invProj[11] as number;
  out[47] = invProj[15] as number;
  // sun_direction (48..51)
  const [sx, sy, sz] = lighting.sunDirection;
  const sLen = Math.hypot(sx, sy, sz) || 1;
  out[48] = sx / sLen;
  out[49] = sy / sLen;
  out[50] = sz / sLen;
  out[51] = 0;
  // sun_color (52..55)
  out[52] = lighting.sunColor[0];
  out[53] = lighting.sunColor[1];
  out[54] = lighting.sunColor[2];
  out[55] = 0;
  // sky (56..59)
  out[56] = lighting.sky[0];
  out[57] = lighting.sky[1];
  out[58] = lighting.sky[2];
  out[59] = 0;
  // ground (60..63)
  out[60] = lighting.ground[0];
  out[61] = lighting.ground[1];
  out[62] = lighting.ground[2];
  out[63] = 0;
  // shadow_flags (64..67)
  out[64] = texelMeters * 2.0;
  out[65] = texelMeters * depthPerMeter * 2.0;
  out[66] = hasDepth ? 1 : 0;
  out[67] = hasShadow ? 1 : 0;
}

function sortCameraFromView(view: CameraView): SortCamera {
  const fx = -(view.transform[2] as number);
  const fy = -(view.transform[6] as number);
  const fz = -(view.transform[10] as number);
  const fLen = Math.hypot(fx, fy, fz) || 1;
  const isOrtho =
    Math.abs(view.projection[11] as number) < 1e-5 &&
    Math.abs((view.projection[15] as number) - 1) < 1e-5;
  return {
    cameraPos: [
      view.transform[3] as number,
      view.transform[7] as number,
      view.transform[11] as number,
    ],
    cameraForward: [fx / fLen, fy / fLen, fz / fLen],
    isOrtho,
  };
}

/** Extracts depth-buffer history projection & camera metadata from a 3D `CameraView`. */
export function depthCameraFromView(view: CameraView): DepthHistoryCamera {
  const clip = Array.from(clipFromWorld(view));
  const invClip = invert(clip);
  const sortCam = sortCameraFromView(view);
  const width = view.renderSize ? view.renderSize[0] : view.target.width;
  const height = view.renderSize ? view.renderSize[1] : view.target.height;
  return {
    viewId: view.id,
    width,
    height,
    clipFromWorld: clip,
    worldFromClip: invClip,
    ...sortCam,
  };
}

/** Creates 3D (`icicle.particles.render`) and 2D (`icicle.particles.render2d`) particle render features. */
export function createParticleRenderer(options: ParticleRendererOptions): ParticleRenderer {
  const { session, simulator, pages, textures, geometry, views } = options;
  const { device, tier } = session;
  const shadowDistance = options.shadowDistance ?? 50;
  const shadowMapSize = options.shadowMapSize ?? 2048;

  let lighting: Lighting = DEFAULT_LIGHTING;
  let drawList: ParticleDrawEntry[] = [];
  let drawsLastFrame = 0;
  const sorter = createParticleBitonicSorter(session);

  const libraries = new ShaderLibraries();
  libraries.register(icicleLibrary);
  libraries.register(geometryLibrary);
  libraries.register(pages.library);
  libraries.register(particleSimLibrary);
  libraries.register(particleRenderLibrary);
  const link = (root: string) => libraries.link({ root, tier, features: device.features });

  const renderGroup0Layout = device.createBindGroupLayout({
    label: "icicle.particles.render.g0",
    entries: [
      { binding: 0, visibility: vertexStage | fragmentStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: vertexStage, buffer: { type: "read-only-storage" } },
      { binding: 2, visibility: vertexStage, buffer: { type: "read-only-storage" } },
      {
        binding: 3,
        visibility: vertexStage | fragmentStage,
        buffer: { type: "read-only-storage" },
      },
      { binding: 4, visibility: vertexStage, buffer: { type: "read-only-storage" } },
      { binding: 5, visibility: vertexStage, buffer: { type: "read-only-storage" } },
      {
        binding: 6,
        visibility: fragmentStage,
        texture: { sampleType: "depth", viewDimension: "2d" },
      },
      {
        binding: 7,
        visibility: fragmentStage,
        texture: { sampleType: "depth", viewDimension: "2d-array" },
      },
      { binding: 8, visibility: fragmentStage, sampler: { type: "comparison" } },
      { binding: 9, visibility: vertexStage, buffer: { type: "read-only-storage" } },
    ],
  });
  const drawGroup2Layout = device.createBindGroupLayout({
    label: "icicle.particles.render.g2",
    entries: [
      {
        binding: 0,
        visibility: vertexStage | fragmentStage,
        buffer: { type: "uniform", hasDynamicOffset: true },
      },
    ],
  });
  const giRes = ddgiBindResources(session);
  const pipelineLayout = device.createPipelineLayout({
    label: "icicle.particles.renderLayout",
    bindGroupLayouts: [renderGroup0Layout, pages.layout, drawGroup2Layout, giRes.layout],
  });

  const shadowSampler = device.createSampler({
    label: "icicle.particles.shadowSampler",
    compare: "greater-equal",
    magFilter: "linear",
    minFilter: "linear",
  });
  const dummyDepth = session.createTexture({
    label: "icicle.particles.dummyDepth",
    format: "depth32float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT,
  });
  const dummyShadow = session.createTexture({
    label: "icicle.particles.dummyShadow",
    format: "depth32float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT,
  });
  const dummyGeom = session.createBuffer({
    label: "icicle.particles.dummyGeometry",
    size: 64,
    usage: GPUBufferUsage.STORAGE,
  });

  const premulBlend: GPUBlendState = {
    color: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
    alpha: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
  };
  const reactiveMaxBlend: GPUBlendState = {
    color: { operation: "max", srcFactor: "one", dstFactor: "one" },
    alpha: { operation: "max", srcFactor: "one", dstFactor: "one" },
  };

  type ShaderKind = "billboard" | "ribbon" | "mesh";
  const pipelines = new Map<string, CachedPipeline<GPURenderPipeline>>();

  function shaderKindOf(mode: VfxRenderMode): ShaderKind {
    if (mode === "ribbon") return "ribbon";
    if (mode === "mesh") return "mesh";
    return "billboard";
  }

  function pipelineFor(
    mode: VfxRenderMode,
    withDepth: boolean,
    withReactive = false,
  ): CachedPipeline<GPURenderPipeline> {
    const kind = shaderKindOf(mode);
    const depthKey = withDepth ? "3d" : "2d";
    const key = `icicle.particles.render/${kind}/${depthKey}${withReactive ? "/reactive" : ""}/${tier}`;
    let cached = pipelines.get(key);
    if (cached) return cached;
    const targets: GPUColorTargetState[] = withReactive
      ? [
          { format: "rgba16float", blend: premulBlend },
          { format: "r8unorm", blend: reactiveMaxBlend },
        ]
      : [{ format: "rgba16float", blend: premulBlend }];
    cached = session.pipelines.render(key, {
      shader: () => link(`icicle_particles_render::${kind}`),
      descriptor: {
        label: key,
        layout: pipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: withReactive ? "fs_reactive" : "fs",
          targets,
        },
        primitive: {
          topology: "triangle-list",
          cullMode: kind === "mesh" ? "back" : "none",
        },
        ...(withDepth
          ? {
              depthStencil: {
                format: "depth32float",
                depthWriteEnabled: false,
                depthCompare: "greater-equal",
              },
            }
          : {}),
      },
    });
    pipelines.set(key, cached);
    return cached;
  }

  const viewOf = (context: ViewContext): Optional<CameraView> =>
    views.views.find((v) => v.id === context.id);

  function copyDepthHistoryIfActive(
    graph: GraphBuilder,
    context: ViewContext,
    sceneDepth: Optional<GraphTexture>,
  ): void {
    const target = simulator.depthHistoryTarget;
    const view = viewOf(context);
    const depthW = view?.renderSize ? view.renderSize[0] : context.width;
    const depthH = view?.renderSize ? view.renderSize[1] : context.height;
    if (
      !sceneDepth ||
      !target ||
      target.viewId !== context.id ||
      target.width !== depthW ||
      target.height !== depthH
    ) {
      return;
    }
    let curDepthH: Optional<GraphTexture>;
    try {
      curDepthH = graph.published("icicle.particleDepthHistory") as GraphTexture;
    } catch {
      return;
    }
    graph.copyPass(
      "particles.depthHistory",
      {
        reads: [[sceneDepth, "copy-src"]],
        writes: [[curDepthH, "copy-dst"]],
      },
      (encoder, resources) => {
        const src = resources.texture(sceneDepth);
        const dst = resources.texture(curDepthH);
        if (src.width !== dst.width || src.height !== dst.height) return;
        encoder.copyTextureToTexture({ texture: src }, { texture: dst }, [src.width, src.height]);
        simulator.markDepthHistoryWritten(context.id, src.width, src.height);
      },
    );
  }

  function setupPass(graph: GraphBuilder, context: ViewContext, is3d: boolean): void {
    let sceneDepth: Optional<GraphTexture>;
    if (is3d) {
      try {
        sceneDepth = graph.published("icicle.sceneDepth") as GraphTexture;
      } catch {
        sceneDepth = undefined;
      }
      // Always capture primary 3D View depth history when active, even if particles are hidden or in a debug ViewMode.
      copyDepthHistoryIfActive(graph, context, sceneDepth);
    }

    if (drawList.length === 0 || simulator.activeEmitterCount === 0) return;
    const view = viewOf(context);
    if (!view) return;
    const viewMode = views.modes?.get(context.id) ?? "lit";
    if (SKIP_VIEW_MODES.has(viewMode)) return;

    // Request all needed pipelines up front so `ready()` settles them before first draw.
    const activeDraws = is3d ? drawList : drawList.filter((d) => d.renderMode !== "mesh");
    if (activeDraws.length === 0) return;

    const sceneColor = graph.published("icicle.sceneColor") as GraphTexture;
    let reactiveMask: Optional<GraphTexture>;
    if (is3d) {
      try {
        reactiveMask = graph.published("icicle.reactiveMask") as GraphTexture;
      } catch {
        reactiveMask = undefined;
      }
    }
    const withReactive = Boolean(reactiveMask);
    let shadowMap: Optional<GraphTexture>;
    if (is3d) {
      try {
        shadowMap = graph.published("icicle.shadowMap") as GraphTexture;
      } catch {
        shadowMap = undefined;
      }
    }

    let poolH: GraphBuffer;
    let listsH: GraphBuffer;
    let countersH: GraphBuffer;
    let indirectH: GraphBuffer;
    let configsH: GraphBuffer;
    try {
      poolH = graph.published("icicle.particlePool") as GraphBuffer;
      listsH = graph.published("icicle.particleLists") as GraphBuffer;
      countersH = graph.published("icicle.particleCounters") as GraphBuffer;
      indirectH = graph.published("icicle.particleIndirect") as GraphBuffer;
      configsH = graph.published("icicle.particleConfigs") as GraphBuffer;
    } catch {
      return;
    }

    let geomH: Optional<GraphBuffer>;
    if (is3d && geometry) {
      try {
        geomH = graph.published("icicle.geometryPool") as GraphBuffer;
      } catch {
        geomH = graph.importBuffer("particleGeometry", geometry.buffer);
      }
    }

    // Plan draw commands: interleave sorted alpha/premultiplied billboards into unified batches
    // (grouped by sortMode), sort other non-ribbon sorted emitters per emitter, and keep unsorted
    // / ribbon emitters on the zero-overhead fast path.
    interface PlannedDraw {
      readonly pipeline: CachedPipeline<GPURenderPipeline>;
      readonly bucket: string;
      readonly emitterSlot: number;
      readonly mesh?: Optional<ParticleMeshBinding>;
      readonly sortBatchIndex?: Optional<number>;
    }
    const sortSpecs: SortBatchSpec[] = [];
    const unifiedAlphaBatches = new Map<
      "byDistance" | "byAge",
      { readonly emitters: { readonly emitterSlot: number; readonly capacity: number }[] }
    >();
    const plannedDraws: PlannedDraw[] = [];

    for (const d of activeDraws) {
      const sortMode = d.sortMode ?? "none";
      const isSortable = sortMode !== "none" && d.renderMode !== "ribbon";
      if (!isSortable) {
        plannedDraws.push({
          pipeline: pipelineFor(d.renderMode, is3d, withReactive),
          bucket: `icicle.particles/${d.renderMode}/${d.blendMode}`,
          emitterSlot: d.handle.emitterSlot,
          ...(d.mesh ? { mesh: d.mesh } : {}),
        });
        continue;
      }

      const isAlphaBillboard =
        d.renderMode !== "mesh" && (d.blendMode === "alpha" || d.blendMode === "premultiplied");
      if (isAlphaBillboard) {
        let group = unifiedAlphaBatches.get(sortMode);
        if (!group) {
          const batchIdx = sortSpecs.length;
          group = { emitters: [] };
          unifiedAlphaBatches.set(sortMode, group);
          sortSpecs.push({
            emitters: group.emitters,
            sortMode,
            vertexCount: 6,
            clusterCount: 1,
          });
          plannedDraws.push({
            pipeline: pipelineFor("billboard", is3d, withReactive),
            bucket: `icicle.particles/billboard/sorted-${sortMode}`,
            emitterSlot: d.handle.emitterSlot,
            sortBatchIndex: batchIdx,
          });
        }
        group.emitters.push({
          emitterSlot: d.handle.emitterSlot,
          capacity: d.handle.capacity,
        });
      } else {
        const batchIdx = sortSpecs.length;
        sortSpecs.push({
          emitters: [{ emitterSlot: d.handle.emitterSlot, capacity: d.handle.capacity }],
          sortMode,
          vertexCount: d.renderMode === "mesh" ? 384 : 6,
          clusterCount: d.renderMode === "mesh" ? Math.max(1, d.mesh?.clusterCount ?? 1) : 1,
        });
        plannedDraws.push({
          pipeline: pipelineFor(d.renderMode, is3d, withReactive),
          bucket: `icicle.particles/${d.renderMode}/${d.blendMode}`,
          emitterSlot: d.handle.emitterSlot,
          ...(d.mesh ? { mesh: d.mesh } : {}),
          sortBatchIndex: batchIdx,
        });
      }
    }

    const sortRes =
      sortSpecs.length > 0
        ? sorter.encode(
            graph,
            is3d ? "particles.sort" : "particles.sort2d",
            sortSpecs,
            sortCameraFromView(view),
            { particles: poolH, lists: listsH, configs: configsH, counters: countersH },
          )
        : undefined;

    const viewBuf = graph.createBuffer(is3d ? "particleView" : "particleView2d", {
      size: VIEW_UNIFORM_BYTES,
    });
    const drawBuf = graph.createBuffer(is3d ? "particleDraws" : "particleDraws2d", {
      size: plannedDraws.length * DRAW_UNIFORM_STRIDE,
    });
    const viewData = new Float32Array(VIEW_UNIFORM_BYTES / 4);
    writeViewUniform(
      viewData,
      view,
      lighting,
      Boolean(sceneDepth),
      Boolean(shadowMap),
      shadowDistance,
      shadowMapSize,
    );
    const drawData = new Uint32Array((plannedDraws.length * DRAW_UNIFORM_STRIDE) / 4);
    const unlitOverride = viewMode === "unlit" ? 1 : 0;
    for (let i = 0; i < plannedDraws.length; i++) {
      const d = plannedDraws[i] as PlannedDraw;
      const o = (i * DRAW_UNIFORM_STRIDE) / 4;
      const batch: Optional<PlannedSortBatch> =
        d.sortBatchIndex !== undefined ? sortRes?.batches[d.sortBatchIndex] : undefined;
      drawData[o + 0] = d.emitterSlot >>> 0;
      drawData[o + 1] = (d.mesh?.vertexBase ?? 0) >>> 0;
      drawData[o + 2] = (d.mesh?.staticVertexBase ?? 0) >>> 0;
      drawData[o + 3] = (d.mesh?.firstCluster ?? 0) >>> 0;
      drawData[o + 4] = Math.max(1, d.mesh?.clusterCount ?? 1) >>> 0;
      drawData[o + 5] = unlitOverride;
      drawData[o + 6] = batch ? batch.sortOffset >>> 0 : 0xffffffff;
      drawData[o + 7] = 0;
    }
    graph.copyPass(
      is3d ? "particles.view" : "particles.view2d",
      {
        writes: [
          [viewBuf, "copy-dst"],
          [drawBuf, "copy-dst"],
        ],
      },
      (_, resources) => {
        device.queue.writeBuffer(resources.buffer(viewBuf), 0, viewData);
        device.queue.writeBuffer(resources.buffer(drawBuf), 0, drawData);
      },
    );

    const giBinding = is3d
      ? ddgiGraphBinding(graph, device, giRes, "icicle.particles.gi")
      : { reads: [] as Access[], bindGroup: () => giRes.dummyGroup };
    const table = textures.upload(session);

    const reads: Access[] = [
      [viewBuf, "uniform"],
      [drawBuf, "uniform"],
      [poolH, "storage"],
      [listsH, "storage"],
      [configsH, "storage"],
      [countersH, "storage"],
      [indirectH, "indirect"],
      ...(sortRes
        ? ([
            [sortRes.sortEntries, "storage"],
            [sortRes.sortIndirect, "indirect"],
          ] as Access[])
        : []),
      ...(geomH ? ([[geomH, "storage"]] as Access[]) : []),
      ...(sceneDepth ? ([[sceneDepth, "sampled"]] as Access[]) : []),
      ...(shadowMap ? ([[shadowMap, "sampled"]] as Access[]) : []),
      ...giBinding.reads,
    ];

    graph.rasterPass(
      is3d ? "particles.render" : "particles.render2d",
      {
        color: reactiveMask ? [sceneColor, reactiveMask] : [sceneColor],
        ...(sceneDepth ? { depth: sceneDepth, depthReadOnly: true } : {}),
        reads,
      },
      (pass: GPURenderPassEncoder, resources: PassResources) => {
        const group0 = device.createBindGroup({
          label: is3d ? "icicle.particles.render.bg0" : "icicle.particles.render2d.bg0",
          layout: renderGroup0Layout,
          entries: [
            { binding: 0, resource: { buffer: resources.buffer(viewBuf) } },
            { binding: 1, resource: { buffer: resources.buffer(poolH) } },
            { binding: 2, resource: { buffer: resources.buffer(listsH) } },
            { binding: 3, resource: { buffer: resources.buffer(configsH) } },
            { binding: 4, resource: { buffer: resources.buffer(countersH) } },
            { binding: 5, resource: { buffer: geomH ? resources.buffer(geomH) : dummyGeom } },
            {
              binding: 6,
              resource: (sceneDepth ? resources.texture(sceneDepth) : dummyDepth).createView(),
            },
            {
              binding: 7,
              resource: (shadowMap ? resources.texture(shadowMap) : dummyShadow).createView({
                dimension: "2d-array",
              }),
            },
            { binding: 8, resource: shadowSampler },
            {
              binding: 9,
              resource: {
                buffer: sortRes ? resources.buffer(sortRes.sortEntries) : sorter.dummySortEntries,
              },
            },
          ],
        });
        const drawGroup2 = device.createBindGroup({
          label: "icicle.particles.draw.bg2",
          layout: drawGroup2Layout,
          entries: [
            { binding: 0, resource: { buffer: resources.buffer(drawBuf), offset: 0, size: 32 } },
          ],
        });

        pass.setBindGroup(0, group0);
        pass.setBindGroup(1, pages.bindGroup(table));
        pass.setBindGroup(3, giBinding.bindGroup(resources));

        const indirectBuf = resources.buffer(indirectH);
        const sortIndirectBuf = sortRes ? resources.buffer(sortRes.sortIndirect) : undefined;
        let draws = 0;
        for (let i = 0; i < plannedDraws.length; i++) {
          const entry = plannedDraws[i] as PlannedDraw;
          const pipe = entry.pipeline.pipeline;
          if (!pipe) continue;
          pass.setPipeline(pipe);
          pass.setBindGroup(2, drawGroup2, [i * DRAW_UNIFORM_STRIDE]);
          resources.drawBucket(entry.bucket);
          if (entry.sortBatchIndex !== undefined && sortIndirectBuf && sortRes) {
            const batch = sortRes.batches[entry.sortBatchIndex] as PlannedSortBatch;
            pass.drawIndirect(sortIndirectBuf, batch.indirectByteOffset);
          } else {
            pass.drawIndirect(indirectBuf, entry.emitterSlot * EMITTER_INDIRECT_BYTES + 16);
          }
          draws++;
        }
        drawsLastFrame = draws;
      },
    );
  }

  const renderFeature: ViewFeature = {
    id: "icicle.particles.render",
    after: [
      "icicle.opaque",
      "icicle.outline",
      "icicle.visResolve",
      "icicle.visOutline",
      "icicle.motion_vectors",
    ],
    before: ["icicle.upscale", "icicle.tonemap"],
    setup(graph, context) {
      setupPass(graph, context, true);
    },
  };

  const render2dFeature: ViewFeature = {
    id: "icicle.particles.render2d",
    after: ["icicle.transparent2d"],
    before: ["icicle.tonemap"],
    setup(graph, context) {
      setupPass(graph, context, false);
    },
  };

  return {
    renderFeature,
    render2dFeature,
    get lighting() {
      return lighting;
    },
    set lighting(next: Lighting) {
      lighting = next;
    },
    get drawsLastFrame() {
      return drawsLastFrame;
    },
    setDraws(draws: readonly ParticleDrawEntry[]) {
      drawList = [...draws];
      if (drawList.length === 0) drawsLastFrame = 0;
    },
    async ready() {
      await Promise.all([session.pipelines.ready(), sorter.ready()]);
      for (const p of pipelines.values()) {
        if (p.status === "failed") {
          const msg = p.diagnostics.map((d) => d.message).join("\n");
          throw new Error(`Particle render pipeline failed: ${msg}`);
        }
      }
    },
    destroy() {
      sorter.destroy();
      dummyDepth.destroy();
      dummyShadow.destroy();
      dummyGeom.destroy();
    },
  };
}
