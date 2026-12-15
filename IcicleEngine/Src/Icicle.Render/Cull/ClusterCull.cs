using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.Cull;

public sealed record VirtualGeometryOptions
{
    public float LodErrorThreshold { get; init; } = 1.0f;
    public float ShadowLodErrorThreshold { get; init; } = 2.5f;
    public bool EnableOcclusion { get; init; } = true;
    public bool EnableConeCull { get; init; } = true;
    public bool EnableLodCut { get; init; } = true;
}

public sealed record ClusterStats(
    uint CandidateClusters,
    uint VisiblePass1,
    uint VisiblePass2,
    uint CulledFrustum,
    uint CulledCone,
    uint CulledHzb,
    uint[] LodDistribution);

public readonly record struct ClusterCullerPassConfig(
    int PassCount,
    int PrimaryPass,
    int ShadowPass,
    uint SecondaryPassMask,
    int OutlinePass);

public interface IPageFeedbackSink
{
    void RecordFeedbackCopy(IGraphBuilder graph, string viewId, GraphBuffer cullWork, uint feedbackBaseWord, uint pageCount);
}

public sealed record ViewCullFrame
{
    public required string ViewId { get; init; }
    public required uint Width { get; init; }
    public required uint Height { get; init; }
    public required float[] ViewFromWorld { get; init; }
    public required float[] Projection { get; init; }
    public required float[] CameraPos { get; init; }
    public required float[] CameraPlanes { get; init; }
    public required float[] ShadowPlanes { get; init; }
    public required float ShadowTexel { get; init; }
    public required float[] SunDirection { get; init; }
    public required int BucketCount { get; init; }
    public required int TotalCapacity { get; init; }
    /// <summary>Sum of primary prepass bucket capacities; falls back to <see cref="TotalCapacity"/> when &lt;= 0.</summary>
    public int PrimaryCapacity { get; init; }
    /// <summary>Additional cluster count for non-opaque instances (e.g. transparent meshes) included in GPU chunk expansion.</summary>
    public int ExtraCullClusters { get; init; }
    public required IGpuBuffer BasesBuffer { get; init; }
    public required GraphBuffer InstanceBuffer { get; init; }
    public required GraphBuffer MaterialBuffer { get; init; }
    public required GraphBuffer GeometryBuffer { get; init; }
}

public sealed record ViewCullState(
    GraphBuffer Draws,
    GraphBuffer Visible,
    GraphBuffer CullUniforms,
    GraphBuffer CullDispatch,
    GraphBuffer CullWork,
    GraphBuffer Bases,
    GraphBuffer PrevWorlds,
    GraphTexture PrevHzb,
    GraphTexture CurrentHzb,
    uint HzbWidth,
    uint HzbHeight,
    uint HzbMipCount);

/// <summary>
/// Two-pass GPU cluster culler supporting Cluster DAG LOD cut selection, frustum &amp; local-space normal-cone
/// backface culling, conservative Reversed-Z HZB occlusion culling, and T0/T1/T2 indirect draws.
/// </summary>
public sealed class ClusterCuller : IDisposable
{
    public const int VerticesPerCluster = 384;
    public const int OffsetAlignment = 256;
    public const int ChunkSize = 64;
    public const int CullUniformWords = 144; // 576 B
    public const int StatsWords = 16;        // 64 B
    public const int WorkHeaderWords = 20;

    private const uint FlagIsOrtho = 1u << 0;
    private const uint FlagPrevIsOrtho = 1u << 1;
    private const uint FlagHzbValid = 1u << 2;
    private const uint FlagEnableOcclusion = 1u << 3;
    private const uint FlagEnableCone = 1u << 4;
    private const uint FlagEnableLod = 1u << 5;

    private const string CullLibShader = """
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
  camera_pos: vec4f,
  prev_camera_pos: vec4f,
  lod_params: vec4f,
  sun_flags: vec4f,
  counts: vec4u,
  limits: vec4u,
  passes: vec4u,
  work_layout: vec4u,
}

const vertices_per_cluster = 384u;
const base_stride = 64u;
const chunk_size = 64u;
const flag_is_ortho = 1u;
const flag_prev_is_ortho = 2u;
const flag_hzb_valid = 4u;
const flag_enable_occlusion = 8u;
const flag_enable_cone = 16u;
const flag_enable_lod = 32u;

const stat_candidate = 0u;
const stat_pass1 = 1u;
const stat_pass2 = 2u;
const stat_frustum = 3u;
const stat_cone = 4u;
const stat_hzb = 5u;
const stat_lod_base = 6u;
const work_occluded_count = 16u;
const work_chunk_count = 17u;
const max_dispatch_x = 65535u;
const mask_view = 1u;
const mask_shadow = 2u;
const mask_inst_hzb_occluded = 4u;

@group(constants::bases_group) @binding(constants::bases_binding)
var<storage, read> bases: array<u32>;

fn base_of(idx: u32) -> u32 {
  return bases[base_stride * idx];
}

fn draw_word_of(idx: u32) -> u32 {
  return 4u * bases[base_stride * idx + 1u];
}

fn bucket_pending(idx: u32) -> bool {
  return bases[base_stride * idx + 2u] != 0u;
}

@if(icicle_tier_t0) fn first_instance_of(idx: u32) -> u32 { return 0u; }
@if(!icicle_tier_t0) fn first_instance_of(idx: u32) -> u32 { return base_of(idx); }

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

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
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
    for (var s = 0u; s < 20u; s++) {
      atomicStore(&work[s], 0u);
    }
  }
  if (idx < cull.work_layout.w) {
    atomicStore(&work[cull.work_layout.z + idx], 0u);
  }
  if (idx >= total_draws) { return; }
  let d = draw_word_of(idx);
  atomicStore(&draws[d], vertices_per_cluster);
  atomicStore(&draws[d + 1u], 0u);
  atomicStore(&draws[d + 2u], 0u);
  atomicStore(&draws[d + 3u], first_instance_of(idx));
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
  let first_chunk = atomicAdd(&work[work_chunk_count], num_chunks);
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

@compute @workgroup_size(1) fn prepare_pass1() {
  let total = min(atomicLoad(&work[work_chunk_count]), cull.limits.y);
  let gx = min(total, max_dispatch_x);
  let gy = select(1u, (total + max_dispatch_x - 1u) / max_dispatch_x, total > 0u);
  atomicStore(&dispatch_args[0], gx);
  atomicStore(&dispatch_args[1], gy);
  atomicStore(&dispatch_args[2], 1u);
}

@compute @workgroup_size(1) fn prepare_pass2() {
  let occ = min(atomicLoad(&work[work_occluded_count]), cull.limits.z);
  let groups = (occ + 63u) / 64u;
  let gx = min(groups, max_dispatch_x);
  let gy = select(1u, (groups + max_dispatch_x - 1u) / max_dispatch_x, groups > 0u);
  atomicStore(&dispatch_args[4], gx);
  atomicStore(&dispatch_args[5], gy);
  atomicStore(&dispatch_args[6], 1u);
}
""";

    private const string Pass1Shader = """
import icicle_geometry::{
  cluster_bounds, cluster_lod, cluster_lod_is_leaf, cluster_lod_is_root,
  page_is_resident, no_page_base,
};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{header, draw_bucket, no_draw_bucket};
import icicle_cluster_cull::{
  CullUniforms, base_of, draw_word_of, bucket_pending, sphere_inside, max_world_scale, projected_error_px, cluster_on_cut,
  cone_backfacing, hzb_occluded, flag_is_ortho, flag_prev_is_ortho, flag_hzb_valid,
  flag_enable_occlusion, flag_enable_cone, flag_enable_lod,
  stat_candidate, stat_pass1, stat_frustum, stat_cone, stat_lod_base, work_occluded_count, work_chunk_count, max_dispatch_x,
  mask_view, mask_shadow, mask_inst_hzb_occluded,
};

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> prev_worlds: array<mat3x4f>;
@group(0) @binding(6) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(7) var<storage, read_write> visible: array<vec2u>;
@group(0) @binding(8) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(9) var prev_hzb: texture_2d<f32>;

const feedback_used_bit = 0x80000000u;
const feedback_priority_mask = 0x7fffffffu;

fn append_bucket(b: u32, slot: u32, c: u32) {
  let pos = base_of(b) + atomicAdd(&draws[draw_word_of(b) + 1u], 1u);
  visible[pos] = vec2u(slot, c);
}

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
  if (child_local != 0xffffu && !page_is_resident(page_base + child_local)) {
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
  let chunk_idx = wg.x + wg.y * max_dispatch_x;
  let chunk_total = min(atomicLoad(&work[work_chunk_count]), cull.limits.y);
  if (chunk_idx >= chunk_total) { return; }
  let chunk_o = cull.work_layout.x + chunk_idx * 4u;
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

  let cb = cluster_bounds(c);
  let lod = cluster_lod(c);
  let is_streamed = !is_deformed && inst.page_base != no_page_base;
  var self_page = 0u;
  var child_local = 0xffffu;
  if (is_streamed) {
    let local_page = lod.packed_pages & 0xffffu;
    child_local = (lod.packed_pages >> 16u) & 0xffffu;
    self_page = inst.page_base + local_page;
    if (!page_is_resident(self_page)) { return; }
  }
  let mat_h = header(inst.material);
  let pb = draw_bucket(inst.material, cull.passes.x);
  let ob = select(no_draw_bucket, draw_bucket(inst.material, cull.passes.w), cull.passes.w != 0xffffffffu);
  let shb = select(no_draw_bucket, draw_bucket(inst.material, cull.passes.y), cull.passes.y != 0xffffffffu);
  var has_secondary = false;
  var pending = false;
  for (var p = 0u; p < cull.limits.w; p++) {
    if (((cull.passes.z >> p) & 1u) == 0u) { continue; }
    let secondary = draw_bucket(inst.material, p);
    if (secondary == no_draw_bucket) { continue; }
    has_secondary = true;
    if (bucket_pending(secondary)) { pending = true; break; }
  }
  let has_view_draw = !pending && (pb != no_draw_bucket || ob != no_draw_bucket || has_secondary);
  if (!has_view_draw && shb == no_draw_bucket && !is_streamed) { return; }

  if ((mask & mask_view) != 0u && (has_view_draw || is_streamed)) {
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
      if (has_view_draw) { atomicAdd(&work[stat_candidate], 1u); }
      let has_cluster_sphere = !is_deformed && cb.sphere.w > 0.0;
      let ws = select(
        vec4f(vec4f(inst.bounds.xyz, 1.0) * w, inst.bounds.w * scale),
        vec4f(vec4f(cb.sphere.xyz, 1.0) * w, cb.sphere.w * scale),
        has_cluster_sphere,
      );
      if (has_cluster_sphere && !sphere_inside(cull.camera_planes, ws)) {
        if (has_view_draw) { atomicAdd(&work[stat_frustum], 1u); }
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
        if (has_view_draw) {
          if (ob != no_draw_bucket) { append_bucket(ob, slot, c); }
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
              if (pb != no_draw_bucket) { append_bucket(pb, slot, c); }
              for (var p = 0u; p < cull.limits.w; p++) {
                if (((cull.passes.z >> p) & 1u) != 0u) {
                  let sb = draw_bucket(inst.material, p);
                  if (sb != no_draw_bucket) { append_bucket(sb, slot, c); }
                }
              }
            }
          }
        }
      }
    }
  }

  if (!pending && (mask & mask_shadow) != 0u && shb != no_draw_bucket) {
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
""";

    private const string Pass2Shader = """
import icicle_geometry::{cluster_bounds, cluster_lod};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::{draw_bucket, no_draw_bucket};
import icicle_cluster_cull::{
  CullUniforms, base_of, draw_word_of, max_world_scale, hzb_occluded, flag_is_ortho,
  stat_pass2, stat_hzb, stat_lod_base, work_occluded_count, max_dispatch_x,
};

@group(0) @binding(0) var<uniform> cull: CullUniforms;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(6) var<storage, read_write> visible: array<vec2u>;
@group(0) @binding(7) var<storage, read_write> work: array<atomic<u32>>;
@group(0) @binding(8) var mid_hzb: texture_2d<f32>;

fn append_bucket(b: u32, slot: u32, c: u32) {
  let pos = base_of(b) + atomicAdd(&draws[draw_word_of(b) + 1u], 1u);
  visible[pos] = vec2u(slot, c);
}

@compute @workgroup_size(64) fn cull_clusters_pass2(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let occ_count = min(atomicLoad(&work[work_occluded_count]), cull.limits.z);
  let idx = (wg.x + wg.y * max_dispatch_x) * 64u + lid.x;
  if (idx >= occ_count) { return; }
  let o = cull.work_layout.y + idx * 2u;
  let slot = atomicLoad(&work[o]);
  let c = atomicLoad(&work[o + 1u]);

  let inst = instances[slot];
  let w = inst.world;
  let scale = max_world_scale(w);
  let is_deformed = (inst.flags & instance_deformed) != 0u;
  let cb = cluster_bounds(c);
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
  let lod = cluster_lod(c);
  let lvl = min(lod.packed_meta & 0xffu, 7u);
  atomicAdd(&work[stat_lod_base + lvl], 1u);

  let pb = draw_bucket(inst.material, cull.passes.x);
  if (pb != no_draw_bucket) {
    append_bucket(cull.counts.y + pb, slot, c);
    if (cull.passes.z != 0u) { append_bucket(pb, slot, c); }
  }
  for (var p = 0u; p < cull.limits.w; p++) {
    if (((cull.passes.z >> p) & 1u) != 0u) {
      let sb = draw_bucket(inst.material, p);
      if (sb != no_draw_bucket) { append_bucket(sb, slot, c); }
    }
  }
}
""";

    private sealed record HzbView(
        float[] ViewFromWorld,
        float[] Projection,
        float[] CameraPos,
        float ZNear,
        bool IsOrtho);

    private sealed class WorkBuffer(GrowableBuffer buffer, Action onDispose) : IDisposable
    {
        public readonly GrowableBuffer Buffer = buffer;
        public int[] Capacity = [0, 0, 0]; // chunks, occluded, feedback
        public uint LastFeedbackBase;
        public uint LastFeedbackCount;
        public void Dispose()
        {
            Buffer.Dispose();
            onDispose();
        }
    }

    private readonly GpuSession _session;
    private readonly GeometryPool _geometry;
    private readonly InstancePool _instances;
    private readonly ClusterCullerPassConfig _passes;
    private readonly VirtualGeometryOptions _vg;
    private readonly IPageFeedbackSink? _feedbackSink;
    private readonly HzbBuilder _hzbBuilder;
    private readonly IGpuBindGroupLayout _stageALayout;
    private readonly IGpuBindGroupLayout _pass1Layout;
    private readonly IGpuBindGroupLayout _pass2Layout;
    private readonly IGpuPipelineLayout _stageAPipeLayout;
    private readonly IGpuPipelineLayout _pass1PipeLayout;
    private readonly IGpuPipelineLayout _pass2PipeLayout;
    private readonly CachedPipeline<IGpuComputePipeline> _resetPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _instPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _prep1Pipe;
    private readonly CachedPipeline<IGpuComputePipeline> _prep2Pipe;
    private readonly CachedPipeline<IGpuComputePipeline> _pass1Pipe;
    private readonly CachedPipeline<IGpuComputePipeline> _pass2Pipe;
    private readonly Dictionary<string, WorkBuffer> _workBuffers = new(StringComparer.Ordinal);
    private bool _loggedWorkClamp;

    private static readonly ShaderLibrary CullLibrary = new(
        "icicle_cluster_cull",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = CullLibShader,
            ["./pass1.wesl"] = Pass1Shader,
            ["./pass2.wesl"] = Pass2Shader,
        });

    public ClusterCuller(
        GpuSession session,
        GeometryPool geometry,
        InstancePool instances,
        ClusterCullerPassConfig passes,
        VirtualGeometryOptions? virtualGeometry = null,
        IPageFeedbackSink? feedbackSink = null)
    {
        _session = session;
        _geometry = geometry;
        _instances = instances;
        _passes = passes;
        _vg = virtualGeometry ?? new VirtualGeometryOptions();
        _feedbackSink = feedbackSink;
        _hzbBuilder = new HzbBuilder(session);

        var device = session.Device;
        var tier = session.Tier;
        var libs = new ShaderLibraries();
        libs.Add(GeometryPool.Library);
        libs.Add(InstancePool.Library);
        libs.Add(MaterialTable.Library);
        libs.Add(CullLibrary);

        static GpuBindGroupLayoutEntry Ro(uint b) => new() { Binding = b, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } };
        static GpuBindGroupLayoutEntry Rw(uint b) => new() { Binding = b, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage } };
        static GpuBindGroupLayoutEntry Uni(uint b) => new() { Binding = b, Visibility = GpuShaderStage.Compute, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } };
        static GpuBindGroupLayoutEntry HzbTex(uint b) => new() { Binding = b, Visibility = GpuShaderStage.Compute, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.UnfilterableFloat } };

        _stageALayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.clusterCull.stageA",
            Entries = [Uni(0), Ro(1), Ro(2), Rw(3), Rw(4), Rw(5), Ro(6), HzbTex(7)],
        });
        _pass1Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.clusterCull.pass1",
            Entries = [Uni(0), Ro(1), Ro(2), Ro(3), Ro(4), Ro(5), Rw(6), Rw(7), Rw(8), HzbTex(9)],
        });
        _pass2Layout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.clusterCull.pass2",
            Entries = [Uni(0), Ro(1), Ro(2), Ro(3), Ro(4), Rw(5), Rw(6), Rw(7), HzbTex(8)],
        });

        var stageAPl = _stageAPipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_stageALayout] });
        var stageAConst = new Dictionary<string, int>(StringComparer.Ordinal) { ["bases_group"] = 0, ["bases_binding"] = 2 };
        CachedPipeline<IGpuComputePipeline> StageAPipe(string entry) =>
            session.Pipelines.Compute(
                $"icicle.clusterCull.{entry}/{tier}",
                new ComputePipelineRequest(
                    () => libs.Link("icicle_cluster_cull::lib", tier, device.Features, constants: stageAConst, entryPoints: [entry]),
                    new ComputePipelineState
                    {
                        Label = $"icicle.clusterCull.{entry}",
                        Layout = stageAPl,
                        Compute = new ComputeStageState { EntryPoint = entry },
                    }));

        _resetPipe = StageAPipe("reset");
        _instPipe = StageAPipe("cull_instances");
        _prep1Pipe = StageAPipe("prepare_pass1");
        _prep2Pipe = StageAPipe("prepare_pass2");

        _pass1PipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_pass1Layout] });
        _pass2PipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_pass2Layout] });
        var pass1Const = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0, ["geometry_binding"] = 1,
            ["materials_group"] = 0, ["materials_binding"] = 4,
            ["bases_group"] = 0, ["bases_binding"] = 5,
        };
        _pass1Pipe = session.Pipelines.Compute(
            $"icicle.clusterCull.pass1/{tier}",
            new ComputePipelineRequest(
                () => libs.Link("icicle_cluster_cull::pass1", tier, device.Features, constants: pass1Const),
                new ComputePipelineState
                {
                    Label = "icicle.clusterCull.pass1",
                    Layout = _pass1PipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "cull_clusters_pass1" },
                }));

        var pass2Const = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0, ["geometry_binding"] = 1,
            ["materials_group"] = 0, ["materials_binding"] = 3,
            ["bases_group"] = 0, ["bases_binding"] = 4,
        };
        _pass2Pipe = session.Pipelines.Compute(
            $"icicle.clusterCull.pass2/{tier}",
            new ComputePipelineRequest(
                () => libs.Link("icicle_cluster_cull::pass2", tier, device.Features, constants: pass2Const),
                new ComputePipelineState
                {
                    Label = "icicle.clusterCull.pass2",
                    Layout = _pass2PipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "cull_clusters_pass2" },
                }));
    }

    private static (bool IsOrtho, float ZNear) ProjectionInfo(float[] p)
    {
        var isOrtho = MathF.Abs(p[11]) < 0.5f;
        if (isOrtho)
        {
            var p10 = p[10];
            var zNear = MathF.Abs(p10) > 1e-8f ? (p[14] - 1f) / p10 : 0f;
            return (true, zNear);
        }
        var denom = 1f + p[10];
        var zn = MathF.Abs(denom) > 1e-8f ? p[14] / denom : 0.1f;
        return (false, MathF.Max(zn, 1e-4f));
    }

    private static ulong WorkBufferBytes(int chunks, int occluded, int feedback) =>
        4UL * ((ulong)WorkHeaderWords + (ulong)chunks * 4UL + (ulong)occluded * 2UL + (ulong)feedback);

    private WorkBuffer GetWorkBuffer(IGraphBuilder graph, string viewId, int chunks, int occluded, int feedback)
    {
        var work = graph.PerView("icicle.cullWork", () =>
        {
            var buf = new GrowableBuffer(
                _session,
                $"icicle.cullWork.{viewId}",
                GpuBufferUsage.Storage | GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst);
            var wb = new WorkBuffer(buf, () => _workBuffers.Remove(viewId));
            _workBuffers[viewId] = wb;
            return wb;
        });
        var maxBytes = Math.Min(_session.Limits.MaxStorageBufferBindingSize, _session.Limits.MaxBufferSize);
        var effChunks = Math.Max(work.Capacity[0], chunks);
        var effOccluded = Math.Max(work.Capacity[1], occluded);
        var effFeedback = Math.Max(work.Capacity[2], feedback);
        if (WorkBufferBytes(effChunks, effOccluded, effFeedback) > maxBytes)
        {
            var maxWords = maxBytes / 4UL;
            var baseWords = (ulong)WorkHeaderWords + (ulong)chunks * 4UL + (ulong)feedback;
            if (maxWords >= baseWords)
            {
                var clampedOccluded = (int)Math.Min((ulong)occluded, (maxWords - baseWords) / 2UL);
                if (clampedOccluded < occluded && !_loggedWorkClamp)
                {
                    _loggedWorkClamp = true;
                    Console.Error.WriteLine(
                        $"[icicle.render] ClusterCull work buffer exceeds device storage limit ({maxBytes} B); clamping occluded cluster capacity from {occluded} to {clampedOccluded}.");
                }
                var bytes = WorkBufferBytes(chunks, clampedOccluded, feedback);
                if (!work.Buffer.IsAllocated || work.Buffer.Size < bytes || work.Buffer.Size > maxBytes)
                    work.Buffer.Grow(bytes);
                if (work.Capacity[0] != chunks || work.Capacity[1] != clampedOccluded || work.Capacity[2] != feedback)
                    work.Capacity = [chunks, clampedOccluded, feedback];
                return work;
            }
        }
        ReadOnlySpan<int> need = [chunks, occluded, feedback];
        var grown = GrowableBuffer.GrownCapacity(
            work.Capacity,
            need,
            c => GrowableBuffer.StorageRefusal(_session, "The ClusterCull work buffer", [WorkBufferBytes(c[0], c[1], c[2])]));
        if (grown is not null)
        {
            work.Buffer.Grow(WorkBufferBytes(grown[0], grown[1], grown[2]));
            work.Capacity = grown;
        }
        return work;
    }

    public ViewCullState SetupPass1(IGraphBuilder graph, ViewCullFrame frame)
    {
        var hzbDims = HzbBuilder.ComputeDimensions(frame.Width, frame.Height);
        var (isOrtho, zNear) = ProjectionInfo(frame.Projection);
        var hzbHist = graph.History(
            PublishedResources.Hzb,
            new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.R32Float,
                Size = [hzbDims.Width, hzbDims.Height],
                MipLevelCount = hzbDims.MipLevelCount,
            },
            new HzbView(
                (float[])frame.ViewFromWorld.Clone(),
                (float[])frame.Projection.Clone(),
                [frame.CameraPos[0], frame.CameraPos[1], frame.CameraPos[2]],
                zNear,
                isOrtho));
        var prev = hzbHist.HasState ? hzbHist.State : null;

        var feedbackPages = _geometry.UsedPages;
        var primaryCapacity = frame.PrimaryCapacity > 0 ? frame.PrimaryCapacity : frame.TotalCapacity;
        var maxClusters = Math.Max(64, primaryCapacity);
        var work = GetWorkBuffer(
            graph,
            frame.ViewId,
            ComputeWorkChunkBudget(_instances.Length, primaryCapacity, frame.ExtraCullClusters),
            maxClusters,
            feedbackPages == 0 ? 0 : Math.Max(64, feedbackPages));

        var maxChunks = work.Capacity[0];
        var maxOccluded = work.Capacity[1];
        var chunkBaseWord = (uint)WorkHeaderWords;
        var occludedBaseWord = chunkBaseWord + (uint)maxChunks * 4u;
        var feedbackBaseWord = occludedBaseWord + (uint)maxOccluded * 2u;
        work.LastFeedbackBase = feedbackBaseWord;
        work.LastFeedbackCount = (uint)feedbackPages;

        var rawBytes = new byte[CullUniformWords * 4];
        var f32 = MemoryMarshal.Cast<byte, float>(rawBytes);
        var u32 = MemoryMarshal.Cast<byte, uint>(rawBytes);
        frame.ViewFromWorld.CopyTo(f32);
        (prev?.ViewFromWorld ?? frame.ViewFromWorld).CopyTo(f32.Slice(16));
        frame.Projection.CopyTo(f32.Slice(32));
        (prev?.Projection ?? frame.Projection).CopyTo(f32.Slice(48));
        frame.CameraPlanes.CopyTo(f32.Slice(64));
        frame.ShadowPlanes.CopyTo(f32.Slice(88));
        f32[112] = frame.CameraPos[0];
        f32[113] = frame.CameraPos[1];
        f32[114] = frame.CameraPos[2];
        f32[115] = zNear;
        var pCam = prev?.CameraPos ?? frame.CameraPos;
        f32[116] = pCam[0];
        f32[117] = pCam[1];
        f32[118] = pCam[2];
        f32[119] = prev?.ZNear ?? zNear;
        f32[120] = 0.5f * frame.Height * frame.Projection[5];
        f32[121] = _vg.LodErrorThreshold;
        f32[122] = frame.ShadowTexel > 0f ? 1f / frame.ShadowTexel : 0f;
        f32[123] = _vg.ShadowLodErrorThreshold;
        var sunLen = MathF.Sqrt(
            frame.SunDirection[0] * frame.SunDirection[0] +
            frame.SunDirection[1] * frame.SunDirection[1] +
            frame.SunDirection[2] * frame.SunDirection[2]);
        if (sunLen < 1e-6f) sunLen = 1f;
        f32[124] = frame.SunDirection[0] / sunLen;
        f32[125] = frame.SunDirection[1] / sunLen;
        f32[126] = frame.SunDirection[2] / sunLen;
        u32[127] =
            (isOrtho ? FlagIsOrtho : 0u) |
            ((prev?.IsOrtho ?? isOrtho) ? FlagPrevIsOrtho : 0u) |
            (prev is not null ? FlagHzbValid : 0u) |
            (_vg.EnableOcclusion ? FlagEnableOcclusion : 0u) |
            (_vg.EnableConeCull ? FlagEnableCone : 0u) |
            (_vg.EnableLodCut ? FlagEnableLod : 0u);
        u32[128] = (uint)_instances.Length;
        u32[129] = (uint)frame.BucketCount;
        u32[130] = hzbDims.Width;
        u32[131] = hzbDims.Height;
        u32[132] = hzbDims.MipLevelCount;
        u32[133] = (uint)maxChunks;
        u32[134] = (uint)maxOccluded;
        u32[135] = (uint)_passes.PassCount;
        u32[136] = (uint)_passes.PrimaryPass;
        u32[137] = _passes.ShadowPass < 0 ? 0xffffffffu : (uint)_passes.ShadowPass;
        u32[138] = _passes.SecondaryPassMask;
        u32[139] = _passes.OutlinePass < 0 ? 0xffffffffu : (uint)_passes.OutlinePass;
        u32[140] = chunkBaseWord;
        u32[141] = occludedBaseWord;
        u32[142] = feedbackBaseWord;
        u32[143] = (uint)feedbackPages;

        var cullUniforms = graph.UploadBuffer("icicle.cullUniforms", rawBytes);
        var cullWork = graph.ImportBuffer("icicle.cullWork", work.Buffer.Buffer);
        var cullDispatch = graph.CreateBuffer("icicle.cullDispatch", new GraphBufferDescriptor(32));
        var prevWorlds = graph.ImportBuffer(PublishedResources.PrevWorlds, _instances.UploadPrevWorlds(_session));
        var bases = graph.ImportBuffer("icicle.cullBases", frame.BasesBuffer);
        var draws = graph.CreateBuffer(PublishedResources.DrawBuckets, new GraphBufferDescriptor((ulong)Math.Max(32, 32 * frame.BucketCount)));
        var visibleBytes = Math.Max(16UL, 8UL * (ulong)Math.Max(1, frame.TotalCapacity));
        if (GrowableBuffer.StorageRefusal(_session, "The Visible Clusters buffer", [visibleBytes]) is string visibleRefusal)
        {
            Console.Error.WriteLine($"[icicle.render] {visibleRefusal}");
            throw new ArgumentOutOfRangeException(nameof(frame), visibleRefusal);
        }
        var visible = graph.CreateBuffer(PublishedResources.VisibleClusters, new GraphBufferDescriptor(visibleBytes));
        var instanceCount = _instances.Length;
        var bucketCount = frame.BucketCount;
        var device = _session.Device;

        graph.ComputePass(
            "cull_instances",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(cullUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(frame.InstanceBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(bases, GraphBufferUsage.Storage),
                    GraphAccess.Read(prevWorlds, GraphBufferUsage.Storage),
                    GraphAccess.Read(hzbHist.Previous, GraphTextureUsage.Sampled),
                ],
                Writes =
                [
                    GraphAccess.Write(draws, GraphBufferUsage.Storage),
                    GraphAccess.Write(cullWork, GraphBufferUsage.Storage),
                    GraphAccess.Write(cullDispatch, GraphBufferUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                if (_resetPipe.Pipeline is null || _instPipe.Pipeline is null || _prep1Pipe.Pipeline is null) return;
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _stageALayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(cullUniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(frame.InstanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(bases)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(draws)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(cullWork)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(cullDispatch)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(prevWorlds)),
                        GpuBindGroupEntry.FromTextureView(7, r.Texture(hzbHist.Previous).CreateView()),
                    ],
                }));
                pass.SetBindGroup(0, bg);
                pass.SetPipeline(_resetPipe.Pipeline);
                var resetItems = (uint)Math.Max(bucketCount * 2, feedbackPages);
                pass.DispatchWorkgroups(Math.Max(1u, (resetItems + 63u) / 64u));
                if (instanceCount == 0 || bucketCount == 0) return;
                pass.SetPipeline(_instPipe.Pipeline);
                pass.DispatchWorkgroups(((uint)instanceCount + 63u) / 64u);
                pass.SetPipeline(_prep1Pipe.Pipeline);
                pass.DispatchWorkgroups(1);
            });

        graph.ComputePass(
            "cull_pass1",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(cullUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(frame.GeometryBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(frame.InstanceBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(prevWorlds, GraphBufferUsage.Storage),
                    GraphAccess.Read(frame.MaterialBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(bases, GraphBufferUsage.Storage),
                    GraphAccess.Read(hzbHist.Previous, GraphTextureUsage.Sampled),
                    GraphAccess.Read(cullDispatch, GraphBufferUsage.Indirect),
                ],
                Writes =
                [
                    GraphAccess.Write(draws, GraphBufferUsage.Storage),
                    GraphAccess.Write(visible, GraphBufferUsage.Storage),
                    GraphAccess.Write(cullWork, GraphBufferUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                if (_pass1Pipe.Pipeline is null || instanceCount == 0 || bucketCount == 0) return;
                pass.SetPipeline(_pass1Pipe.Pipeline);
                pass.SetBindGroup(0, r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _pass1Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(cullUniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(frame.GeometryBuffer)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(frame.InstanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(prevWorlds)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(frame.MaterialBuffer)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(bases)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(draws)),
                        GpuBindGroupEntry.FromBuffer(7, r.Buffer(visible)),
                        GpuBindGroupEntry.FromBuffer(8, r.Buffer(cullWork)),
                        GpuBindGroupEntry.FromTextureView(9, r.Texture(hzbHist.Previous).CreateView()),
                    ],
                })));
                pass.DispatchWorkgroupsIndirect(r.Buffer(cullDispatch), 0);
            });

        if (feedbackPages > 0 && _feedbackSink is not null)
            _feedbackSink.RecordFeedbackCopy(graph, frame.ViewId, cullWork, feedbackBaseWord, (uint)feedbackPages);

        return new ViewCullState(
            draws, visible, cullUniforms, cullDispatch, cullWork, bases, prevWorlds,
            hzbHist.Previous, hzbHist.Current, hzbDims.Width, hzbDims.Height, hzbDims.MipLevelCount);
    }

    public void SetupMidHzbAndPass2(IGraphBuilder graph, ViewCullFrame frame, ViewCullState state, GraphTexture sceneDepth)
    {
        var midHzb = graph.CreateTexture("icicle.hzbMid", new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.R32Float,
            Size = [state.HzbWidth, state.HzbHeight],
            MipLevelCount = state.HzbMipCount,
        });
        graph.ComputePass(
            "hzb_mid",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(sceneDepth, GraphTextureUsage.Sampled),
                    GraphAccess.Read(midHzb, GraphTextureUsage.Sampled),
                ],
                Writes = [GraphAccess.Write(midHzb, GraphTextureUsage.Storage)],
            },
            (pass, r) => _hzbBuilder.Encode(pass, r.Texture(sceneDepth), r.Texture(midHzb)));

        var instanceCount = _instances.Length;
        var bucketCount = frame.BucketCount;
        var device = _session.Device;

        graph.ComputePass(
            "cull_prep2",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(state.CullUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(frame.InstanceBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(state.Bases, GraphBufferUsage.Storage),
                    GraphAccess.Read(state.PrevWorlds, GraphBufferUsage.Storage),
                    GraphAccess.Read(midHzb, GraphTextureUsage.Sampled),
                ],
                Writes =
                [
                    GraphAccess.Write(state.Draws, GraphBufferUsage.Storage),
                    GraphAccess.Write(state.CullWork, GraphBufferUsage.Storage),
                    GraphAccess.Write(state.CullDispatch, GraphBufferUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                if (_prep2Pipe.Pipeline is null || instanceCount == 0 || bucketCount == 0) return;
                pass.SetPipeline(_prep2Pipe.Pipeline);
                pass.SetBindGroup(0, r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _stageALayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(state.CullUniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(frame.InstanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(state.Bases)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(state.Draws)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(state.CullWork)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(state.CullDispatch)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(state.PrevWorlds)),
                        GpuBindGroupEntry.FromTextureView(7, r.Texture(midHzb).CreateView()),
                    ],
                })));
                pass.DispatchWorkgroups(1);
            });

        graph.ComputePass(
            "cull_pass2",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(state.CullUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(frame.GeometryBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(frame.InstanceBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(frame.MaterialBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(state.Bases, GraphBufferUsage.Storage),
                    GraphAccess.Read(midHzb, GraphTextureUsage.Sampled),
                    GraphAccess.Read(state.CullDispatch, GraphBufferUsage.Indirect),
                ],
                Writes =
                [
                    GraphAccess.Write(state.Draws, GraphBufferUsage.Storage),
                    GraphAccess.Write(state.Visible, GraphBufferUsage.Storage),
                    GraphAccess.Write(state.CullWork, GraphBufferUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                if (_pass2Pipe.Pipeline is null || instanceCount == 0 || bucketCount == 0) return;
                pass.SetPipeline(_pass2Pipe.Pipeline);
                pass.SetBindGroup(0, r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _pass2Layout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(state.CullUniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(frame.GeometryBuffer)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(frame.InstanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(frame.MaterialBuffer)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(state.Bases)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(state.Draws)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(state.Visible)),
                        GpuBindGroupEntry.FromBuffer(7, r.Buffer(state.CullWork)),
                        GpuBindGroupEntry.FromTextureView(8, r.Texture(midHzb).CreateView()),
                    ],
                })));
                pass.DispatchWorkgroupsIndirect(r.Buffer(state.CullDispatch), 16);
            });
    }

    public void SetupFinalHzb(IGraphBuilder graph, ViewCullState state, GraphTexture sceneDepth)
    {
        graph.ComputePass(
            "hzb_final",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(sceneDepth, GraphTextureUsage.Sampled),
                    GraphAccess.Read(state.CurrentHzb, GraphTextureUsage.Sampled),
                ],
                Writes = [GraphAccess.Write(state.CurrentHzb, GraphTextureUsage.Storage)],
            },
            (pass, r) => _hzbBuilder.Encode(pass, r.Texture(sceneDepth), r.Texture(state.CurrentHzb)));
    }

    public async Task<ClusterStats> ReadStatsAsync(string viewId)
    {
        if (!_workBuffers.TryGetValue(viewId, out var entry) || !entry.Buffer.IsAllocated)
            return new ClusterStats(0, 0, 0, 0, 0, 0, new uint[8]);
        var bytes = await _session.ReadBufferAsync(entry.Buffer.Buffer, 0, StatsWords * 4).ConfigureAwait(false);
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes);
        var lod = new uint[8];
        for (var i = 0; i < 8; i++) lod[i] = u32[6 + i];
        return new ClusterStats(u32[0], u32[1], u32[2], u32[3], u32[4], u32[5], lod);
    }

    public async Task<uint[]> ReadPageFeedbackAsync(string viewId)
    {
        if (!_workBuffers.TryGetValue(viewId, out var entry) || entry.LastFeedbackCount == 0 || !entry.Buffer.IsAllocated)
            return [];
        var bytes = await _session.ReadBufferAsync(
            entry.Buffer.Buffer,
            (ulong)entry.LastFeedbackBase * 4UL,
            (ulong)entry.LastFeedbackCount * 4UL).ConfigureAwait(false);
        return MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
    }

    internal static int ComputeWorkChunkBudget(int instanceCount, int primaryCapacity, int extraCullClusters)
    {
        long maxClusters = Math.Max(64, primaryCapacity);
        long chunkClusters = Math.Max(maxClusters, (long)Math.Max(0, primaryCapacity) + Math.Max(0, extraCullClusters));
        long chunks = Math.Max(0, instanceCount) + (chunkClusters + ChunkSize - 1L) / ChunkSize;
        return (int)Math.Clamp(chunks, 64L, int.MaxValue);
    }

    public Task ReadyAsync() => Task.WhenAll(_hzbBuilder.ReadyAsync(), _session.Pipelines.ReadyAsync());

    public void Dispose()
    {
        _hzbBuilder.Dispose();
        _stageAPipeLayout.Dispose();
        _pass1PipeLayout.Dispose();
        _pass2PipeLayout.Dispose();
        _stageALayout.Dispose();
        _pass1Layout.Dispose();
        _pass2Layout.Dispose();
    }
}
