import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  CachedPipeline,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
  RenderPath,
  ViewFeature,
} from "@icicle-engine/gpu";
import {
  type ClusterStats,
  createClusterCuller,
  type PageFeedbackSink,
  type ViewCullFrame,
  type ViewCullState,
  type VirtualGeometryOptions,
} from "../cull/cluster-cull.ts";
import type { CameraView } from "../extract/camera.ts";
import { imageReads } from "../extract/image-targets.ts";
import {
  type Lighting,
  materialPasses,
  opaqueMaterialPass,
  outlineMaterialPass,
  prepassMaterialPass,
  shadowMaterialPass,
} from "../forward-plus/forward-plus.ts";
import { icicleLibrary, positionOnlyShadingModel } from "../forward-plus/shading-models.ts";
import {
  fitCascade,
  fromAffine,
  frustumPlanes,
  invert,
  multiply,
} from "../forward-plus/view-math.ts";
import { ddgiBindResources, ddgiGraphBinding } from "../gi/ddgi-binding.ts";
import type { DrawBucketSpec, MaterialPass } from "../materials/material-pass.ts";
import { snakeCase } from "../materials/material-schema.ts";
import {
  MaterialTable,
  materialTableLibrary,
  type ShadingBinSpec,
} from "../materials/material-table.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { type GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import { type ViewMode, viewModes } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";
import { barycentricsLibrary } from "./barycentrics.wesl.ts";

export interface VisibilityBufferOptions {
  readonly session: GpuSession;
  readonly models: Iterable<ShadingModel>;
  readonly geometry: GeometryPool;
  readonly instances: InstancePool;
  readonly textures: TextureTable;
  /** Built with `bindGroup: 1`. */
  readonly pages: TexturePages;
  /** Optional shared MaterialTable (e.g. from ForwardPlus so both Render Paths share material slots). */
  readonly materials?: Optional<MaterialTable>;
  readonly views: {
    readonly views: readonly CameraView[];
    readonly targets?: Optional<{ readonly images?: Optional<ReadonlyMap<number, GPUTexture>> }>;
    readonly modes?: Optional<ReadonlyMap<string, ViewMode>>;
  };
  readonly shadowMapSize?: Optional<number>;
  readonly shadowDistance?: Optional<number>;
  readonly virtualGeometry?: Optional<VirtualGeometryOptions>;
  readonly feedbackSink?: Optional<PageFeedbackSink>;
}

export interface VisibilityBufferInstance {
  readonly materials: MaterialTable;
  readonly path: RenderPath;
  readonly features: readonly ViewFeature[];
  lighting: Lighting;
  time: number;
  readClusterStats(viewId: string): Promise<ClusterStats>;
  readPageFeedback(viewId: string): Promise<Uint32Array>;
  ready(): Promise<void>;
}

const vertexStage = 1;
const fragmentStage = 2;
const computeStage = 4;
const offsetAlignment = 256;
const viewWords = 128;
const MAX_SHADING_BINS = 64;

const visDraw = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle::shading::SurfaceInput;
import icicle::frame::set_time;

struct View {
  clip_from_world: mat4x4f,
  view_from_world: mat4x4f,
  light_clip_from_world: mat4x4f,
  camera: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  shadow: vec4f,
  camera_planes: array<vec4f, 6>,
  shadow_planes: array<vec4f, 6>,
  counts: vec4u,
  frame: vec4f,
}

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<storage, read> geometry: array<u32>;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> materials: array<vec4u>;
@group(0) @binding(4) var<storage, read> visible: array<vec2u>;
@if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;

@if(icicle_tier_t0) fn first_visible() -> u32 { return bucket.x; }
@if(!icicle_tier_t0) fn first_visible() -> u32 { return 0u; }

struct Varyings {
  @builtin(position) @invariant clip: vec4f,
  @location(0) world: vec3f,
  @location(1) normal: vec3f,
  @location(2) tangent: vec4f,
  @location(3) uv: vec2f,
  @location(4) color: vec4f,
  @location(5) @interpolate(flat) slot: u32,
  @location(6) @interpolate(flat) material: u32,
  @location(7) uv1: vec2f,
  @location(8) @interpolate(flat) vis_id: u32,
}

fn world_normal(n: vec3f, world: mat3x4f) -> vec3f {
  let r0 = world[0].xyz;
  let r1 = world[1].xyz;
  let r2 = world[2].xyz;
  let cofactor = vec3f(dot(cross(r1, r2), n), dot(cross(r2, r0), n), dot(cross(r0, r1), n));
  return normalize(cofactor) * sign(dot(r0, cross(r1, r2)));
}

fn vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  var out: Varyings;
  let vis_idx = first_visible() + instance_index;
  let entry = visible[vis_idx];
  let c = cluster(&geometry, entry.y);
  let tri = vertex_index / 3u;
  if (tri >= c.triangle_count) { return out; }
  let inst = instances[entry.x];
  let corner = cluster_vertex(&geometry, c, vertex_index);
  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let deformed = vbases.x + corner;
  let unchanged = vbases.y + corner;
  let world = vec4f(position(&geometry, deformed), 1.0) * inst.world;
  out.clip = clip_from_world * vec4f(world, 1.0);
  out.world = world;
  out.normal = world_normal(normal(&geometry, deformed), inst.world);
  let t = tangent(&geometry, deformed);
  out.tangent = vec4f(vec4f(t.xyz, 0.0) * inst.world, t.w);
  out.uv = uv(&geometry, unchanged);
  out.uv1 = uv1(&geometry, unchanged);
  out.color = color(&geometry, unchanged);
  out.slot = entry.x;
  out.material = inst.material;
  out.vis_id = ((vis_idx << 7u) | tri) + 1u;
  return out;
}

fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let v = vbases.x + cluster_vertex(&geometry, cluster(&geometry, entry.y), vertex_index);
  return world_normal(outline_direction(&geometry, v), inst.world);
}

fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  set_time(view.frame.x);
  let n = select(-in.normal, in.normal, front);
  let g = view.frame.z;
  return SurfaceInput(
    in.world,
    n,
    in.tangent,
    in.uv,
    dpdx(in.uv) * g,
    dpdy(in.uv) * g,
    in.uv1,
    dpdx(in.uv1) * g,
    dpdy(in.uv1) * g,
    in.color,
    in.slot,
    front,
  );
}

fn sun_shadow(world: vec3f, n: vec3f) -> f32 {
  let p = view.light_clip_from_world * vec4f(world + n * view.shadow.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(shadow_map, shadow_sampler, at, 0, p.z + view.shadow.y);
}
`;

const visViewMode = /* wgsl */ `
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle::pbr::{Surface, direct, indirect};

${viewModes.map((mode, i) => `const mode_${snakeCase(mode)} = ${i}u;`).join("\n")}
const wireframe_base = vec3f(0.05);

fn neutral_lit(
  input: SurfaceInput,
  v: vec3f,
  sky: vec3f,
  ground: vec3f,
  sun_dir: vec3f,
  sun_col: vec3f,
  shadow_factor: f32,
) -> vec3f {
  let n = normalize(input.normal);
  let s = Surface(vec3f(0.6), 1.0, n, 0.0, 0.8, vec3f(0.0), 1.0);
  set_hemisphere(sky, ground);
  set_gi_context(input.position, n, v);
  let sun = LightSample(normalize(sun_dir), sun_col, shadow_factor, light_directional);
  return indirect(s, v) + direct(s, sun, v);
}
`;

const alphaTest = /* wgsl */ `
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(&materials, material);
  if (model::coverage(params::load(&materials, h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
`;

const visRasterEntry = /* wgsl */ `
import icicle_vis::draw::{view, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) u32 {
  alpha_test(surface_input(in, front), in.material);
  return in.vis_id;
}
`;

const visShadowEntry = /* wgsl */ `
import icicle_vis::draw::{view, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.light_clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) {
  alpha_test(surface_input(in, front), in.material);
}
`;

const visOutlineEntry = /* wgsl */ `
import icicle_vis::draw::{view, materials, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle_vis::view_mode::{mode_unlit, mode_lighting, neutral_lit};
${alphaTest}

fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return model::indirect(s, v) + model::direct(s, sun, v);
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(&materials, header(&materials, out.material).params);
  let input = VertexInput(out.world, normalize(out.normal), out.uv, out.color, out.slot);
  let extent = model::outline_extent(p, input);
  let n = outward(v, i);
  if (extent.space == outline_world) {
    out.world += n * extent.width;
    out.clip = view.clip_from_world * vec4f(out.world, 1.0);
  } else if (extent.space == outline_screen) {
    let aspect = vec2f(view.frame.y, 1.0);
    let toward = (view.clip_from_world * vec4f(n, 0.0)).xy * aspect;
    if (any(toward != vec2f(0.0))) {
      let offset = normalize(toward) / aspect * 2.0 * extent.width * out.clip.w;
      out.clip += vec4f(offset, 0.0, 0.0);
    }
  }
  return out;
}

struct Outline {
  @location(0) color: vec4f,
  @location(1) id: u32,
}

@fragment fn fs(in: Varyings) -> Outline {
  let input = surface_input(in, true);
  alpha_test(input, in.material);
  let s = model::surface(params::load(&materials, header(&materials, in.material).params), input);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.counts.z;
  var color: vec3f;
  if (mode == mode_unlit) {
    color = model::outline_color(s, vec3f(1.0), v).rgb;
  } else if (mode == mode_lighting) {
    color = neutral_lit(input, v, view.sky.rgb, view.ground.rgb, view.sun_direction.xyz, view.sun_color.rgb, sun_shadow(input.position, input.normal));
  } else {
    color = model::outline_color(s, shade(s, input, v), v).rgb;
  }
  return Outline(vec4f(color, 1.0), in.slot + 1u);
}
`;

const classifyTilesShader = /* wgsl */ `
import icicle_instance_pool::Instance;
import icicle_material_table::header;

struct ClassifyUniforms {
  /** x = width, y = height, z = binCount, w = maxTiles. */
  info: vec4u,
  clear_color: vec4f,
}

@group(0) @binding(0) var<uniform> cfg: ClassifyUniforms;
@group(0) @binding(1) var vis_buffer: texture_2d<u32>;
@group(0) @binding(2) var<storage, read> visible: array<vec2u>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> materials: array<vec4u>;
@group(0) @binding(5) var<storage, read_write> tile_lists: array<u32>;
@group(0) @binding(6) var<storage, read_write> resolve_dispatch: array<atomic<u32>>;
@group(0) @binding(7) var scene_color: texture_storage_2d<rgba16float, write>;
@group(0) @binding(8) var scene_normal: texture_storage_2d<rgba16float, write>;
@group(0) @binding(9) var scene_id: texture_storage_2d<r32uint, write>;

var<workgroup> tile_mask: array<atomic<u32>, 2>;

@compute @workgroup_size(64) fn reset_dispatch(@builtin(global_invocation_id) id: vec3u) {
  let b = id.x;
  if (b >= ${MAX_SHADING_BINS}u) { return; }
  atomicStore(&resolve_dispatch[b * 4u], 0u);
  atomicStore(&resolve_dispatch[b * 4u + 1u], 1u);
  atomicStore(&resolve_dispatch[b * 4u + 2u], 1u);
  atomicStore(&resolve_dispatch[b * 4u + 3u], 0u);
}

@compute @workgroup_size(8, 8) fn classify(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(local_invocation_index) lidx: u32,
) {
  if (lidx < 2u) { atomicStore(&tile_mask[lidx], 0u); }
  workgroupBarrier();

  let px = wg.x * 8u + lid.x;
  let py = wg.y * 8u + lid.y;
  if (px < cfg.info.x && py < cfg.info.y) {
    let vis = textureLoad(vis_buffer, vec2u(px, py), 0).r;
    if (vis == 0u) {
      textureStore(scene_color, vec2u(px, py), cfg.clear_color);
      textureStore(scene_normal, vec2u(px, py), vec4f(0.0));
      textureStore(scene_id, vec2u(px, py), vec4u(0u));
    } else {
      let vis_idx = (vis - 1u) >> 7u;
      let slot = visible[vis_idx].x;
      let bin = header(&materials, instances[slot].material).shading_bin;
      if (bin < ${MAX_SHADING_BINS}u) {
        atomicOr(&tile_mask[bin >> 5u], 1u << (bin & 31u));
      }
    }
  }
  workgroupBarrier();

  let bin_limit = min(cfg.info.z, ${MAX_SHADING_BINS}u);
  if (lidx < bin_limit) {
    let bit = (atomicLoad(&tile_mask[lidx >> 5u]) >> (lidx & 31u)) & 1u;
    if (bit != 0u) {
      let at = atomicAdd(&resolve_dispatch[lidx * 4u], 1u);
      if (at < cfg.info.w) {
        tile_lists[lidx * cfg.info.w + at] = wg.x | (wg.y << 16u);
      }
    }
  }
}
`;

const resolveEntry = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_material_table::header;
import icicle_barycentrics::calc_bary_deriv;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, irradiance};
import icicle::frame::set_time;
import icicle_vis::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_lit_wireframe, mode_gi_irradiance, wireframe_base, neutral_lit,
};

struct View {
  clip_from_world: mat4x4f,
  view_from_world: mat4x4f,
  light_clip_from_world: mat4x4f,
  camera: vec4f,
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  shadow: vec4f,
  camera_planes: array<vec4f, 6>,
  shadow_planes: array<vec4f, 6>,
  counts: vec4u,
  frame: vec4f,
}

struct ResolveBin {
  /** x = bin, y = maxTiles, z = width, w = height. */
  info: vec4u,
}

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<uniform> bin_cfg: ResolveBin;
@group(0) @binding(2) var<storage, read> geometry: array<u32>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> materials: array<vec4u>;
@group(0) @binding(5) var<storage, read> visible: array<vec2u>;
@group(0) @binding(6) var<storage, read> tile_lists: array<u32>;
@group(0) @binding(7) var vis_buffer: texture_2d<u32>;
@group(0) @binding(8) var scene_color: texture_storage_2d<rgba16float, write>;
@group(0) @binding(9) var scene_normal: texture_storage_2d<rgba16float, write>;
@group(0) @binding(10) var scene_id: texture_storage_2d<r32uint, write>;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;

fn world_normal(n: vec3f, world: mat3x4f) -> vec3f {
  let r0 = world[0].xyz;
  let r1 = world[1].xyz;
  let r2 = world[2].xyz;
  let cofactor = vec3f(dot(cross(r1, r2), n), dot(cross(r2, r0), n), dot(cross(r0, r1), n));
  return normalize(cofactor) * sign(dot(r0, cross(r1, r2)));
}

fn sun_shadow(world: vec3f, n: vec3f) -> f32 {
  let p = view.light_clip_from_world * vec4f(world + n * view.shadow.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(shadow_map, shadow_sampler, at, 0, p.z + view.shadow.y);
}

fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return model::indirect(s, v) + model::direct(s, sun, v);
}

@compute @workgroup_size(8, 8) fn resolve(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let packed = tile_lists[bin_cfg.info.x * bin_cfg.info.y + wg.x];
  let px = (packed & 0xffffu) * 8u + lid.x;
  let py = (packed >> 16u) * 8u + lid.y;
  if (px >= bin_cfg.info.z || py >= bin_cfg.info.w) { return; }

  let vis = textureLoad(vis_buffer, vec2u(px, py), 0).r;
  if (vis == 0u) { return; }

  let payload = vis - 1u;
  let tri = payload & 0x7fu;
  let vis_idx = payload >> 7u;
  let entry = visible[vis_idx];
  let slot = entry.x;
  let inst = instances[slot];
  let mat_h = header(&materials, inst.material);
  if (mat_h.shading_bin != bin_cfg.info.x) { return; }

  let c = cluster(&geometry, entry.y);
  let k0 = cluster_vertex(&geometry, c, tri * 3u);
  let k1 = cluster_vertex(&geometry, c, tri * 3u + 1u);
  let k2 = cluster_vertex(&geometry, c, tri * 3u + 2u);

  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let d0 = vbases.x + k0;
  let d1 = vbases.x + k1;
  let d2 = vbases.x + k2;
  let s0 = vbases.y + k0;
  let s1 = vbases.y + k1;
  let s2 = vbases.y + k2;

  let pw0 = vec4f(position(&geometry, d0), 1.0) * inst.world;
  let pw1 = vec4f(position(&geometry, d1), 1.0) * inst.world;
  let pw2 = vec4f(position(&geometry, d2), 1.0) * inst.world;
  let pc0 = view.clip_from_world * vec4f(pw0, 1.0);
  let pc1 = view.clip_from_world * vec4f(pw1, 1.0);
  let pc2 = view.clip_from_world * vec4f(pw2, 1.0);

  let vp = vec2f(f32(bin_cfg.info.z), f32(bin_cfg.info.w));
  let ndc = vec2f(((f32(px) + 0.5) / vp.x) * 2.0 - 1.0, 1.0 - ((f32(py) + 0.5) / vp.y) * 2.0);
  let b = calc_bary_deriv(pc0, pc1, pc2, ndc, vp);
  let l = b.lambda;

  let world_pos = pw0 * l.x + pw1 * l.y + pw2 * l.z;
  let n0 = world_normal(normal(&geometry, d0), inst.world);
  let n1 = world_normal(normal(&geometry, d1), inst.world);
  let n2 = world_normal(normal(&geometry, d2), inst.world);
  let n_raw = n0 * l.x + n1 * l.y + n2 * l.z;
  let n = select(-n_raw, n_raw, b.front_facing);

  let t0_raw = tangent(&geometry, d0);
  let t1_raw = tangent(&geometry, d1);
  let t2_raw = tangent(&geometry, d2);
  let t0 = vec4f(vec4f(t0_raw.xyz, 0.0) * inst.world, t0_raw.w);
  let t1 = vec4f(vec4f(t1_raw.xyz, 0.0) * inst.world, t1_raw.w);
  let t2 = vec4f(vec4f(t2_raw.xyz, 0.0) * inst.world, t2_raw.w);
  let tan_interp = t0 * l.x + t1 * l.y + t2 * l.z;

  let grad_scale = view.frame.z;
  let u0 = uv(&geometry, s0);
  let u1 = uv(&geometry, s1);
  let u2 = uv(&geometry, s2);
  let uv0_val = u0 * l.x + u1 * l.y + u2 * l.z;
  let uv0_ddx = (u0 * b.ddx.x + u1 * b.ddx.y + u2 * b.ddx.z) * grad_scale;
  let uv0_ddy = (u0 * b.ddy.x + u1 * b.ddy.y + u2 * b.ddy.z) * grad_scale;

  let u1_0 = uv1(&geometry, s0);
  let u1_1 = uv1(&geometry, s1);
  let u1_2 = uv1(&geometry, s2);
  let uv1_val = u1_0 * l.x + u1_1 * l.y + u1_2 * l.z;
  let uv1_ddx = (u1_0 * b.ddx.x + u1_1 * b.ddx.y + u1_2 * b.ddx.z) * grad_scale;
  let uv1_ddy = (u1_0 * b.ddy.x + u1_1 * b.ddy.y + u1_2 * b.ddy.z) * grad_scale;

  let col0 = color(&geometry, s0);
  let col1 = color(&geometry, s1);
  let col2 = color(&geometry, s2);
  let col_val = col0 * l.x + col1 * l.y + col2 * l.z;

  set_time(view.frame.x);
  let input = SurfaceInput(
    world_pos, n, tan_interp,
    uv0_val, uv0_ddx, uv0_ddy,
    uv1_val, uv1_ddx, uv1_ddy,
    col_val, slot, b.front_facing,
  );

  let view_n = normalize((view.view_from_world * vec4f(input.normal, 0.0)).xyz);
  textureStore(scene_normal, vec2u(px, py), vec4f(view_n, 0.0));
  textureStore(scene_id, vec2u(px, py), vec4u(slot + 1u, 0u, 0u, 0u));

  let s = model::surface(params::load(&materials, mat_h.params), input);
  let v = normalize(view.camera.xyz - world_pos);
  let mode = view.counts.z;
  var rgb: vec3f;
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    rgb = model::resolve(s, model::indirect(s, v), v).rgb;
  } else if (mode == mode_lighting) {
    rgb = neutral_lit(input, v, view.sky.rgb, view.ground.rgb, view.sun_direction.xyz, view.sun_color.rgb, sun_shadow(input.position, input.normal));
  } else if (mode == mode_wireframe) {
    let fw = max(abs(b.ddx) + abs(b.ddy), vec3f(1e-6));
    let d = l / fw;
    let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 0.75 + 0.5);
    rgb = mix(wireframe_base, vec3f(0.8), a);
  } else if (mode == mode_gi_irradiance) {
    let n_unit = normalize(input.normal);
    set_hemisphere(view.sky.rgb, view.ground.rgb);
    set_gi_context(input.position, n_unit, v);
    rgb = irradiance(n_unit);
  } else {
    rgb = model::resolve(s, shade(s, input, v), v).rgb;
    if (mode == mode_lit_wireframe) {
      let fw = max(abs(b.ddx) + abs(b.ddy), vec3f(1e-6));
      let d = l / fw;
      let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 0.75 + 0.5);
      rgb = mix(rgb, vec3f(0.0), 0.6 * a);
    }
  }
  textureStore(scene_color, vec2u(px, py), vec4f(rgb, 1.0));
}
`;

function visLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./draw.wesl": visDraw,
    "./view_mode.wesl": visViewMode,
    "./classify.wesl": classifyTilesShader,
  };
  for (const model of models) {
    const id = snakeCase(model.id);
    const imports = `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n`;
    modules[`./raster/${id}.wesl`] = `${imports}${visRasterEntry}`;
    modules[`./shadow/${id}.wesl`] = `${imports}${visShadowEntry}`;
    modules[`./resolve/${id}.wesl`] = `${imports}${resolveEntry}`;
    if (model.functions.includes("outline_extent") && model.functions.includes("outline_color")) {
      modules[`./outline/${id}.wesl`] = `${imports}${visOutlineEntry}`;
    }
  }
  return { name: "icicle_vis", edition: "2026_pre", modules };
}

function cameraView(views: { readonly views: readonly CameraView[] }, id: string): CameraView {
  const view = views.views.find((v) => v.id === id);
  if (!view) throw new Error(`View "${id}" is not in the extracted View list`);
  return view;
}

/** Hardware Visibility Buffer 3D Render Path: shared GPU cluster culling + two-pass HZB + 8×8 tile shading resolve. */
export const visibilityBufferPath: RenderPath = {
  id: "icicle.visibilityBuffer",
  options: { tonemap: "pbrNeutral" },
  features: [
    "icicle.visCull",
    "icicle.visShadow",
    "icicle.visRaster",
    "icicle.visResolve",
    "icicle.visOutline",
    "icicle.motion_vectors",
    "icicle.upscale",
    "icicle.tonemap",
    "icicle.view_mode",
    "icicle.grid",
    "icicle.highlight",
    "icicle.debug_draw",
  ],
};

/** Creates the Visibility Buffer Render Path (`icicle.visibilityBuffer`). */
export function createVisibilityBuffer(options: VisibilityBufferOptions): VisibilityBufferInstance {
  const { session, geometry, instances, textures, pages, views } = options;
  const { device, tier } = session;
  const shadowMapSize = options.shadowMapSize ?? 2048;
  const shadowDistance = options.shadowDistance ?? 50;

  const models = new Map<string, ShadingModel>();
  for (const model of [positionOnlyShadingModel, ...options.models]) models.set(model.id, model);
  const materials =
    options.materials ??
    new MaterialTable({
      models: models.values(),
      passes: materialPasses,
      textures,
    });

  const libraries = new ShaderLibraries();
  for (const library of [
    icicleLibrary,
    geometryLibrary,
    instancePoolLibrary,
    materialTableLibrary,
    barycentricsLibrary,
    pages.library,
    visLibrary(models.values()),
    ...[...models.values()].flatMap((m) => [m.params, m.shader.library]),
  ]) {
    libraries.register(library);
  }

  const roStorage = (binding: number, visibility: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility,
    buffer: { type: "read-only-storage" },
  });
  const rwStorage = (binding: number, visibility: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility,
    buffer: { type: "storage" },
  });

  const drawLayout = device.createBindGroupLayout({
    label: "icicle.vis.draw",
    entries: [
      { binding: 0, visibility: vertexStage | fragmentStage, buffer: { type: "uniform" } },
      ...[1, 2, 3, 4].map((b) => roStorage(b, vertexStage | fragmentStage)),
      ...(tier === "T0"
        ? [
            {
              binding: 5,
              visibility: vertexStage,
              buffer: { type: "uniform" as const, hasDynamicOffset: true },
            },
          ]
        : []),
    ],
  });
  const shadowLayout = device.createBindGroupLayout({
    label: "icicle.vis.shadow",
    entries: [
      {
        binding: 0,
        visibility: fragmentStage | computeStage,
        texture: { sampleType: "depth", viewDimension: "2d-array" },
      },
      { binding: 1, visibility: fragmentStage | computeStage, sampler: { type: "comparison" } },
    ],
  });
  const classifyLayout = device.createBindGroupLayout({
    label: "icicle.vis.classify",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      { binding: 1, visibility: computeStage, texture: { sampleType: "uint" } },
      roStorage(2, computeStage),
      roStorage(3, computeStage),
      roStorage(4, computeStage),
      rwStorage(5, computeStage),
      rwStorage(6, computeStage),
      {
        binding: 7,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "rgba16float" },
      },
      {
        binding: 8,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "rgba16float" },
      },
      {
        binding: 9,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "r32uint" },
      },
    ],
  });
  const resolveLayout = device.createBindGroupLayout({
    label: "icicle.vis.resolve",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      {
        binding: 1,
        visibility: computeStage,
        buffer: { type: "uniform", hasDynamicOffset: true },
      },
      roStorage(2, computeStage),
      roStorage(3, computeStage),
      roStorage(4, computeStage),
      roStorage(5, computeStage),
      roStorage(6, computeStage),
      { binding: 7, visibility: computeStage, texture: { sampleType: "uint" } },
      {
        binding: 8,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "rgba16float" },
      },
      {
        binding: 9,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "rgba16float" },
      },
      {
        binding: 10,
        visibility: computeStage,
        storageTexture: { access: "write-only", format: "r32uint" },
      },
    ],
  });

  const giRes = ddgiBindResources(session);
  const rasterPipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [drawLayout, pages.layout],
  });
  const outlinePipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [drawLayout, pages.layout, shadowLayout, giRes.layout],
  });
  const classifyPipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [classifyLayout],
  });
  const resolvePipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [resolveLayout, pages.layout, shadowLayout, giRes.layout],
  });
  const shadowSampler = device.createSampler({
    label: "icicle.vis.shadowSampler",
    compare: "greater-equal",
    magFilter: "linear",
    minFilter: "linear",
  });

  const link = (root: string, conditions: Record<string, boolean> = {}) =>
    libraries.link({ root, tier, features: device.features, conditions });

  const resetDispatchPipe = session.pipelines.compute(`icicle.vis.resetDispatch/${tier}`, {
    shader: () => link("icicle_vis::classify"),
    descriptor: {
      label: "icicle.vis.resetDispatch",
      layout: classifyPipeLayout,
      compute: { entryPoint: "reset_dispatch" },
    },
  });
  const classifyPipe = session.pipelines.compute(`icicle.vis.classify/${tier}`, {
    shader: () => link("icicle_vis::classify"),
    descriptor: {
      label: "icicle.vis.classify",
      layout: classifyPipeLayout,
      compute: { entryPoint: "classify" },
    },
  });

  const culler = createClusterCuller({
    session,
    geometry,
    instances,
    materials,
    passes: {
      passCount: materialPasses.length,
      primaryPass: materialPasses.indexOf(prepassMaterialPass),
      shadowPass: materialPasses.indexOf(shadowMaterialPass),
      secondaryPassMask: 0,
      outlinePass: materialPasses.indexOf(outlineMaterialPass),
    },
    virtualGeometry: options.virtualGeometry,
    feedbackSink: options.feedbackSink,
  });
  const cullStates = new Map<
    string,
    { readonly frame: ViewCullFrame; readonly state: ViewCullState }
  >();

  const renderPipelines = new Map<string, CachedPipeline<GPURenderPipeline>>();
  function rasterPipelineOf(spec: DrawBucketSpec): Optional<CachedPipeline<GPURenderPipeline>> {
    const isRaster = spec.passId === prepassMaterialPass.id;
    const isShadow = spec.passId === shadowMaterialPass.id;
    const isOutline = spec.passId === outlineMaterialPass.id;
    if (!isRaster && !isShadow && !isOutline) return undefined;
    let cached = renderPipelines.get(spec.key);
    if (cached) return cached;
    const model = models.get(spec.modelId) as ShadingModel;
    const conditions: Record<string, boolean> = { icicle_alpha_mask: spec.alphaMode === "mask" };
    for (const name of model.switches) {
      conditions[`${snakeCase(model.id)}_${snakeCase(name)}`] = spec.switches.includes(name);
    }
    const kind = isRaster ? "raster" : isShadow ? "shadow" : "outline";
    const root = `icicle_vis::${kind}::${snakeCase(model.id)}`;
    const targets: GPUColorTargetState[] = isRaster
      ? [{ format: "r32uint" }]
      : isOutline
        ? [{ format: "rgba16float" }, { format: "r32uint" }]
        : [];
    cached = session.pipelines.render(`vis/${spec.key}/${tier}`, {
      shader: () => link(root, conditions),
      descriptor: {
        label: `vis/${spec.key}`,
        layout: isOutline ? outlinePipeLayout : rasterPipeLayout,
        vertex: { entryPoint: "vs" },
        fragment: { entryPoint: "fs", targets },
        primitive: {
          cullMode: isOutline ? "front" : spec.doubleSided ? "none" : "back",
        },
        depthStencil: {
          format: "depth32float",
          depthWriteEnabled: true,
          depthCompare: isOutline ? "greater-equal" : "greater",
        },
      },
    });
    renderPipelines.set(spec.key, cached);
    return cached;
  }

  const resolvePipelines = new Map<string, CachedPipeline<GPUComputePipeline>>();
  function resolvePipelineOf(bin: ShadingBinSpec): CachedPipeline<GPUComputePipeline> {
    let cached = resolvePipelines.get(bin.key);
    if (cached) return cached;
    const model = models.get(bin.modelId) as ShadingModel;
    const conditions: Record<string, boolean> = {};
    for (const name of model.switches) {
      conditions[`${snakeCase(model.id)}_${snakeCase(name)}`] = bin.switches.includes(name);
    }
    cached = session.pipelines.compute(`icicle.vis.resolve/${bin.key}/${tier}`, {
      shader: () => link(`icicle_vis::resolve::${snakeCase(model.id)}`, conditions),
      descriptor: {
        label: `icicle.vis.resolve/${bin.key}`,
        layout: resolvePipeLayout,
        compute: { entryPoint: "resolve" },
      },
    });
    resolvePipelines.set(bin.key, cached);
    return cached;
  }

  const viewBuffers = new Map<string, GPUBuffer>();
  const classifyBuffers = new Map<string, GPUBuffer>();
  const binUniformBuffers = new Map<string, { buffer: GPUBuffer; key: string }>();

  let bases: Optional<GPUBuffer>;
  let drawOrder: number[] = [];
  let cachedBucketCount = -1;
  let cachedCapacities: number[] = [];
  let cachedInstancesVersion = -1;
  let cachedMaterialsVersion = -1;
  let cachedBasesTotal = 0;
  let basesDirty = true;

  const viewSizeOf = (view: CameraView): [number, number] =>
    view.renderSize
      ? [view.renderSize[0], view.renderSize[1]]
      : [view.viewport[2], view.viewport[3]];

  function viewMatrices(view: CameraView) {
    const viewFromWorld = invert(fromAffine(view.transform));
    const unjitteredClipFromWorld = multiply(view.projection, viewFromWorld);
    const clipFromWorld = view.jitteredProjection
      ? multiply(view.jitteredProjection, viewFromWorld)
      : unjitteredClipFromWorld;
    const cascade = fitCascade(unjitteredClipFromWorld, instance.lighting.sunDirection, {
      distance: shadowDistance,
      casters: shadowDistance,
      size: shadowMapSize,
    });
    return { viewFromWorld, clipFromWorld, unjitteredClipFromWorld, cascade };
  }

  function writeView(view: CameraView, buckets: number): GPUBuffer {
    let buffer = viewBuffers.get(view.id);
    if (!buffer) {
      buffer = session.createBuffer({
        label: `icicle.vis.view.${view.id}`,
        size: 4 * viewWords,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
      });
      viewBuffers.set(view.id, buffer);
    }
    const { viewFromWorld, clipFromWorld, unjitteredClipFromWorld, cascade } = viewMatrices(view);
    const { sunDirection, sunColor, sky, ground } = instance.lighting;
    const words = new Float32Array(viewWords);
    const t = view.transform;
    words.set([...clipFromWorld, ...viewFromWorld, ...cascade.clipFromWorld]);
    words.set([t[3], t[7], t[11], 1] as number[], 48);
    words.set([...sunDirection, 0, ...sunColor, 0, ...sky, 0, ...ground, 0], 52);
    words.set([1.5 * cascade.texel, cascade.texel * cascade.depthPerMeter, 0, 0], 68);
    words.set(
      [...frustumPlanes(unjitteredClipFromWorld), ...frustumPlanes(cascade.clipFromWorld)],
      72,
    );
    const mode = viewModes.indexOf(views.modes?.get(view.id) ?? "lit");
    new Uint32Array(words.buffer).set([instances.length, buckets, mode, 0], 120);
    words[124] = instance.time;
    words[125] = view.viewport[2] / view.viewport[3];
    words[126] = view.upscaling ? view.upscaling.renderScale : 1;
    device.queue.writeBuffer(buffer, 0, words);
    return buffer;
  }

  function capacities(): readonly number[] {
    const iv = instances.clustersVersion;
    const mv = materials.bucketsVersion;
    if (iv === cachedInstancesVersion && mv === cachedMaterialsVersion) {
      return cachedCapacities;
    }
    const bucketCount = materials.drawBuckets.length;
    const passCount = materialPasses.length;
    const room = new Array<number>(bucketCount).fill(0);
    instances.forEachMaterialClusters((slot, clusters) => {
      for (let pass = 0; pass < passCount; pass++) {
        const b = materials.drawBucketOf(slot, pass);
        if (b !== undefined) room[b] = (room[b] ?? 0) + clusters;
      }
    });
    cachedCapacities = room;
    cachedInstancesVersion = iv;
    cachedMaterialsVersion = mv;
    basesDirty = true;
    return room;
  }

  function writeBases(room: readonly number[]): [GPUBuffer, number] {
    if (bases && !basesDirty) return [bases, cachedBasesTotal];
    const bucketCount = room.length;
    const size = offsetAlignment * Math.max(2, bucketCount * 2);
    if (!bases || bases.size < size) {
      bases?.destroy();
      bases = session.createBuffer({
        label: "icicle.vis.bases",
        size,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
      });
    }
    const words = new Uint32Array(size / 4);
    let total = 0;
    const specs = materials.drawBucketSpecs;
    room.forEach((capacity, b) => {
      words[(offsetAlignment / 4) * b] = total;
      total += capacity;
    });
    room.forEach((capacity, b) => {
      words[(offsetAlignment / 4) * (bucketCount + b)] = total;
      if (specs[b]?.passId === prepassMaterialPass.id) total += capacity;
    });
    drawOrder.forEach((b, slot) => {
      words[(offsetAlignment / 4) * b + 1] = slot;
      words[(offsetAlignment / 4) * (bucketCount + b) + 1] = bucketCount + slot;
    });
    device.queue.writeBuffer(bases, 0, words);
    cachedBasesTotal = total;
    basesDirty = false;
    return [bases, total];
  }

  function sampledImages(id: string, pass: MaterialPass): number[] {
    if (materials.images.size === 0) return [];
    const index = materialPasses.indexOf(pass);
    const sampling = new Map(
      [...materials.images].filter(([slot]) => {
        const spec = materials.drawBucketSpecs[materials.drawBucketOf(slot, index) ?? -1];
        return spec !== undefined && !spec.positionOnly;
      }),
    );
    if (sampling.size === 0) return [];
    const { clipFromWorld, cascade } = viewMatrices(cameraView(views, id));
    const planes = frustumPlanes(
      pass === shadowMaterialPass ? cascade.clipFromWorld : clipFromWorld,
    );
    const slots = instances.materialsInside(planes, sampling);
    return [...slots].flatMap((slot) => sampling.get(slot) ?? []);
  }

  function drawing(graph: GraphBuilder, id: string, pass: MaterialPass, pass2 = false) {
    const buffers = [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.materials",
      "icicle.visibleClusters",
    ].map((name) => graph.published(name) as GraphBuffer);
    const draws = graph.published("icicle.drawBuckets") as GraphBuffer;
    const table = graph.published("icicle.texturePages") as GraphBuffer;
    const offsets =
      tier === "T0" && bases
        ? graph.importBuffer(`vis.${pass.id}${pass2 ? ".p2" : ""}.bases`, bases)
        : undefined;
    const reads = [
      [buffers[0], "uniform"],
      ...buffers.slice(1).map((b) => [b, "storage"]),
      [draws, "indirect"],
      [table, "storage"],
      ...(offsets ? [[offsets, "uniform"]] : []),
      ...imageReads(graph, id, sampledImages(id, pass), views, (ref) => textures.handleOf(ref)),
    ] as Access[];
    const encode = (encoder: GPURenderPassEncoder, r: PassResources): void => {
      const group = device.createBindGroup({
        layout: drawLayout,
        entries: [
          ...buffers.map((handle, binding) => ({
            binding,
            resource: { buffer: r.buffer(handle) },
          })),
          ...(offsets ? [{ binding: 5, resource: { buffer: r.buffer(offsets), size: 16 } }] : []),
        ],
      });
      encoder.setBindGroup(1, pages.bindGroup(r.buffer(table)));
      const specs = drawOrder.map((b) => materials.drawBucketSpecs[b] as DrawBucketSpec);
      const bucketCount = specs.length;
      const ready = specs.map((spec) =>
        spec.passId === pass.id ? rasterPipelineOf(spec)?.pipeline : undefined,
      );
      const args = r.buffer(draws);
      for (let slot = 0; slot < bucketCount; ) {
        const current = ready[slot];
        if (!current) {
          slot++;
          continue;
        }
        let count = 1;
        while (tier === "T2" && ready[slot + count] === current) count++;
        for (const spec of specs.slice(slot, slot + count)) r.drawBucket(spec.key);
        encoder.setPipeline(current);
        const bucketIdx = (pass2 ? bucketCount : 0) + (drawOrder[slot] as number);
        const base = offsetAlignment * bucketIdx;
        encoder.setBindGroup(0, group, offsets ? [base] : []);
        const drawSlot = pass2 ? bucketCount + slot : slot;
        session.multiDrawIndirect(encoder, args, 16 * drawSlot, count);
        slot += count;
      }
    };
    return { reads, encode };
  }

  const sunShadowGroup = (r: PassResources, map: GraphTexture): GPUBindGroup =>
    device.createBindGroup({
      layout: shadowLayout,
      entries: [
        { binding: 0, resource: r.texture(map).createView({ dimension: "2d-array" }) },
        { binding: 1, resource: shadowSampler },
      ],
    });

  const ddgiBinding = (graph: GraphBuilder) =>
    ddgiGraphBinding(graph, device, giRes, "icicle.vis.ddgi");

  const visCullFeature: ViewFeature = {
    id: "icicle.visCull",
    publishes: [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.prevWorlds",
      "icicle.materials",
      "icicle.texturePages",
      "icicle.drawBuckets",
      "icicle.visibleClusters",
    ],
    setup(graph, context) {
      const view = cameraView(views, context.id);
      const specs = materials.drawBucketSpecs;
      const buckets = specs.length;
      if (buckets !== cachedBucketCount) {
        drawOrder = [
          ...Map.groupBy(specs.keys(), (b) =>
            rasterPipelineOf(specs[b] as DrawBucketSpec),
          ).values(),
        ].flat();
        cachedBucketCount = buckets;
        basesDirty = true;
      }
      // Request resolve compute pipelines eagerly for every active Shading Bin.
      for (const bin of materials.shadingBins) resolvePipelineOf(bin);

      const [baseBuffer, total] = writeBases(capacities());
      const { viewFromWorld, unjitteredClipFromWorld, cascade } = viewMatrices(view);
      const uniforms = graph.importBuffer("icicle.view", writeView(view, buckets));
      const geometryBuffer = graph.importBuffer("icicle.geometryPool", geometry.buffer);
      const instanceBuffer = graph.importBuffer("icicle.instancePool", instances.upload(session));
      const materialBuffer = graph.importBuffer("icicle.materials", materials.upload(session));
      const t = view.transform;
      const [renderW, renderH] = viewSizeOf(view);
      const cullFrame: ViewCullFrame = {
        viewId: view.id,
        width: renderW,
        height: renderH,
        viewFromWorld,
        projection: view.projection,
        cameraPos: [t[3] as number, t[7] as number, t[11] as number],
        cameraPlanes: frustumPlanes(unjitteredClipFromWorld),
        shadowPlanes: frustumPlanes(cascade.clipFromWorld),
        shadowTexel: cascade.texel,
        sunDirection: instance.lighting.sunDirection,
        bucketCount: buckets,
        totalCapacity: total,
        basesBuffer: baseBuffer,
        instanceBuffer,
        materialBuffer,
        geometryBuffer,
      };
      const cullState = culler.setupPass1(graph, cullFrame);
      cullStates.set(view.id, { frame: cullFrame, state: cullState });

      graph.publish("icicle.view", uniforms);
      graph.publish("icicle.geometryPool", geometryBuffer);
      graph.publish("icicle.instancePool", instanceBuffer);
      graph.publish("icicle.prevWorlds", cullState.prevWorlds);
      graph.publish("icicle.materials", materialBuffer);
      graph.publish(
        "icicle.texturePages",
        graph.importBuffer("icicle.texturePages", textures.upload(session)),
      );
      graph.publish("icicle.drawBuckets", cullState.draws);
      graph.publish("icicle.visibleClusters", cullState.visible);
    },
  };

  const visShadowFeature: ViewFeature = {
    id: "icicle.visShadow",
    after: ["icicle.visCull"],
    publishes: ["icicle.shadowMap", "icicle.shadowCascades"],
    setup(graph, context) {
      const map = graph.createTexture("icicle.shadowMap", {
        format: "depth32float",
        size: [shadowMapSize, shadowMapSize],
        clear: 0,
      });
      const { reads, encode } = drawing(graph, context.id, shadowMaterialPass);
      graph.rasterPass("visShadow", { depth: map, reads }, encode);
      graph.publish("icicle.shadowMap", map);
      graph.publish("icicle.shadowCascades", graph.published("icicle.view"));
    },
  };

  const visRasterFeature: ViewFeature = {
    id: "icicle.visRaster",
    after: ["icicle.visShadow"],
    publishes: ["icicle.visBuffer", "icicle.sceneDepth", "icicle.hzb"],
    setup(graph, context) {
      const view = cameraView(views, context.id);
      const size = viewSizeOf(view);
      const depth = graph.createTexture("icicle.sceneDepth", {
        format: "depth32float",
        size,
        clear: 0,
      });
      const visBuffer = graph.createTexture("icicle.visBuffer", {
        format: "r32uint",
        size,
        clear: [0, 0, 0, 0],
      });
      const pass1 = drawing(graph, context.id, prepassMaterialPass, false);
      graph.rasterPass(
        "visRaster",
        { color: [visBuffer], depth, reads: pass1.reads },
        pass1.encode,
      );

      const entry = cullStates.get(context.id);
      if (entry) {
        culler.setupMidHzbAndPass2(graph, entry.frame, entry.state, depth);
        const pass2 = drawing(graph, context.id, prepassMaterialPass, true);
        graph.rasterPass(
          "visRaster_pass2",
          { color: [visBuffer], depth, reads: pass2.reads },
          pass2.encode,
        );
        culler.setupFinalHzb(graph, entry.state, depth);
        graph.publish("icicle.hzb", entry.state.currentHzb);
      }

      graph.publish("icicle.visBuffer", visBuffer);
      graph.publish("icicle.sceneDepth", depth);
    },
  };

  const visResolveFeature: ViewFeature = {
    id: "icicle.visResolve",
    after: ["icicle.visRaster"],
    before: ["icicle.visOutline", "icicle.tonemap"],
    publishes: ["icicle.sceneColor", "icicle.sceneNormal", "icicle.sceneId"],
    setup(graph, context) {
      const view = cameraView(views, context.id);
      const [width, height] = viewSizeOf(view);
      const size: [number, number] = [width, height];
      const tilesX = Math.ceil(width / 8);
      const tilesY = Math.ceil(height / 8);
      const maxTiles = Math.max(1, tilesX * tilesY);
      const bins = materials.shadingBins;
      const binCount = Math.min(bins.length, MAX_SHADING_BINS);

      const sceneColor = graph.createTexture("icicle.sceneColor", { format: "rgba16float", size });
      const sceneNormal = graph.createTexture("icicle.sceneNormal", {
        format: "rgba16float",
        size,
      });
      const sceneId = graph.createTexture("icicle.sceneId", { format: "r32uint", size });

      const visBuffer = graph.published("icicle.visBuffer") as GraphTexture;
      const shadowMap = graph.published("icicle.shadowMap") as GraphTexture;
      const viewUniforms = graph.published("icicle.view") as GraphBuffer;
      const geometryBuffer = graph.published("icicle.geometryPool") as GraphBuffer;
      const instanceBuffer = graph.published("icicle.instancePool") as GraphBuffer;
      const materialBuffer = graph.published("icicle.materials") as GraphBuffer;
      const visibleBuffer = graph.published("icicle.visibleClusters") as GraphBuffer;
      const tableBuffer = graph.published("icicle.texturePages") as GraphBuffer;

      let classifyBuf = classifyBuffers.get(view.id);
      if (!classifyBuf) {
        classifyBuf = session.createBuffer({
          label: `icicle.vis.classify.${view.id}`,
          size: 32,
          usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
        });
        classifyBuffers.set(view.id, classifyBuf);
      }
      const classifyWords = new ArrayBuffer(32);
      new Uint32Array(classifyWords, 0, 4).set([width, height, binCount, maxTiles]);
      const cc = view.clearColor ?? [0, 0, 0, 0];
      new Float32Array(classifyWords, 16, 4).set(cc);
      device.queue.writeBuffer(classifyBuf, 0, classifyWords);

      const nextBinKey = `${binCount}:${maxTiles}:${width}:${height}`;
      const binBufSize = offsetAlignment * Math.max(1, binCount);
      let binEntry = binUniformBuffers.get(view.id);
      if (!binEntry || binEntry.buffer.size < binBufSize || binEntry.key !== nextBinKey) {
        let buffer = binEntry?.buffer;
        if (!buffer || buffer.size < binBufSize) {
          buffer?.destroy();
          buffer = session.createBuffer({
            label: `icicle.vis.resolveBins.${view.id}`,
            size: binBufSize,
            usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
          });
        }
        const binData = new Uint32Array(binBufSize / 4);
        for (let b = 0; b < Math.max(1, binCount); b++) {
          const o = (offsetAlignment / 4) * b;
          binData[o] = b;
          binData[o + 1] = maxTiles;
          binData[o + 2] = width;
          binData[o + 3] = height;
        }
        device.queue.writeBuffer(buffer, 0, binData);
        binEntry = { buffer, key: nextBinKey };
        binUniformBuffers.set(view.id, binEntry);
      }

      const classifyUniforms = graph.importBuffer("icicle.visClassifyUniforms", classifyBuf);
      const binUniforms = graph.importBuffer("icicle.visResolveBins", binEntry.buffer);
      const tileLists = graph.createBuffer("icicle.visTileLists", {
        size: Math.max(16, 4 * maxTiles * Math.max(1, binCount)),
      });
      const resolveDispatch = graph.createBuffer("icicle.visResolveDispatch", {
        size: 16 * MAX_SHADING_BINS,
      });

      const resolveImageReads = imageReads(
        graph,
        context.id,
        sampledImages(context.id, opaqueMaterialPass),
        views,
        (ref) => textures.handleOf(ref),
      );

      graph.computePass(
        "visClassify",
        {
          reads: [
            [classifyUniforms, "uniform"],
            [visBuffer, "sampled"],
            [visibleBuffer, "storage"],
            [instanceBuffer, "storage"],
            [materialBuffer, "storage"],
          ],
          writes: [
            [tileLists, "storage"],
            [resolveDispatch, "storage"],
            [sceneColor, "storage"],
            [sceneNormal, "storage"],
            [sceneId, "storage"],
          ],
        },
        (pass, r) => {
          if (!resetDispatchPipe.pipeline || !classifyPipe.pipeline) return;
          const classifyGroup = device.createBindGroup({
            layout: classifyLayout,
            entries: [
              { binding: 0, resource: { buffer: r.buffer(classifyUniforms) } },
              { binding: 1, resource: r.texture(visBuffer).createView() },
              { binding: 2, resource: { buffer: r.buffer(visibleBuffer) } },
              { binding: 3, resource: { buffer: r.buffer(instanceBuffer) } },
              { binding: 4, resource: { buffer: r.buffer(materialBuffer) } },
              { binding: 5, resource: { buffer: r.buffer(tileLists) } },
              { binding: 6, resource: { buffer: r.buffer(resolveDispatch) } },
              { binding: 7, resource: r.texture(sceneColor).createView() },
              { binding: 8, resource: r.texture(sceneNormal).createView() },
              { binding: 9, resource: r.texture(sceneId).createView() },
            ],
          });
          pass.setBindGroup(0, classifyGroup);
          pass.setPipeline(resetDispatchPipe.pipeline);
          pass.dispatchWorkgroups(1);

          pass.setPipeline(classifyPipe.pipeline);
          pass.dispatchWorkgroups(tilesX, tilesY);
        },
      );

      const gi = ddgiBinding(graph);
      graph.computePass(
        "visResolve",
        {
          reads: [
            [viewUniforms, "uniform"],
            [binUniforms, "uniform"],
            [visBuffer, "sampled"],
            [shadowMap, "sampled"],
            [geometryBuffer, "storage"],
            [instanceBuffer, "storage"],
            [materialBuffer, "storage"],
            [visibleBuffer, "storage"],
            [tileLists, "storage"],
            [tableBuffer, "storage"],
            [resolveDispatch, "indirect"],
            ...resolveImageReads,
            ...gi.reads,
          ],
          writes: [
            [sceneColor, "storage"],
            [sceneNormal, "storage"],
            [sceneId, "storage"],
          ],
        },
        (pass, r) => {
          if (binCount === 0) return;
          const resolveGroup = device.createBindGroup({
            layout: resolveLayout,
            entries: [
              { binding: 0, resource: { buffer: r.buffer(viewUniforms) } },
              { binding: 1, resource: { buffer: r.buffer(binUniforms), size: 16 } },
              { binding: 2, resource: { buffer: r.buffer(geometryBuffer) } },
              { binding: 3, resource: { buffer: r.buffer(instanceBuffer) } },
              { binding: 4, resource: { buffer: r.buffer(materialBuffer) } },
              { binding: 5, resource: { buffer: r.buffer(visibleBuffer) } },
              { binding: 6, resource: { buffer: r.buffer(tileLists) } },
              { binding: 7, resource: r.texture(visBuffer).createView() },
              { binding: 8, resource: r.texture(sceneColor).createView() },
              { binding: 9, resource: r.texture(sceneNormal).createView() },
              { binding: 10, resource: r.texture(sceneId).createView() },
            ],
          });
          pass.setBindGroup(1, pages.bindGroup(r.buffer(tableBuffer)));
          pass.setBindGroup(2, sunShadowGroup(r, shadowMap));
          pass.setBindGroup(3, gi.bindGroup(r));
          const dispatchBuf = r.buffer(resolveDispatch);
          for (let b = 0; b < binCount; b++) {
            const pipe = resolvePipelineOf(bins[b] as ShadingBinSpec).pipeline;
            if (!pipe) continue;
            pass.setPipeline(pipe);
            pass.setBindGroup(0, resolveGroup, [b * offsetAlignment]);
            pass.dispatchWorkgroupsIndirect(dispatchBuf, b * 16);
          }
        },
      );

      graph.publish("icicle.sceneColor", sceneColor);
      graph.publish("icicle.sceneNormal", sceneNormal);
      graph.publish("icicle.sceneId", sceneId);
    },
  };

  const visOutlineFeature: ViewFeature = {
    id: "icicle.visOutline",
    after: ["icicle.visResolve"],
    before: ["icicle.tonemap"],
    setup(graph, context) {
      if ((views.modes?.get(context.id) ?? "lit") === "wireframe") return;
      const color = graph.published("icicle.sceneColor") as GraphTexture;
      const id = graph.published("icicle.sceneId") as GraphTexture;
      const depth = graph.published("icicle.sceneDepth") as GraphTexture;
      const map = graph.published("icicle.shadowMap") as GraphTexture;
      const gi = ddgiBinding(graph);
      const { reads, encode } = drawing(graph, context.id, outlineMaterialPass);
      graph.rasterPass(
        "visOutline",
        { color: [color, id], depth, reads: [...reads, [map, "sampled"], ...gi.reads] },
        (encoder, r) => {
          encoder.setBindGroup(2, sunShadowGroup(r, map));
          encoder.setBindGroup(3, gi.bindGroup(r));
          encode(encoder, r);
        },
      );
    },
  };

  const instance: VisibilityBufferInstance = {
    materials,
    path: visibilityBufferPath,
    features: [
      visCullFeature,
      visShadowFeature,
      visRasterFeature,
      visResolveFeature,
      visOutlineFeature,
    ],
    lighting: {
      sunDirection: [0.4, 1, 0.3],
      sunColor: [3, 3, 3],
      sky: [0.3, 0.35, 0.4],
      ground: [0.1, 0.08, 0.06],
    },
    time: 0,
    readClusterStats: (viewId) => culler.readStats(viewId),
    readPageFeedback: (viewId) => culler.readPageFeedback(viewId),
    async ready() {
      for (const spec of materials.drawBucketSpecs) rasterPipelineOf(spec);
      for (const bin of materials.shadingBins) resolvePipelineOf(bin);
      await culler.ready();
    },
  };
  return instance;
}
