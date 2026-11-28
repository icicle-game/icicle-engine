import type { Optional } from "@icicle-engine/core";
import type { GpuSession, GraphBuffer, GraphBuilder, GraphTexture } from "@icicle-engine/gpu";
import type { MaterialTable } from "../materials/material-table.ts";
import { materialTableLibrary } from "../materials/material-table.ts";
import { type GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { createHzbBuilder, hzbDimensions } from "./hzb.ts";

/** Virtual geometry culling thresholds and feature toggles. */
export interface VirtualGeometryOptions {
  /** Maximum projected geometric error in screen pixels for the main view; 1.0 by default (0 forces LOD 0). */
  readonly lodErrorThreshold?: Optional<number>;
  /** Maximum projected geometric error in shadow map texels for shadow cascades; 2.5 by default. */
  readonly shadowLodErrorThreshold?: Optional<number>;
  /** Enables Two-Pass Reversed-Z HZB occlusion culling; true by default. */
  readonly enableOcclusion?: Optional<boolean>;
  /** Enables local-space normal-cone backface culling; true by default. */
  readonly enableConeCull?: Optional<boolean>;
  /** Enables Cluster DAG LOD cut selection; true by default. */
  readonly enableLodCut?: Optional<boolean>;
}

/** GPU cluster culling counters read back on demand (never in the normal render path). */
export interface ClusterStats {
  readonly candidateClusters: number;
  readonly visiblePass1: number;
  readonly visiblePass2: number;
  readonly culledFrustum: number;
  readonly culledCone: number;
  readonly culledHzb: number;
  readonly lodDistribution: readonly number[];
}

export interface ClusterCullerPassConfig {
  readonly passCount: number;
  /** Pass index that runs Two-Pass HZB (Pass 1 writes buckets `0..B-1`, Pass 2 writes `B..2B-1`). */
  readonly primaryPass: number;
  /** Optional shadow cascade pass index (`-1` when unused). */
  readonly shadowPass: number;
  /** Bitmask of passes that receive the combined Pass 1 + Pass 2 visible clusters (e.g. opaque). */
  readonly secondaryPassMask: number;
  /** Optional Hull Outline pass index (`-1` when unused); skips backface cone cull so back-face hulls stay visible. */
  readonly outlinePass: number;
}

/** Consumer of per-frame GPU streaming page feedback (USED bit + requested child page priority). */
export interface PageFeedbackSink {
  recordFeedbackCopy(
    graph: GraphBuilder,
    viewId: string,
    cullWork: GraphBuffer,
    feedbackBaseWord: number,
    pageCount: number,
  ): void;
}

export interface ClusterCullerOptions {
  readonly session: GpuSession;
  readonly geometry: GeometryPool;
  readonly instances: InstancePool;
  readonly materials: MaterialTable;
  readonly passes: ClusterCullerPassConfig;
  readonly virtualGeometry?: Optional<VirtualGeometryOptions>;
  readonly feedbackSink?: Optional<PageFeedbackSink>;
}

export interface ViewCullFrame {
  readonly viewId: string;
  readonly width: number;
  readonly height: number;
  readonly viewFromWorld: readonly number[];
  readonly projection: readonly number[];
  readonly cameraPos: readonly [number, number, number];
  readonly cameraPlanes: readonly number[];
  readonly shadowPlanes: readonly number[];
  readonly shadowTexel: number;
  readonly sunDirection: readonly [number, number, number];
  readonly bucketCount: number;
  readonly totalCapacity: number;
  readonly basesBuffer: GPUBuffer;
  readonly instanceBuffer: GraphBuffer;
  readonly materialBuffer: GraphBuffer;
  readonly geometryBuffer: GraphBuffer;
}

export interface ViewCullState {
  readonly draws: GraphBuffer;
  readonly visible: GraphBuffer;
  readonly cullUniforms: GraphBuffer;
  readonly cullDispatch: GraphBuffer;
  readonly cullWork: GraphBuffer;
  readonly bases: GraphBuffer;
  readonly prevWorlds: GraphBuffer;
  readonly prevHzb: GraphTexture;
  readonly currentHzb: GraphTexture;
  readonly hzbWidth: number;
  readonly hzbHeight: number;
  readonly hzbMipCount: number;
}

export interface ClusterCuller {
  /** Encodes Pass 1 (reset, instance chunk emission, flat-parallel Cluster DAG cut + frustum + cone + prev-HZB). */
  setupPass1(graph: GraphBuilder, frame: ViewCullFrame): ViewCullState;
  /** Encodes mid-frame HZB build from Pass 1 `sceneDepth` followed by Pass 2 disocclusion culling. */
  setupMidHzbAndPass2(
    graph: GraphBuilder,
    frame: ViewCullFrame,
    state: ViewCullState,
    sceneDepth: GraphTexture,
  ): void;
  /** Encodes final HZB build from the completed `sceneDepth` into `state.currentHzb` for the next frame. */
  setupFinalHzb(graph: GraphBuilder, state: ViewCullState, sceneDepth: GraphTexture): void;
  /** Reads back the latest GPU cluster culling counters for `viewId` (on-demand async copy). */
  readStats(viewId: string): Promise<ClusterStats>;
  /** Reads back the latest GPU streaming page feedback words for `viewId` (on-demand async copy). */
  readPageFeedback(viewId: string): Promise<Uint32Array>;
  /** Clears per-View HZB history validity (e.g. after camera cut or test reset). */
  resetHistory(viewId?: string): void;
  readonly ready: () => Promise<void>;
}

const VERTICES_PER_CLUSTER = 384;
const OFFSET_ALIGNMENT = 256;
const CHUNK_SIZE = 64;
const CULL_UNIFORM_WORDS = 144; // 576 B
const STATS_WORDS = 16; // 64 B
const WORK_HEADER_WORDS = 20; // 16 stats + occludedCount + reserved

const FLAG_IS_ORTHO = 1 << 0;
const FLAG_PREV_IS_ORTHO = 1 << 1;
const FLAG_HZB_VALID = 1 << 2;
const FLAG_ENABLE_OCCLUSION = 1 << 3;
const FLAG_ENABLE_CONE = 1 << 4;
const FLAG_ENABLE_LOD = 1 << 5;

const cullShader = /* wgsl */ `
import icicle_geometry::{cluster_bounds, cluster_lod, cluster_lod_is_leaf, cluster_lod_is_root, no_page_base};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{header, draw_bucket, no_draw_bucket};

struct CullUniforms {
  view_from_world: mat4x4f,
  prev_view_from_world: mat4x4f,
  proj: mat4x4f,
  prev_proj: mat4x4f,
  camera_planes: array<vec4f, 6>,
  shadow_planes: array<vec4f, 6>,
  /** xyz = camera world position, w = zNear. */
  camera_pos: vec4f,
  /** xyz = previous frame camera world position, w = prevZNear. */
  prev_camera_pos: vec4f,
  /** x = projScale, y = lodErrorThresholdPx, z = shadowProjScale, w = shadowLodErrorThresholdPx. */
  lod_params: vec4f,
  /** xyz = normalized sun direction, w = bitcast u32 flags. */
  sun_flags: vec4f,
  /** x = instanceCount, y = bucketCount, z = hzbWidth, w = hzbHeight. */
  counts: vec4u,
  /** x = hzbMipCount, y = maxChunks, z = maxOccluded, w = passCount. */
  limits: vec4u,
  /** x = primaryPass, y = shadowPass (0xffffffff none), z = secondaryPassMask, w = outlinePass (0xffffffff none). */
  passes: vec4u,
  /** x = chunkBaseWord, y = occludedBaseWord, z = feedbackBaseWord, w = feedbackPageCount. */
  work_layout: vec4u,
}

const vertices_per_cluster = ${VERTICES_PER_CLUSTER}u;
const base_stride = ${OFFSET_ALIGNMENT / 4}u;
const chunk_size = ${CHUNK_SIZE}u;
const flag_is_ortho = ${FLAG_IS_ORTHO}u;
const flag_prev_is_ortho = ${FLAG_PREV_IS_ORTHO}u;
const flag_hzb_valid = ${FLAG_HZB_VALID}u;
const flag_enable_occlusion = ${FLAG_ENABLE_OCCLUSION}u;
const flag_enable_cone = ${FLAG_ENABLE_CONE}u;
const flag_enable_lod = ${FLAG_ENABLE_LOD}u;

const stat_candidate = 0u;
const stat_pass1 = 1u;
const stat_pass2 = 2u;
const stat_frustum = 3u;
const stat_cone = 4u;
const stat_hzb = 5u;
const stat_lod_base = 6u;
const work_occluded_count = 16u;
const mask_view = 1u;
const mask_shadow = 2u;
const mask_inst_hzb_occluded = 4u;

// Work buffer layout (array<atomic<u32>> / array<u32>):
// [0..15]: stats (stat_candidate..stat_lod_base+7), [16]: work_occluded_count
// [work_layout.x ..]: candidateChunks (4 words each: slot, firstCluster, count, mask)
// [work_layout.y ..]: occludedClusters (2 words each: slot, clusterIndex)

fn base_of(bases: ptr<storage, array<u32>, read>, idx: u32) -> u32 {
  return (*bases)[base_stride * idx];
}

fn draw_word_of(bases: ptr<storage, array<u32>, read>, idx: u32) -> u32 {
  return 4u * (*bases)[base_stride * idx + 1u];
}

@if(icicle_tier_t0) fn first_instance_of(bases: ptr<storage, array<u32>, read>, idx: u32) -> u32 { return 0u; }
@if(!icicle_tier_t0) fn first_instance_of(bases: ptr<storage, array<u32>, read>, idx: u32) -> u32 { return base_of(bases, idx); }

fn sphere_inside(planes: array<vec4f, 6>, sphere: vec4f) -> bool {
  var p = planes;
  for (var k = 0u; k < 6u; k++) {
    if (dot(p[k].xyz, sphere.xyz) + p[k].w < -sphere.w) { return false; }
  }
  return true;
}

fn max_world_scale(w: mat3x4f) -> f32 {
  return max(
    length(vec3f(w[0].x, w[1].x, w[2].x)),
    max(length(vec3f(w[0].y, w[1].y, w[2].y)), length(vec3f(w[0].z, w[1].z, w[2].z))),
  );
}

fn projected_error_px(
  sphere_w: vec4f,
  error_w: f32,
  cam_pos: vec3f,
  proj_scale: f32,
  z_near: f32,
  is_ortho: bool,
) -> f32 {
  let dist = max(length(sphere_w.xyz - cam_pos) - sphere_w.w, max(z_near, 1e-4));
  let denom = select(dist, 1.0, is_ortho);
  return (error_w * proj_scale) / denom;
}

fn cluster_on_cut(
  lod_sphere: vec4f,
  parent_sphere: vec4f,
  lod_error: f32,
  parent_error: f32,
  packed_meta: u32,
  world: mat3x4f,
  scale: f32,
  cam_pos: vec3f,
  proj_scale: f32,
  z_near: f32,
  is_ortho: bool,
  threshold_px: f32,
) -> bool {
  let is_root = (packed_meta & cluster_lod_is_root) != 0u || parent_error < 0.0;
  let lod_s = vec4f(vec4f(lod_sphere.xyz, 1.0) * world, lod_sphere.w * scale);
  if (projected_error_px(lod_s, lod_error * scale, cam_pos, proj_scale, z_near, is_ortho) > threshold_px) {
    return false;
  }
  if (is_root) { return true; }
  let par_s = vec4f(vec4f(parent_sphere.xyz, 1.0) * world, parent_sphere.w * scale);
  return projected_error_px(par_s, parent_error * scale, cam_pos, proj_scale, z_near, is_ortho) > threshold_px;
}

/** Exact local-space backface normal-cone test, valid under arbitrary non-uniform scale. */
fn cone_backfacing(
  cone: vec4f,
  sphere_local: vec4f,
  world: mat3x4f,
  cam_world: vec3f,
  view_forward_world: vec3f,
  is_ortho: bool,
) -> bool {
  if (cone.w >= 1.0 || dot(cone.xyz, cone.xyz) < 0.25) { return false; }
  let r0 = world[0].xyz;
  let r1 = world[1].xyz;
  let r2 = world[2].xyz;
  let c0 = cross(r1, r2);
  let c1 = cross(r2, r0);
  let c2 = cross(r0, r1);
  let det = dot(r0, c0);
  // Mirrored or degenerate transforms flip triangle winding; skip backface cone culling.
  if (det <= 1e-12) { return false; }
  let inv_det = 1.0 / det;
  if (is_ortho) {
    let dir_local = (c0 * view_forward_world.x + c1 * view_forward_world.y + c2 * view_forward_world.z) * inv_det;
    let len = length(dir_local);
    if (len <= 1e-8) { return false; }
    return dot(dir_local, cone.xyz) >= cone.w * len;
  }
  let t = vec3f(world[0].w, world[1].w, world[2].w);
  let d = cam_world - t;
  let cam_local = (c0 * d.x + c1 * d.y + c2 * d.z) * inv_det;
  let v = sphere_local.xyz - cam_local;
  return dot(v, cone.xyz) >= cone.w * length(v) + sphere_local.w;
}

fn project_axis_bounds(coord: f32, z_pos: f32, r: f32, p_scale: f32) -> vec2f {
  let d2 = coord * coord + z_pos * z_pos;
  let t2 = d2 - r * r;
  if (t2 <= 0.0) { return vec2f(-1.0, 1.0); }
  let t = sqrt(t2);
  let tx_l = coord * t - z_pos * r;
  let tz_l = z_pos * t + coord * r;
  let tx_r = coord * t + z_pos * r;
  let tz_r = z_pos * t - coord * r;
  let lo = select(-1.0, p_scale * tx_l / tz_l, tz_l > 0.0);
  let hi = select(1.0, p_scale * tx_r / tz_r, tz_r > 0.0);
  return vec2f(lo, hi);
}

/** Conservative Reversed-Z HZB occlusion test for world-space bounding sphere \`sphere_w\`. */
fn hzb_occluded(
  hzb: texture_2d<f32>,
  hzb_size: vec2u,
  hzb_mips: u32,
  sphere_w: vec4f,
  view_from_world: mat4x4f,
  proj: mat4x4f,
  z_near: f32,
  is_ortho: bool,
) -> bool {
  let c_v = (view_from_world * vec4f(sphere_w.xyz, 1.0)).xyz;
  let r = sphere_w.w;
  // Near-plane guard: any sphere touching or crossing the near plane is kept visible.
  if (!is_ortho && (c_v.z + r >= -max(z_near, 1e-4))) { return false; }

  var ndc_x: vec2f;
  var ndc_y: vec2f;
  if (is_ortho) {
    ndc_x = vec2f(proj[0][0] * (c_v.x - r) + proj[3][0], proj[0][0] * (c_v.x + r) + proj[3][0]);
    ndc_y = vec2f(proj[1][1] * (c_v.y - r) + proj[3][1], proj[1][1] * (c_v.y + r) + proj[3][1]);
  } else {
    let z_pos = -c_v.z;
    ndc_x = project_axis_bounds(c_v.x, z_pos, r, proj[0][0]);
    ndc_y = project_axis_bounds(c_v.y, z_pos, r, proj[1][1]);
  }

  let u_min = saturate(min(ndc_x.x, ndc_x.y) * 0.5 + 0.5);
  let u_max = saturate(max(ndc_x.x, ndc_x.y) * 0.5 + 0.5);
  let v_min = saturate(0.5 - max(ndc_y.x, ndc_y.y) * 0.5);
  let v_max = saturate(0.5 - min(ndc_y.x, ndc_y.y) * 0.5);
  if (u_max <= u_min || v_max <= v_min) { return false; }

  let z_nearest = c_v.z + r;
  let clip_z = proj[2][2] * z_nearest + proj[3][2];
  let clip_w = proj[2][3] * z_nearest + proj[3][3];
  if (clip_w <= 0.0) { return false; }
  let box_max_z = saturate(clip_z / clip_w);

  let size_px = vec2f((u_max - u_min) * f32(hzb_size.x), (v_max - v_min) * f32(hzb_size.y));
  var mip = clamp(u32(ceil(log2(max(max(size_px.x, size_px.y), 1.0)))), 0u, hzb_mips - 1u);
  var mip_size = max(hzb_size >> vec2u(mip), vec2u(1u));
  var p0 = clamp(vec2u(floor(vec2f(u_min, v_min) * vec2f(mip_size))), vec2u(0u), mip_size - vec2u(1u));
  var p1 = clamp(vec2u(floor(vec2f(u_max, v_max) * vec2f(mip_size))), vec2u(0u), mip_size - vec2u(1u));
  if ((p1.x > p0.x + 1u || p1.y > p0.y + 1u) && mip + 1u < hzb_mips) {
    mip += 1u;
    mip_size = max(hzb_size >> vec2u(mip), vec2u(1u));
    p0 = clamp(vec2u(floor(vec2f(u_min, v_min) * vec2f(mip_size))), vec2u(0u), mip_size - vec2u(1u));
    p1 = clamp(vec2u(floor(vec2f(u_max, v_max) * vec2f(mip_size))), vec2u(0u), mip_size - vec2u(1u));
  }
  let d00 = textureLoad(hzb, vec2u(p0.x, p0.y), i32(mip)).r;
  let d10 = textureLoad(hzb, vec2u(p1.x, p0.y), i32(mip)).r;
  let d01 = textureLoad(hzb, vec2u(p0.x, p1.y), i32(mip)).r;
  let d11 = textureLoad(hzb, vec2u(p1.x, p1.y), i32(mip)).r;
  let hzb_min = min(min(d00, d10), min(d01, d11));
  return box_max_z < hzb_min;
}

// --- Stage A: Reset & Instance Cull (regular dispatch, writes cull_dispatch) ---

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(2) var<storage, read> bases: array<u32>;
@group(0) @binding(3) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(4) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(5) var<storage, read_write> dispatch_args: array<atomic<u32>>;
@group(0) @binding(6) var<storage, read> prev_worlds: array<mat3x4f>;
@group(0) @binding(7) var prev_hzb: texture_2d<f32>;

@compute @workgroup_size(64) fn reset(@builtin(global_invocation_id) id: vec3u) {
  let idx = id.x;
  let total_draws = cull.counts.y * 2u;
  if (idx == 0u) {
    atomicStore(&dispatch_args[0], 0u);
    atomicStore(&dispatch_args[1], 1u);
    atomicStore(&dispatch_args[2], 1u);
    atomicStore(&dispatch_args[3], 0u);
    atomicStore(&dispatch_args[4], 0u);
    atomicStore(&dispatch_args[5], 1u);
    atomicStore(&dispatch_args[6], 1u);
    atomicStore(&dispatch_args[7], 0u);
    for (var s = 0u; s < ${WORK_HEADER_WORDS}u; s++) {
      atomicStore(&work[s], 0u);
    }
  }
  if (idx < cull.work_layout.w) {
    atomicStore(&work[cull.work_layout.z + idx], 0u);
  }
  if (idx >= total_draws) { return; }
  let d = draw_word_of(&bases, idx);
  atomicStore(&draws[d], vertices_per_cluster);
  atomicStore(&draws[d + 1u], 0u);
  atomicStore(&draws[d + 2u], 0u);
  atomicStore(&draws[d + 3u], first_instance_of(&bases, idx));
}

@compute @workgroup_size(64) fn cull_instances(@builtin(global_invocation_id) id: vec3u) {
  let slot = id.x;
  if (slot >= cull.counts.x) { return; }
  let inst = instances[slot];
  if (inst.cluster_count == 0u) { return; }
  let w = inst.world;
  let scale = max_world_scale(w);
  let sphere = vec4f(vec4f(inst.bounds.xyz, 1.0) * w, inst.bounds.w * scale);
  let in_view = sphere_inside(cull.camera_planes, sphere);
  let has_shadow = cull.passes.y != 0xffffffffu;
  let in_cascade = has_shadow && sphere_inside(cull.shadow_planes, sphere);
  if (!in_view && !in_cascade) { return; }

  let flags = bitcast<u32>(cull.sun_flags.w);
  let enable_lod = (flags & flag_enable_lod) != 0u;
  let enable_occ = (flags & flag_enable_occlusion) != 0u && (flags & flag_hzb_valid) != 0u;
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let is_streamed = inst.page_base != no_page_base;
  let leaf_count = select(inst.leaf_cluster_count, inst.cluster_count, inst.leaf_cluster_count == 0u);
  let count = select(inst.cluster_count, leaf_count, is_deformed || (!enable_lod && !is_streamed));

  var inst_hzb_occ = false;
  if (in_view && enable_occ && inst.bounds.w > 0.0) {
    let pw = prev_worlds[slot];
    let p_scale = max_world_scale(pw);
    let p_sphere = vec4f(vec4f(inst.bounds.xyz, 1.0) * pw, inst.bounds.w * p_scale);
    let prev_ortho = (flags & flag_prev_is_ortho) != 0u;
    inst_hzb_occ = hzb_occluded(
      prev_hzb, cull.counts.zw, cull.limits.x, p_sphere,
      cull.prev_view_from_world, cull.prev_proj, cull.prev_camera_pos.w, prev_ortho,
    );
  }

  let mask =
    select(0u, mask_view, in_view) |
    select(0u, mask_shadow, in_cascade) |
    select(0u, mask_inst_hzb_occluded, inst_hzb_occ);
  let num_chunks = (count + chunk_size - 1u) / chunk_size;
  let first_chunk = atomicAdd(&dispatch_args[0], num_chunks);
  let max_chunks = cull.limits.y;
  let chunk_base = cull.work_layout.x;
  for (var k = 0u; k < num_chunks; k++) {
    let ci = first_chunk + k;
    if (ci >= max_chunks) { break; }
    let start = k * chunk_size;
    let c_count = min(chunk_size, count - start);
    let o = chunk_base + ci * 4u;
    atomicStore(&work[o], slot);
    atomicStore(&work[o + 1u], inst.first_cluster + start);
    atomicStore(&work[o + 2u], c_count);
    atomicStore(&work[o + 3u], mask);
  }
}

@compute @workgroup_size(1) fn prepare_pass2() {
  let occ = min(atomicLoad(&work[work_occluded_count]), cull.limits.z);
  atomicStore(&dispatch_args[4], (occ + 63u) / 64u);
  atomicStore(&dispatch_args[5], 1u);
  atomicStore(&dispatch_args[6], 1u);
}
`;

const clusterPass1Shader = /* wgsl */ `
import icicle_geometry::{
  cluster_bounds, cluster_lod, cluster_lod_is_leaf, cluster_lod_is_root,
  page_is_resident, no_page_base,
};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{header, draw_bucket, no_draw_bucket};
import icicle_cluster_cull::{
  CullUniforms, base_of, draw_word_of, sphere_inside, max_world_scale, projected_error_px, cluster_on_cut,
  cone_backfacing, hzb_occluded, flag_is_ortho, flag_prev_is_ortho, flag_hzb_valid,
  flag_enable_occlusion, flag_enable_cone, flag_enable_lod,
  stat_candidate, stat_pass1, stat_frustum, stat_cone, stat_lod_base, work_occluded_count,
  mask_view, mask_shadow, mask_inst_hzb_occluded,
};

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(1) var<storage, read> geometry: array<u32>;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> prev_worlds: array<mat3x4f>;
@group(0) @binding(4) var<storage, read> materials: array<vec4u>;
@group(0) @binding(5) var<storage, read> bases: array<u32>;
@group(0) @binding(6) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(7) var<storage, read_write> visible: array<vec2u>;
@group(0) @binding(8) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(9) var prev_hzb: texture_2d<f32>;

const feedback_used_bit = 0x80000000u;
const feedback_priority_mask = 0x7fffffffu;

fn append_bucket(b: u32, slot: u32, c: u32) {
  let pos = base_of(&bases, b) + atomicAdd(&draws[draw_word_of(&bases, b) + 1u], 1u);
  visible[pos] = vec2u(slot, c);
}

/**
 * Residency-aware cut evaluation for a resident streamed Cluster.
 * Returns vec2u(on_cut ? 1u : 0u, missing_child_priority).
 */
fn streamed_cut(
  lod_sphere: vec4f,
  parent_sphere: vec4f,
  lod_error: f32,
  parent_error: f32,
  packed_meta: u32,
  page_base: u32,
  child_local: u32,
  w: mat3x4f,
  scale: f32,
  cam_pos: vec3f,
  proj_scale: f32,
  z_near: f32,
  is_ortho: bool,
  threshold_px: f32,
  enable_lod: bool,
) -> vec2u {
  let is_root = (packed_meta & cluster_lod_is_root) != 0u || parent_error < 0.0;
  let is_leaf = (packed_meta & cluster_lod_is_leaf) != 0u;
  let par_s = vec4f(vec4f(parent_sphere.xyz, 1.0) * w, parent_sphere.w * scale);
  let parent_splits = !enable_lod || is_root ||
    projected_error_px(par_s, parent_error * scale, cam_pos, proj_scale, z_near, is_ortho) > threshold_px;
  if (!parent_splits) {
    return vec2u(0u, 0u);
  }
  let lod_s = vec4f(vec4f(lod_sphere.xyz, 1.0) * w, lod_sphere.w * scale);
  let self_err_px = projected_error_px(lod_s, lod_error * scale, cam_pos, proj_scale, z_near, is_ortho);
  let self_wants_split = !is_leaf && (!enable_lod || self_err_px > threshold_px);
  if (!self_wants_split) {
    return vec2u(1u, 0u);
  }
  if (child_local != 0xffffu && !page_is_resident(&geometry, page_base + child_local)) {
    let raw_prio = u32(min(self_err_px * 16.0, f32(feedback_priority_mask)));
    let prio = select(feedback_priority_mask, max(1u, raw_prio), enable_lod);
    return vec2u(1u, prio);
  }
  return vec2u(0u, 0u);
}

@compute @workgroup_size(64) fn cull_clusters_pass1(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  if (wg.x >= cull.limits.y) { return; }
  let chunk_o = cull.work_layout.x + wg.x * 4u;
  let slot = atomicLoad(&work[chunk_o]);
  let first_c = atomicLoad(&work[chunk_o + 1u]);
  let c_count = atomicLoad(&work[chunk_o + 2u]);
  let mask = atomicLoad(&work[chunk_o + 3u]);
  if (lid.x >= c_count) { return; }

  let c = first_c + lid.x;
  let inst = instances[slot];
  let w = inst.world;
  let scale = max_world_scale(w);
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let flags = bitcast<u32>(cull.sun_flags.w);
  let is_ortho = (flags & flag_is_ortho) != 0u;
  let enable_lod = (flags & flag_enable_lod) != 0u;
  let enable_cone = (flags & flag_enable_cone) != 0u;
  let enable_occ = (flags & flag_enable_occlusion) != 0u && (flags & flag_hzb_valid) != 0u;

  let cb = cluster_bounds(&geometry, c);
  let lod = cluster_lod(&geometry, c);
  let is_streamed = !is_deformed && inst.page_base != no_page_base;
  var self_page = 0u;
  var child_local = 0xffffu;
  if (is_streamed) {
    let local_page = lod.packed_pages & 0xffffu;
    child_local = (lod.packed_pages >> 16u) & 0xffffu;
    self_page = inst.page_base + local_page;
    if (!page_is_resident(&geometry, self_page)) { return; }
  }
  let mat_h = header(&materials, inst.material);

  // Main camera view culling.
  if ((mask & mask_view) != 0u) {
    var on_cut = false;
    var missing_priority = 0u;
    if (is_streamed) {
      let cut = streamed_cut(
        lod.lod_sphere, lod.parent_sphere, lod.lod_error, lod.parent_error, lod.packed_meta,
        inst.page_base, child_local, w, scale,
        cull.camera_pos.xyz, cull.lod_params.x, cull.camera_pos.w, is_ortho, cull.lod_params.y, enable_lod,
      );
      on_cut = cut.x != 0u;
      missing_priority = cut.y;
    } else {
      on_cut = is_deformed || !enable_lod || cluster_on_cut(
        lod.lod_sphere, lod.parent_sphere, lod.lod_error, lod.parent_error, lod.packed_meta,
        w, scale, cull.camera_pos.xyz, cull.lod_params.x, cull.camera_pos.w, is_ortho, cull.lod_params.y,
      );
    }
    if (on_cut) {
      atomicAdd(&work[stat_candidate], 1u);
      let has_cluster_sphere = !is_deformed && cb.sphere.w > 0.0;
      let ws = select(
        vec4f(vec4f(inst.bounds.xyz, 1.0) * w, inst.bounds.w * scale),
        vec4f(vec4f(cb.sphere.xyz, 1.0) * w, cb.sphere.w * scale),
        has_cluster_sphere,
      );
      if (has_cluster_sphere && !sphere_inside(cull.camera_planes, ws)) {
        atomicAdd(&work[stat_frustum], 1u);
      } else {
        if (is_streamed) {
          let fb_base = cull.work_layout.z;
          let fb_count = cull.work_layout.w;
          if (self_page < fb_count) {
            atomicOr(&work[fb_base + self_page], feedback_used_bit);
          }
          if (missing_priority > 0u) {
            let child_page = inst.page_base + child_local;
            if (child_page < fb_count) {
              atomicMax(&work[fb_base + child_page], missing_priority);
            }
          }
        }
        // Hull Outline renders back faces, so enqueue outline before backface cone culling.
        if (cull.passes.w != 0xffffffffu) {
          let ob = draw_bucket(&materials, inst.material, cull.passes.w);
          if (ob != no_draw_bucket) { append_bucket(ob, slot, c); }
        }
        let view_fwd = -vec3f(cull.view_from_world[0].z, cull.view_from_world[1].z, cull.view_from_world[2].z);
        let cone_culled = has_cluster_sphere && enable_cone && !mat_h.double_sided &&
          cone_backfacing(cb.cone, cb.sphere, w, cull.camera_pos.xyz, view_fwd, is_ortho);
        if (cone_culled) {
          atomicAdd(&work[stat_cone], 1u);
        } else {
          var occluded = (mask & mask_inst_hzb_occluded) != 0u;
          if (!occluded && enable_occ) {
            let pw = prev_worlds[slot];
            let p_scale = max_world_scale(pw);
            let p_sphere = select(
              vec4f(vec4f(inst.bounds.xyz, 1.0) * pw, inst.bounds.w * p_scale),
              vec4f(vec4f(cb.sphere.xyz, 1.0) * pw, cb.sphere.w * p_scale),
              has_cluster_sphere,
            );
            let prev_ortho = (flags & flag_prev_is_ortho) != 0u;
            occluded = hzb_occluded(
              prev_hzb, cull.counts.zw, cull.limits.x, p_sphere,
              cull.prev_view_from_world, cull.prev_proj, cull.prev_camera_pos.w, prev_ortho,
            );
          }
          if (occluded) {
            let oi = atomicAdd(&work[work_occluded_count], 1u);
            if (oi < cull.limits.z) {
              let o = cull.work_layout.y + oi * 2u;
              atomicStore(&work[o], slot);
              atomicStore(&work[o + 1u], c);
            }
          } else {
            atomicAdd(&work[stat_pass1], 1u);
            let lvl = min(lod.packed_meta & 0xffu, 7u);
            atomicAdd(&work[stat_lod_base + lvl], 1u);
            let pb = draw_bucket(&materials, inst.material, cull.passes.x);
            if (pb != no_draw_bucket) { append_bucket(pb, slot, c); }
            for (var p = 0u; p < cull.limits.w; p++) {
              if (((cull.passes.z >> p) & 1u) != 0u) {
                let sb = draw_bucket(&materials, inst.material, p);
                if (sb != no_draw_bucket) { append_bucket(sb, slot, c); }
              }
            }
          }
        }
      }
    }
  }

  // Shadow cascade culling (orthographic error projection with coarser texel threshold, zero-hole clamp, no feedback).
  if ((mask & mask_shadow) != 0u && cull.passes.y != 0xffffffffu) {
    let shb = draw_bucket(&materials, inst.material, cull.passes.y);
    if (shb != no_draw_bucket) {
      var sh_cut = false;
      if (is_streamed) {
        sh_cut = streamed_cut(
          lod.lod_sphere, lod.parent_sphere, lod.lod_error, lod.parent_error, lod.packed_meta,
          inst.page_base, child_local, w, scale,
          cull.camera_pos.xyz, cull.lod_params.z, 0.0, true, cull.lod_params.w, enable_lod,
        ).x != 0u;
      } else {
        sh_cut = is_deformed || !enable_lod || cluster_on_cut(
          lod.lod_sphere, lod.parent_sphere, lod.lod_error, lod.parent_error, lod.packed_meta,
          w, scale, cull.camera_pos.xyz, cull.lod_params.z, 0.0, true, cull.lod_params.w,
        );
      }
      if (sh_cut) {
        let has_cluster_sphere = !is_deformed && cb.sphere.w > 0.0;
        let ws = vec4f(vec4f(cb.sphere.xyz, 1.0) * w, cb.sphere.w * scale);
        if (!has_cluster_sphere || sphere_inside(cull.shadow_planes, ws)) {
          append_bucket(shb, slot, c);
        }
      }
    }
  }
}
`;

const clusterPass2Shader = /* wgsl */ `
import icicle_geometry::{cluster_bounds, cluster_lod};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{draw_bucket, no_draw_bucket};
import icicle_cluster_cull::{
  CullUniforms, base_of, draw_word_of, max_world_scale, hzb_occluded, flag_is_ortho,
  stat_pass2, stat_hzb, stat_lod_base, work_occluded_count,
};

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(1) var<storage, read> geometry: array<u32>;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> materials: array<vec4u>;
@group(0) @binding(4) var<storage, read> bases: array<u32>;
@group(0) @binding(5) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(6) var<storage, read_write> visible: array<vec2u>;
@group(0) @binding(7) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(8) var mid_hzb: texture_2d<f32>;

fn append_bucket(b: u32, slot: u32, c: u32) {
  let pos = base_of(&bases, b) + atomicAdd(&draws[draw_word_of(&bases, b) + 1u], 1u);
  visible[pos] = vec2u(slot, c);
}

@compute @workgroup_size(64) fn cull_clusters_pass2(@builtin(global_invocation_id) id: vec3u) {
  let occ_count = min(atomicLoad(&work[work_occluded_count]), cull.limits.z);
  if (id.x >= occ_count) { return; }
  let o = cull.work_layout.y + id.x * 2u;
  let slot = atomicLoad(&work[o]);
  let c = atomicLoad(&work[o + 1u]);

  let inst = instances[slot];
  let w = inst.world;
  let scale = max_world_scale(w);
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let cb = cluster_bounds(&geometry, c);
  let has_cluster_sphere = !is_deformed && cb.sphere.w > 0.0;
  let ws = select(
    vec4f(vec4f(inst.bounds.xyz, 1.0) * w, inst.bounds.w * scale),
    vec4f(vec4f(cb.sphere.xyz, 1.0) * w, cb.sphere.w * scale),
    has_cluster_sphere,
  );
  let flags = bitcast<u32>(cull.sun_flags.w);
  let is_ortho = (flags & flag_is_ortho) != 0u;
  if (hzb_occluded(
    mid_hzb, cull.counts.zw, cull.limits.x, ws,
    cull.view_from_world, cull.proj, cull.camera_pos.w, is_ortho,
  )) {
    atomicAdd(&work[stat_hzb], 1u);
    return;
  }

  atomicAdd(&work[stat_pass2], 1u);
  let lod = cluster_lod(&geometry, c);
  let lvl = min(lod.packed_meta & 0xffu, 7u);
  atomicAdd(&work[stat_lod_base + lvl], 1u);

  // Write disoccluded cluster to Pass 2 primary bucket, secondary buckets, and (for wireframe) Pass 1 primary bucket.
  let pb = draw_bucket(&materials, inst.material, cull.passes.x);
  if (pb != no_draw_bucket) {
    append_bucket(cull.counts.y + pb, slot, c);
    if (cull.passes.z != 0u) { append_bucket(pb, slot, c); }
  }
  for (var p = 0u; p < cull.limits.w; p++) {
    if (((cull.passes.z >> p) & 1u) != 0u) {
      let sb = draw_bucket(&materials, inst.material, p);
      if (sb != no_draw_bucket) { append_bucket(sb, slot, c); }
    }
  }
}
`;

interface PrevViewHistory {
  readonly viewFromWorld: number[];
  readonly projection: number[];
  readonly cameraPos: [number, number, number];
  readonly zNear: number;
  readonly isOrtho: boolean;
  readonly hzbWidth: number;
  readonly hzbHeight: number;
}

function projectionInfo(p: readonly number[]): {
  readonly isOrtho: boolean;
  readonly zNear: number;
} {
  const isOrtho = Math.abs(p[11] as number) < 0.5;
  if (isOrtho) {
    const p10 = p[10] as number;
    const p14 = p[14] as number;
    const zNear = Math.abs(p10) > 1e-8 ? (p14 - 1) / p10 : 0;
    return { isOrtho: true, zNear };
  }
  const denom = 1 + (p[10] as number);
  const zNear = Math.abs(denom) > 1e-8 ? (p[14] as number) / denom : 0.1;
  return { isOrtho: false, zNear: Math.max(zNear, 1e-4) };
}

/**
 * Shared GPU Cluster DAG cut, local-space normal-cone backface culling, and Two-Pass Reversed-Z
 * HZB occlusion culling used by both `icicle.forwardPlus` and `icicle.visibilityBuffer`.
 */
export function createClusterCuller(options: ClusterCullerOptions): ClusterCuller {
  const { session, geometry, instances, passes, feedbackSink } = options;
  const { device, tier } = session;
  const vg = options.virtualGeometry;
  const lodErrorThreshold = vg?.lodErrorThreshold ?? 1.0;
  const shadowLodErrorThreshold = vg?.shadowLodErrorThreshold ?? 2.5;
  const enableOcclusion = vg?.enableOcclusion ?? true;
  const enableConeCull = vg?.enableConeCull ?? true;
  const enableLodCut = vg?.enableLodCut ?? true;

  const hzbBuilder = createHzbBuilder(session);

  const libraries = new ShaderLibraries();
  libraries.register(geometryLibrary);
  libraries.register(instancePoolLibrary);
  libraries.register(materialTableLibrary);
  libraries.register({
    name: "icicle_cluster_cull",
    edition: "2026_pre",
    modules: {
      "./lib.wesl": cullShader,
      "./pass1.wesl": clusterPass1Shader,
      "./pass2.wesl": clusterPass2Shader,
    },
  });

  const computeStage = 4;
  const roBuf = (binding: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility: computeStage,
    buffer: { type: "read-only-storage" },
  });
  const rwBuf = (binding: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility: computeStage,
    buffer: { type: "storage" },
  });

  const stageALayout = device.createBindGroupLayout({
    label: "icicle.clusterCull.stageA",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      roBuf(1),
      roBuf(2),
      rwBuf(3),
      rwBuf(4),
      rwBuf(5),
      roBuf(6),
      { binding: 7, visibility: computeStage, texture: { sampleType: "unfilterable-float" } },
    ],
  });
  const pass1Layout = device.createBindGroupLayout({
    label: "icicle.clusterCull.pass1",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      roBuf(1),
      roBuf(2),
      roBuf(3),
      roBuf(4),
      roBuf(5),
      rwBuf(6),
      rwBuf(7),
      rwBuf(8),
      { binding: 9, visibility: computeStage, texture: { sampleType: "unfilterable-float" } },
    ],
  });
  const pass2Layout = device.createBindGroupLayout({
    label: "icicle.clusterCull.pass2",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      roBuf(1),
      roBuf(2),
      roBuf(3),
      roBuf(4),
      rwBuf(5),
      rwBuf(6),
      rwBuf(7),
      { binding: 8, visibility: computeStage, texture: { sampleType: "unfilterable-float" } },
    ],
  });

  const link = (root: string) => libraries.link({ root, tier, features: device.features });
  const stageAPipeline = (entryPoint: string) =>
    session.pipelines.compute(`icicle.clusterCull.${entryPoint}/${tier}`, {
      shader: () => link("icicle_cluster_cull::lib"),
      descriptor: {
        label: `icicle.clusterCull.${entryPoint}`,
        layout: device.createPipelineLayout({ bindGroupLayouts: [stageALayout] }),
        compute: { entryPoint },
      },
    });
  const resetPipe = stageAPipeline("reset");
  const instPipe = stageAPipeline("cull_instances");
  const prep2Pipe = stageAPipeline("prepare_pass2");
  const pass1Pipe = session.pipelines.compute(`icicle.clusterCull.pass1/${tier}`, {
    shader: () => link("icicle_cluster_cull::pass1"),
    descriptor: {
      label: "icicle.clusterCull.pass1",
      layout: device.createPipelineLayout({ bindGroupLayouts: [pass1Layout] }),
      compute: { entryPoint: "cull_clusters_pass1" },
    },
  });
  const pass2Pipe = session.pipelines.compute(`icicle.clusterCull.pass2/${tier}`, {
    shader: () => link("icicle_cluster_cull::pass2"),
    descriptor: {
      label: "icicle.clusterCull.pass2",
      layout: device.createPipelineLayout({ bindGroupLayouts: [pass2Layout] }),
      compute: { entryPoint: "cull_clusters_pass2" },
    },
  });

  const uniformBuffers = new Map<string, GPUBuffer>();
  const workBuffers = new Map<
    string,
    {
      buffer: GPUBuffer;
      maxChunks: number;
      maxOccluded: number;
      maxFeedbackPages: number;
      lastFeedbackBase: number;
      lastFeedbackCount: number;
    }
  >();
  const history = new Map<string, PrevViewHistory>();

  function getUniformBuffer(viewId: string): GPUBuffer {
    let buf = uniformBuffers.get(viewId);
    if (!buf) {
      buf = session.createBuffer({
        label: `icicle.cullUniforms.${viewId}`,
        size: 4 * CULL_UNIFORM_WORDS,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
      });
      uniformBuffers.set(viewId, buf);
    }
    return buf;
  }

  function getWorkBuffer(
    viewId: string,
    totalClusters: number,
    instanceCount: number,
    feedbackPages: number,
  ) {
    const neededChunks = Math.max(64, instanceCount + Math.ceil(totalClusters / CHUNK_SIZE));
    const neededOccluded = Math.max(64, totalClusters);
    let entry = workBuffers.get(viewId);
    if (
      !entry ||
      entry.maxChunks < neededChunks ||
      entry.maxOccluded < neededOccluded ||
      entry.maxFeedbackPages < feedbackPages
    ) {
      entry?.buffer.destroy();
      const maxChunks = Math.max(neededChunks, (entry?.maxChunks ?? 0) * 2);
      const maxOccluded = Math.max(neededOccluded, (entry?.maxOccluded ?? 0) * 2);
      const maxFeedbackPages =
        feedbackPages === 0
          ? (entry?.maxFeedbackPages ?? 0)
          : Math.max(feedbackPages, (entry?.maxFeedbackPages ?? 0) * 2, 64);
      const totalWords = WORK_HEADER_WORDS + maxChunks * 4 + maxOccluded * 2 + maxFeedbackPages;
      const buffer = session.createBuffer({
        label: `icicle.cullWork.${viewId}`,
        size: 4 * totalWords,
        usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST,
      });
      entry = {
        buffer,
        maxChunks,
        maxOccluded,
        maxFeedbackPages,
        lastFeedbackBase: 0,
        lastFeedbackCount: 0,
      };
      workBuffers.set(viewId, entry);
    }
    return entry;
  }

  return {
    setupPass1(graph, frame) {
      const { width, height, bucketCount, totalCapacity } = frame;
      const hzbDims = hzbDimensions(width, height);
      const { previous: prevHzb, current: currentHzb } = graph.history("icicle.hzb", {
        format: "r32float",
        size: [hzbDims.width, hzbDims.height],
        mipLevelCount: hzbDims.mipLevelCount,
      });

      const prev = history.get(frame.viewId);
      const hzbValid =
        prev !== undefined && prev.hzbWidth === hzbDims.width && prev.hzbHeight === hzbDims.height;
      const curProj = projectionInfo(frame.projection);

      // Compute total clusters across all instances to bound chunk/occluded/feedback scratch space.
      const feedbackPageCount = geometry.usedPages;
      const workEntry = getWorkBuffer(
        frame.viewId,
        Math.max(64, totalCapacity),
        instances.length,
        feedbackPageCount,
      );
      const chunkBaseWord = WORK_HEADER_WORDS;
      const occludedBaseWord = WORK_HEADER_WORDS + workEntry.maxChunks * 4;
      const feedbackBaseWord = occludedBaseWord + workEntry.maxOccluded * 2;
      workEntry.lastFeedbackBase = feedbackBaseWord;
      workEntry.lastFeedbackCount = feedbackPageCount;

      const uBuf = getUniformBuffer(frame.viewId);
      const words = new Float32Array(CULL_UNIFORM_WORDS);
      const u32 = new Uint32Array(words.buffer);
      words.set(frame.viewFromWorld, 0);
      words.set(prev ? prev.viewFromWorld : frame.viewFromWorld, 16);
      words.set(frame.projection, 32);
      words.set(prev ? prev.projection : frame.projection, 48);
      words.set(frame.cameraPlanes, 64);
      words.set(frame.shadowPlanes, 88);
      words.set([frame.cameraPos[0], frame.cameraPos[1], frame.cameraPos[2], curProj.zNear], 112);
      words.set(
        prev
          ? [prev.cameraPos[0], prev.cameraPos[1], prev.cameraPos[2], prev.zNear]
          : [frame.cameraPos[0], frame.cameraPos[1], frame.cameraPos[2], curProj.zNear],
        116,
      );
      const projScale = 0.5 * height * (frame.projection[5] as number);
      const shadowProjScale = frame.shadowTexel > 0 ? 1 / frame.shadowTexel : 0;
      words.set([projScale, lodErrorThreshold, shadowProjScale, shadowLodErrorThreshold], 120);
      const sunLen = Math.hypot(...frame.sunDirection) || 1;
      const flags =
        (curProj.isOrtho ? FLAG_IS_ORTHO : 0) |
        ((prev ? prev.isOrtho : curProj.isOrtho) ? FLAG_PREV_IS_ORTHO : 0) |
        (hzbValid ? FLAG_HZB_VALID : 0) |
        (enableOcclusion ? FLAG_ENABLE_OCCLUSION : 0) |
        (enableConeCull ? FLAG_ENABLE_CONE : 0) |
        (enableLodCut ? FLAG_ENABLE_LOD : 0);
      words.set(
        [
          frame.sunDirection[0] / sunLen,
          frame.sunDirection[1] / sunLen,
          frame.sunDirection[2] / sunLen,
          0,
        ],
        124,
      );
      u32[127] = flags;
      u32[128] = instances.length;
      u32[129] = bucketCount;
      u32[130] = hzbDims.width;
      u32[131] = hzbDims.height;
      u32[132] = hzbDims.mipLevelCount;
      u32[133] = workEntry.maxChunks;
      u32[134] = workEntry.maxOccluded;
      u32[135] = passes.passCount;
      u32[136] = passes.primaryPass;
      u32[137] = passes.shadowPass < 0 ? 0xffffffff : passes.shadowPass;
      u32[138] = passes.secondaryPassMask;
      u32[139] = passes.outlinePass < 0 ? 0xffffffff : passes.outlinePass;
      u32[140] = chunkBaseWord;
      u32[141] = occludedBaseWord;
      u32[142] = feedbackBaseWord;
      u32[143] = feedbackPageCount;
      device.queue.writeBuffer(uBuf, 0, words);

      // Update stored history for the next frame.
      history.set(frame.viewId, {
        viewFromWorld: [...frame.viewFromWorld],
        projection: [...frame.projection],
        cameraPos: [frame.cameraPos[0], frame.cameraPos[1], frame.cameraPos[2]],
        zNear: curProj.zNear,
        isOrtho: curProj.isOrtho,
        hzbWidth: hzbDims.width,
        hzbHeight: hzbDims.height,
      });

      const cullUniforms = graph.importBuffer("icicle.cullUniforms", uBuf);
      const cullWork = graph.importBuffer("icicle.cullWork", workEntry.buffer);
      const cullDispatch = graph.createBuffer("icicle.cullDispatch", { size: 32 });
      const prevWorlds = graph.importBuffer(
        "icicle.prevWorlds",
        instances.uploadPrevWorlds(session),
      );
      const bases = graph.importBuffer("icicle.cullBases", frame.basesBuffer);
      // 2 * bucketCount indirect draws: [0..B-1] for Pass 1 (and shadow/secondary), [B..2B-1] for Pass 2 primary.
      const draws = graph.createBuffer("icicle.drawBuckets", {
        size: Math.max(32, 32 * bucketCount),
      });
      const visible = graph.createBuffer("icicle.visibleClusters", {
        size: Math.max(16, 8 * Math.max(1, totalCapacity)),
      });

      graph.computePass(
        "cull_instances",
        {
          reads: [
            [cullUniforms, "uniform"],
            [frame.instanceBuffer, "storage"],
            [bases, "storage"],
            [prevWorlds, "storage"],
            [prevHzb, "sampled"],
          ],
          writes: [
            [draws, "storage"],
            [cullWork, "storage"],
            [cullDispatch, "storage"],
          ],
        },
        (pass, r) => {
          if (!resetPipe.pipeline || !instPipe.pipeline) return;
          const stageAGroup = device.createBindGroup({
            layout: stageALayout,
            entries: [
              ...[
                cullUniforms,
                frame.instanceBuffer,
                bases,
                draws,
                cullWork,
                cullDispatch,
                prevWorlds,
              ].map((h, binding) => ({ binding, resource: { buffer: r.buffer(h) } })),
              { binding: 7, resource: r.texture(prevHzb).createView() },
            ],
          });
          pass.setBindGroup(0, stageAGroup);
          pass.setPipeline(resetPipe.pipeline);
          const resetItems = Math.max(bucketCount * 2, feedbackPageCount);
          pass.dispatchWorkgroups(Math.max(1, Math.ceil(resetItems / 64)));

          if (instances.length === 0 || bucketCount === 0) return;
          pass.setPipeline(instPipe.pipeline);
          pass.dispatchWorkgroups(Math.ceil(instances.length / 64));
        },
      );

      graph.computePass(
        "cull_pass1",
        {
          reads: [
            [cullUniforms, "uniform"],
            [frame.geometryBuffer, "storage"],
            [frame.instanceBuffer, "storage"],
            [prevWorlds, "storage"],
            [frame.materialBuffer, "storage"],
            [bases, "storage"],
            [prevHzb, "sampled"],
            [cullDispatch, "indirect"],
          ],
          writes: [
            [draws, "storage"],
            [visible, "storage"],
            [cullWork, "storage"],
          ],
        },
        (pass, r) => {
          if (!pass1Pipe.pipeline || instances.length === 0 || bucketCount === 0) return;
          pass.setPipeline(pass1Pipe.pipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: pass1Layout,
              entries: [
                ...[
                  cullUniforms,
                  frame.geometryBuffer,
                  frame.instanceBuffer,
                  prevWorlds,
                  frame.materialBuffer,
                  bases,
                  draws,
                  visible,
                  cullWork,
                ].map((h, binding) => ({ binding, resource: { buffer: r.buffer(h) } })),
                { binding: 9, resource: r.texture(prevHzb).createView() },
              ],
            }),
          );
          pass.dispatchWorkgroupsIndirect(r.buffer(cullDispatch), 0);
        },
      );

      if (feedbackPageCount > 0 && feedbackSink) {
        feedbackSink.recordFeedbackCopy(
          graph,
          frame.viewId,
          cullWork,
          feedbackBaseWord,
          feedbackPageCount,
        );
      }

      return {
        draws,
        visible,
        cullUniforms,
        cullDispatch,
        cullWork,
        bases,
        prevWorlds,
        prevHzb,
        currentHzb,
        hzbWidth: hzbDims.width,
        hzbHeight: hzbDims.height,
        hzbMipCount: hzbDims.mipLevelCount,
      };
    },

    setupMidHzbAndPass2(graph, frame, state, sceneDepth) {
      const midHzb = graph.createTexture("icicle.hzbMid", {
        format: "r32float",
        size: [state.hzbWidth, state.hzbHeight],
        mipLevelCount: state.hzbMipCount,
      });
      graph.computePass(
        "hzb_mid",
        {
          reads: [
            [sceneDepth, "sampled"],
            [midHzb, "sampled"],
          ],
          writes: [[midHzb, "storage"]],
        },
        (pass, r) => {
          hzbBuilder.encode(pass, r.texture(sceneDepth), r.texture(midHzb));
        },
      );
      graph.computePass(
        "cull_prep2",
        {
          reads: [
            [state.cullUniforms, "uniform"],
            [frame.instanceBuffer, "storage"],
            [state.bases, "storage"],
            [state.prevWorlds, "storage"],
            [midHzb, "sampled"],
          ],
          writes: [
            [state.draws, "storage"],
            [state.cullWork, "storage"],
            [state.cullDispatch, "storage"],
          ],
        },
        (pass, r) => {
          if (!prep2Pipe.pipeline || instances.length === 0 || frame.bucketCount === 0) return;
          pass.setPipeline(prep2Pipe.pipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: stageALayout,
              entries: [
                ...[
                  state.cullUniforms,
                  frame.instanceBuffer,
                  state.bases,
                  state.draws,
                  state.cullWork,
                  state.cullDispatch,
                  state.prevWorlds,
                ].map((h, binding) => ({ binding, resource: { buffer: r.buffer(h) } })),
                { binding: 7, resource: r.texture(midHzb).createView() },
              ],
            }),
          );
          pass.dispatchWorkgroups(1);
        },
      );

      graph.computePass(
        "cull_pass2",
        {
          reads: [
            [state.cullUniforms, "uniform"],
            [frame.geometryBuffer, "storage"],
            [frame.instanceBuffer, "storage"],
            [frame.materialBuffer, "storage"],
            [state.bases, "storage"],
            [midHzb, "sampled"],
            [state.cullDispatch, "indirect"],
          ],
          writes: [
            [state.draws, "storage"],
            [state.visible, "storage"],
            [state.cullWork, "storage"],
          ],
        },
        (pass, r) => {
          if (!pass2Pipe.pipeline || instances.length === 0 || frame.bucketCount === 0) return;
          pass.setPipeline(pass2Pipe.pipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: pass2Layout,
              entries: [
                ...[
                  state.cullUniforms,
                  frame.geometryBuffer,
                  frame.instanceBuffer,
                  frame.materialBuffer,
                  state.bases,
                  state.draws,
                  state.visible,
                  state.cullWork,
                ].map((h, binding) => ({ binding, resource: { buffer: r.buffer(h) } })),
                { binding: 8, resource: r.texture(midHzb).createView() },
              ],
            }),
          );
          pass.dispatchWorkgroupsIndirect(r.buffer(state.cullDispatch), 16);
        },
      );
    },

    setupFinalHzb(graph, state, sceneDepth) {
      graph.computePass(
        "hzb_final",
        {
          reads: [
            [sceneDepth, "sampled"],
            [state.currentHzb, "sampled"],
          ],
          writes: [[state.currentHzb, "storage"]],
        },
        (pass, r) => {
          hzbBuilder.encode(pass, r.texture(sceneDepth), r.texture(state.currentHzb));
        },
      );
    },

    async readStats(viewId) {
      const entry = workBuffers.get(viewId);
      if (!entry) {
        return {
          candidateClusters: 0,
          visiblePass1: 0,
          visiblePass2: 0,
          culledFrustum: 0,
          culledCone: 0,
          culledHzb: 0,
          lodDistribution: [0, 0, 0, 0, 0, 0, 0, 0],
        };
      }
      const bytes = STATS_WORDS * 4;
      const readback = device.createBuffer({
        label: "icicle.clusterStats.readback",
        size: bytes,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      const enc = device.createCommandEncoder({ label: "icicle.clusterStats" });
      enc.copyBufferToBuffer(entry.buffer, 0, readback, 0, bytes);
      device.queue.submit([enc.finish()]);
      await readback.mapAsync(GPUMapMode.READ);
      const data = new Uint32Array(readback.getMappedRange().slice(0));
      readback.unmap();
      readback.destroy();
      return {
        candidateClusters: data[0] ?? 0,
        visiblePass1: data[1] ?? 0,
        visiblePass2: data[2] ?? 0,
        culledFrustum: data[3] ?? 0,
        culledCone: data[4] ?? 0,
        culledHzb: data[5] ?? 0,
        lodDistribution: Array.from(data.subarray(6, 14)),
      };
    },

    async readPageFeedback(viewId) {
      const entry = workBuffers.get(viewId);
      if (!entry || entry.lastFeedbackCount === 0) return new Uint32Array(0);
      const bytes = entry.lastFeedbackCount * 4;
      const readback = device.createBuffer({
        label: "icicle.pageFeedback.readback",
        size: bytes,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      const enc = device.createCommandEncoder({ label: "icicle.pageFeedback" });
      enc.copyBufferToBuffer(entry.buffer, entry.lastFeedbackBase * 4, readback, 0, bytes);
      device.queue.submit([enc.finish()]);
      await readback.mapAsync(GPUMapMode.READ);
      const data = new Uint32Array(readback.getMappedRange().slice(0));
      readback.unmap();
      readback.destroy();
      return data;
    },

    resetHistory(viewId) {
      if (viewId === undefined) history.clear();
      else history.delete(viewId);
    },

    async ready() {
      await Promise.all([hzbBuilder.ready(), session.pipelines.ready()]);
    },
  };
}
