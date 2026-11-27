import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  CachedPipeline,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
  PipelineStatus,
  RenderPath,
  ShaderDiagnostic,
  ViewFeature,
} from "@icicle-engine/gpu";
import type { CameraView } from "../extract/camera.ts";
import { imageReads } from "../extract/image-targets.ts";
import type { MaterialPass } from "../materials/material-pass.ts";
import { snakeCase } from "../materials/material-schema.ts";
import { MaterialTable, materialTableLibrary } from "../materials/material-table.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { type GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import { type ViewMode, viewModes } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import { samplerKinds, type TextureTable } from "../textures/texture-table.ts";
import { icicleLibrary, positionOnlyShadingModel } from "./shading-models.ts";
import { fitCascade, fromAffine, frustumPlanes, invert, multiply } from "./view-math.ts";

/** Writes depth, view-space normal and Instance Pool slot + 1 for every opaque Cluster in view. */
export const prepassMaterialPass: MaterialPass = { id: "icicle.prepass", positionOnly: true };
/** Writes the sun's shadow cascade. */
export const shadowMaterialPass: MaterialPass = { id: "icicle.shadow", positionOnly: true };
/** Shades with one directional light and hemisphere ambient where the prepass depth is equal. */
export const opaqueMaterialPass: MaterialPass = { id: "icicle.opaque" };
/**
 * Draws a Hull Outline after opaque: back faces pushed out by the Shading Model's `outline_extent`,
 * colored by its `outline_color`, into scene color, depth and id.
 */
export const outlineMaterialPass: MaterialPass = {
  id: "icicle.outline",
  requires: ["outline_extent", "outline_color"],
};

/** The forward+ Material Passes, in the order a Material Table header lists them. */
export const materialPasses: readonly MaterialPass[] = [
  prepassMaterialPass,
  shadowMaterialPass,
  opaqueMaterialPass,
  outlineMaterialPass,
];

type Rgb = readonly [number, number, number];

/** The skeleton's light: one sun and a sky/ground hemisphere. */
export interface Lighting {
  /** Toward the sun; normalized when used. */
  readonly sunDirection: Rgb;
  /** Linear RGB, intensity included. */
  readonly sunColor: Rgb;
  /** Linear RGB light arriving from straight up. */
  readonly sky: Rgb;
  /** Linear RGB light arriving from straight down. */
  readonly ground: Rgb;
}

export interface ForwardPlusOptions {
  readonly session: GpuSession;
  /** The Shading Models Materials may use; `icicle.positionOnly` is always added. */
  readonly models: Iterable<ShadingModel>;
  readonly geometry: GeometryPool;
  readonly instances: InstancePool;
  readonly textures: TextureTable;
  /** Built with `bindGroup: 1`. */
  readonly pages: TexturePages;
  /** The frame's Views, each feature finding its View here by id, the images they render to, and their View Modes. */
  readonly views: {
    readonly views: readonly CameraView[];
    readonly targets?: { readonly images?: ReadonlyMap<number, GPUTexture> };
    readonly modes?: Optional<ReadonlyMap<string, ViewMode>>;
  };
  /** Edge of the square shadow map, in texels; 2048 by default. */
  readonly shadowMapSize?: number;
  /** How far from the camera the shadow cascade reaches, in meters; 50 by default. */
  readonly shadowDistance?: number;
}

/** A Draw Bucket and the state of its pipeline. */
export interface DrawBucketState {
  readonly drawBucket: string;
  readonly status: PipelineStatus;
  readonly diagnostics: readonly ShaderDiagnostic[];
  /** Visible Clusters it has room for in a View: every Cluster of the instances whose Material falls into it. */
  readonly capacity: number;
}

export interface ForwardPlus {
  /** The Material Table the path draws; its headers list each Material's prepass, shadow, opaque and outline Draw Bucket. */
  readonly materials: MaterialTable;
  /** `icicle.forwardPlus`: cull, shadow, prepass, opaque, wireframe, outline, then the shared `icicle.tonemap`, `icicle.view_mode`, `icicle.grid`, `icicle.highlight` and `icicle.debug_draw`. */
  readonly path: RenderPath;
  /** Every feature of the path except `icicle.tonemap` and `icicle.debug_draw`, which Render Paths share. */
  readonly features: readonly ViewFeature[];
  lighting: Lighting;
  /** Seconds summed over every Step's dt, i.e. `icicle.Time`'s `elapsed`; what `icicle::frame::time()` returns. */
  time: number;
  /** Every Draw Bucket the Material Table knows, requesting the pipelines not yet requested. */
  drawBuckets(): DrawBucketState[];
  /** Resolves once every Draw Bucket's pipeline has settled. */
  ready(): Promise<void>;
}

const vertexStage = 1;
const fragmentStage = 2;
const computeStage = 4;
// Unrolls to a triangle list of 128 triangles, the most a Cluster has.
const verticesPerCluster = 384;
// The fixed part of a Draw Bucket's dynamic offset at T0.
const offsetAlignment = 256;
const viewWords = 128;

const draw = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle::shading::SurfaceInput;
import icicle::frame::set_time;

struct View {
  clip_from_world: mat4x4f,
  view_from_world: mat4x4f,
  light_clip_from_world: mat4x4f,
  camera: vec4f,
  /** Toward the sun. */
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
  /** x: normal offset in meters, y: depth bias. */
  shadow: vec4f,
  camera_planes: array<vec4f, 6>,
  shadow_planes: array<vec4f, 6>,
  /** x: Instance Pool slots, y: Draw Buckets, z: View Mode. */
  counts: vec4u,
  /** x: icicle::frame::time, y: viewport width over height. */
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

// T0 has no firstInstance, so the Draw Bucket's first visible Cluster comes by dynamic offset.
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
}

/**
 * A local normal in world space, unit length: through the inverse transpose of the world matrix,
 * so it stays perpendicular to the surface under non-uniform scale.
 */
fn world_normal(n: vec3f, world: mat3x4f) -> vec3f {
  // world[k].xyz is row k of the linear part; the cofactor rows are the crosses of the other two.
  let r0 = world[0].xyz;
  let r1 = world[1].xyz;
  let r2 = world[2].xyz;
  let cofactor = vec3f(dot(cross(r1, r2), n), dot(cross(r2, r0), n), dot(cross(r0, r1), n));
  // The cofactor matrix is the inverse transpose times the determinant, whose sign a mirror flips.
  return normalize(cofactor) * sign(dot(r0, cross(r1, r2)));
}

/** Corner \`vertex_index\` of visible Cluster \`instance_index\`; corners past its triangles collapse. */
fn vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  var out: Varyings;
  let entry = visible[first_visible() + instance_index];
  let c = cluster(&geometry, entry.y);
  if (vertex_index / 3u >= c.triangle_count) { return out; }
  let inst = instances[entry.x];
  let corner = cluster_vertex(&geometry, c, vertex_index);
  let deformed = inst.deform_vertex_base + corner;
  let unchanged = inst.static_vertex_base + corner;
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
  return out;
}

/** The world-space unit direction a Hull Outline pushes corner \`vertex_index\` of visible Cluster \`instance_index\` out along. */
fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let v = inst.deform_vertex_base + cluster_vertex(&geometry, cluster(&geometry, entry.y), vertex_index);
  return world_normal(outline_direction(&geometry, v), inst.world);
}

fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  set_time(view.frame.x);
  // Back faces reach a pass only on double-sided Materials, whose normals then face the viewer.
  let n = select(-in.normal, in.normal, front);
  return SurfaceInput(in.world, n, in.tangent, in.uv, dpdx(in.uv), dpdy(in.uv), in.uv1, dpdx(in.uv1), dpdy(in.uv1), in.color, in.slot, front);
}

/** How much sun reaches \`world\`: 1 outside the cascade, filtered by the hardware compare otherwise. */
fn sun_shadow(world: vec3f, n: vec3f) -> f32 {
  let p = view.light_clip_from_world * vec4f(world + n * view.shadow.x, 1.0);
  let at = p.xy * vec2f(0.5, -0.5) + 0.5;
  if (any(at < vec2f(0.0)) || any(at > vec2f(1.0)) || p.z < 0.0 || p.z > 1.0) { return 1.0; }
  return textureSampleCompareLevel(shadow_map, shadow_sampler, at, 0, p.z + view.shadow.y);
}
`;

const cull = /* wgsl */ `
import icicle_instance_pool::Instance;
import icicle_material_table::{draw_bucket, no_draw_bucket};
import icicle_forward_plus::draw::View;

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;
@group(0) @binding(2) var<storage, read> materials: array<vec4u>;
@group(0) @binding(3) var<storage, read_write> draws: array<atomic<u32>>;
@group(0) @binding(4) var<storage, read_write> visible: array<vec2u>;
/**
 * Draw Bucket b's first visible Cluster at word ${offsetAlignment / 4} * b, where T0 binds it by
 * dynamic offset, then the slot of its indirect draw.
 */
@group(0) @binding(5) var<storage, read> bases: array<u32>;

const pass_count = ${materialPasses.length}u;
const shadow_pass = ${materialPasses.indexOf(shadowMaterialPass)}u;

fn base(b: u32) -> u32 { return bases[${offsetAlignment / 4}u * b]; }
/** The first word of Draw Bucket b's indirect draw. */
fn draw(b: u32) -> u32 { return 4u * bases[${offsetAlignment / 4}u * b + 1u]; }
@if(icicle_tier_t0) fn first_instance(b: u32) -> u32 { return 0u; }
@if(!icicle_tier_t0) fn first_instance(b: u32) -> u32 { return base(b); }

/** Empties every Draw Bucket's indirect draw. */
@compute @workgroup_size(64) fn reset(@builtin(global_invocation_id) id: vec3u) {
  let b = id.x;
  if (b >= view.counts.y) { return; }
  atomicStore(&draws[draw(b)], ${verticesPerCluster}u);
  atomicStore(&draws[draw(b) + 1u], 0u);
  atomicStore(&draws[draw(b) + 2u], 0u);
  atomicStore(&draws[draw(b) + 3u], first_instance(b));
}

fn inside(planes: array<vec4f, 6>, sphere: vec4f) -> bool {
  var p = planes;
  for (var k = 0u; k < 6u; k++) {
    if (dot(p[k].xyz, sphere.xyz) + p[k].w < -sphere.w) { return false; }
  }
  return true;
}

/** Appends each instance's Clusters to its Material's Draw Bucket in every pass that sees it. */
@compute @workgroup_size(64) fn cull(@builtin(global_invocation_id) id: vec3u) {
  let slot = id.x;
  if (slot >= view.counts.x) { return; }
  let inst = instances[slot];
  if (inst.cluster_count == 0u) { return; }
  let w = inst.world;
  let scale = max(
    length(vec3f(w[0].x, w[1].x, w[2].x)),
    max(length(vec3f(w[0].y, w[1].y, w[2].y)), length(vec3f(w[0].z, w[1].z, w[2].z))),
  );
  let sphere = vec4f(vec4f(inst.bounds.xyz, 1.0) * w, inst.bounds.w * scale);
  let in_view = inside(view.camera_planes, sphere);
  let in_cascade = inside(view.shadow_planes, sphere);
  for (var p = 0u; p < pass_count; p++) {
    let b = draw_bucket(&materials, inst.material, p);
    if (b == no_draw_bucket || !select(in_view, in_cascade, p == shadow_pass)) { continue; }
    let first = base(b) + atomicAdd(&draws[draw(b) + 1u], inst.cluster_count);
    for (var k = 0u; k < inst.cluster_count; k++) {
      visible[first + k] = vec2u(slot, inst.first_cluster + k);
    }
  }
}
`;

/** View Mode numbers as `counts.z` holds them, and the surfaces the modes other than lit shade. */
const viewMode = /* wgsl */ `
import icicle_forward_plus::draw::{view, sun_shadow};
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::set_hemisphere;
import icicle::pbr::{Surface, direct, indirect};

${viewModes.map((mode, i) => `const mode_${snakeCase(mode)} = ${i}u;`).join("\n")}

/** The Wireframe mode's dark base color, linear. */
const wireframe_base = vec3f(0.05);

/** A neutral surface's lit color: matte gray PBR under the hemisphere and the shadowed sun. */
fn neutral_lit(input: SurfaceInput, v: vec3f) -> vec3f {
  let s = Surface(vec3f(0.6), 1.0, normalize(input.normal), 0.0, 0.8, vec3f(0.0), 1.0);
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return indirect(s, v) + direct(s, sun, v);
}
`;

// Each Material Pass entry module starts with `import <Shading Model module> as model;` and
// `import <params library> as params;`.
const alphaTest = /* wgsl */ `
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(&materials, material);
  if (model::coverage(params::load(&materials, h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
`;

/** The model's lit color at a surface point: hemisphere GI plus the sun with its shadow. */
const shade = /* wgsl */ `
fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return model::indirect(s, v) + model::direct(s, sun, v);
}
`;

/** Every opaque triangle's edges, 1.5 physical pixels wide, over scene color where the prepass depth is equal. */
const wireframe = /* wgsl */ `
import icicle_forward_plus::draw::{view, vertex};
import icicle_forward_plus::view_mode::mode_wireframe;

struct Corner {
  @builtin(position) @invariant clip: vec4f,
  @location(0) bary: vec3f,
}

// Reuses vertex(), so the depth is bitwise the prepass's and the equal test keeps exactly its pixels.
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Corner {
  var out: Corner;
  out.clip = vertex(v, i, view.clip_from_world).clip;
  out.bary[v % 3u] = 1.0;
  return out;
}

@fragment fn fs(in: Corner) -> @location(0) vec4f {
  // Distance to the nearest edge in pixels, covered within 0.75 of it and fading over one more.
  let d = in.bary / fwidth(in.bary);
  let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 1.5 * 0.5 + 0.5);
  // Premultiplied: light opaque edges over the Wireframe base, dark translucent ones over Lit Wireframe.
  if (view.counts.z == mode_wireframe) { return vec4f(vec3f(0.8) * a, a); }
  return vec4f(0.0, 0.0, 0.0, 0.6 * a);
}
`;

const entries: Record<string, string> = {
  prepass: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

struct Prepass {
  @location(0) normal: vec4f,
  @location(1) id: u32,
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> Prepass {
  let input = surface_input(in, front);
  alpha_test(input, in.material);
  let n = normalize((view.view_from_world * vec4f(input.normal, 0.0)).xyz);
  return Prepass(vec4f(n, 0.0), in.slot + 1u);
}
`,
  shadow: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.light_clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) {
  alpha_test(surface_input(in, front), in.material);
}
`,
  opaque: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::set_hemisphere;
import icicle_forward_plus::view_mode::{mode_unlit, mode_lighting, mode_wireframe, wireframe_base, neutral_lit};
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
  let input = surface_input(in, front);
  let s = model::surface(params::load(&materials, header(&materials, in.material).params), input);
  let v = normalize(view.camera.xyz - in.world);
  // One View Mode for the whole draw, so the branches are uniform.
  let mode = view.counts.z;
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    return vec4f(model::resolve(s, model::indirect(s, v), v).rgb, 1.0);
  }
  if (mode == mode_lighting) { return vec4f(neutral_lit(input, v), 1.0); }
  if (mode == mode_wireframe) { return vec4f(wireframe_base, 1.0); }
  return vec4f(model::resolve(s, shade(s, input, v), v).rgb, 1.0);
}
`,
  outline: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::set_hemisphere;
import icicle_forward_plus::view_mode::{mode_unlit, mode_lighting, neutral_lit};
${alphaTest}
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  // Corners past a Cluster's triangles come back collapsed to zero.
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(&materials, header(&materials, out.material).params);
  let input = VertexInput(out.world, normalize(out.normal), out.uv, out.color, out.slot);
  let extent = model::outline_extent(p, input);
  let n = outward(v, i);
  if (extent.space == outline_world) {
    out.world += n * extent.width;
    out.clip = view.clip_from_world * vec4f(out.world, 1.0);
  } else if (extent.space == outline_screen) {
    // Measured in pixels, so the outline is as wide across as up and down.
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
  // The hull shows its back faces; it is lit as the surface it wraps.
  let input = surface_input(in, true);
  alpha_test(input, in.material);
  let s = model::surface(params::load(&materials, header(&materials, in.material).params), input);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.counts.z;
  var color: vec3f;
  if (mode == mode_unlit) {
    color = model::outline_color(s, vec3f(1.0), v).rgb;
  } else if (mode == mode_lighting) {
    color = neutral_lit(input, v);
  } else {
    color = model::outline_color(s, shade(s, input, v), v).rgb;
  }
  return Outline(vec4f(color, 1.0), in.slot + 1u);
}
`,
};

/** The View a feature runs for, by `context.id`. */
function cameraView(views: { readonly views: readonly CameraView[] }, id: string): CameraView {
  const view = views.views.find((v) => v.id === id);
  if (!view) throw new Error(`View "${id}" is not in the extracted View list`);
  return view;
}

const passName = (pass: MaterialPass): string => pass.id.slice("icicle.".length);

/** The forward+ Shader Library: shared draw and cull modules, and each Material Pass's entry module per Shading Model. */
function forwardPlusLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./draw.wesl": draw,
    "./cull.wesl": cull,
    "./view_mode.wesl": viewMode,
    "./wireframe.wesl": wireframe,
  };
  for (const model of models) {
    for (const pass of materialPasses) {
      if (pass.requires?.some((name) => !model.functions.includes(name))) continue;
      modules[`./${passName(pass)}/${snakeCase(model.id)}.wesl`] =
        `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n${entries[passName(pass)]}`;
    }
  }
  return { name: "icicle_forward_plus", edition: "2026_pre", modules };
}

/** Throws when the Shading Model's module declares a binding: it reaches data only through its params and `icicle_texture`. */
function checkBindings({ id, shader: { library, module } }: ShadingModel): void {
  const path = module.split("::").slice(1).join("/") || "lib";
  if (/@(group|binding)\s*\(/.test(library.modules[`./${path}.wesl`] ?? "")) {
    throw new Error(
      `Shading Model ${id} declares a binding in ${module}; it may only read its params and textures through icicle_texture.`,
    );
  }
}

/** The default 3D Render Path: cull, shadow, prepass, opaque, then the shared `icicle.tonemap`. */
export const forwardPlusPath: RenderPath = {
  id: "icicle.forwardPlus",
  options: { tonemap: "pbrNeutral" },
  features: [
    "icicle.cull",
    "icicle.shadow",
    "icicle.prepass",
    "icicle.opaque",
    "icicle.wireframe",
    "icicle.outline",
    "icicle.tonemap",
    "icicle.view_mode",
    "icicle.grid",
    "icicle.highlight",
    "icicle.debug_draw",
  ],
};

/** The default 3D Render Path, `icicle.forwardPlus`, with the Material Table it draws from. */
export function createForwardPlus(options: ForwardPlusOptions): ForwardPlus {
  const { session, geometry, instances, textures, pages, views } = options;
  const { device, tier } = session;
  const shadowMapSize = options.shadowMapSize ?? 2048;
  const shadowDistance = options.shadowDistance ?? 50;
  const models = new Map<string, ShadingModel>();
  for (const model of [positionOnlyShadingModel, ...options.models]) {
    checkBindings(model);
    models.set(model.id, model);
  }
  const materials = new MaterialTable({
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
    pages.library,
    forwardPlusLibrary(models.values()),
    ...[...models.values()].flatMap((m) => [m.params, m.shader.library]),
  ]) {
    libraries.register(library);
  }

  const storage = (binding: number, visibility: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility,
    buffer: { type: "read-only-storage" },
  });
  const drawLayout = device.createBindGroupLayout({
    label: "icicle.forwardPlus.draw",
    entries: [
      { binding: 0, visibility: vertexStage | fragmentStage, buffer: { type: "uniform" } },
      ...[1, 2, 3, 4].map((b) => storage(b, vertexStage | fragmentStage)),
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
  const pagesLayout = device.createBindGroupLayout({
    label: "icicle.forwardPlus.texturePages",
    entries: [
      storage(0, fragmentStage),
      ...samplerKinds.map((_, i) => ({
        binding: 1 + i,
        visibility: fragmentStage,
        sampler: { type: "filtering" as const },
      })),
      ...pages.groups.map((_, i) => ({
        binding: 1 + samplerKinds.length + i,
        visibility: fragmentStage,
        texture: { sampleType: "float" as const, viewDimension: "2d-array" as const },
      })),
    ],
  });
  const shadowLayout = device.createBindGroupLayout({
    label: "icicle.forwardPlus.shadow",
    entries: [
      {
        binding: 0,
        visibility: fragmentStage,
        texture: { sampleType: "depth", viewDimension: "2d-array" },
      },
      { binding: 1, visibility: fragmentStage, sampler: { type: "comparison" } },
    ],
  });
  const cullLayout = device.createBindGroupLayout({
    label: "icicle.forwardPlus.cull",
    entries: [
      { binding: 0, visibility: computeStage, buffer: { type: "uniform" } },
      storage(1, computeStage),
      storage(2, computeStage),
      { binding: 3, visibility: computeStage, buffer: { type: "storage" } },
      { binding: 4, visibility: computeStage, buffer: { type: "storage" } },
      storage(5, computeStage),
    ],
  });
  const passLayouts: Record<string, GPUPipelineLayout> = {
    [prepassMaterialPass.id]: device.createPipelineLayout({
      bindGroupLayouts: [drawLayout, pagesLayout],
    }),
    [shadowMaterialPass.id]: device.createPipelineLayout({
      bindGroupLayouts: [drawLayout, pagesLayout],
    }),
    [opaqueMaterialPass.id]: device.createPipelineLayout({
      bindGroupLayouts: [drawLayout, pagesLayout, shadowLayout],
    }),
    [outlineMaterialPass.id]: device.createPipelineLayout({
      bindGroupLayouts: [drawLayout, pagesLayout, shadowLayout],
    }),
  };
  const shadowSampler = device.createSampler({
    label: "icicle.shadow",
    compare: "greater-equal",
    magFilter: "linear",
    minFilter: "linear",
  });

  const link = (root: string, conditions: Record<string, boolean> = {}) =>
    libraries.link({ root, tier, features: device.features, conditions });
  const cullPipeline = (entryPoint: string) =>
    session.pipelines.compute(`icicle.cull/${entryPoint}/${tier}`, {
      shader: () => link("icicle_forward_plus::cull"),
      descriptor: {
        layout: device.createPipelineLayout({ bindGroupLayouts: [cullLayout] }),
        compute: { entryPoint },
      },
    });
  const culling = [cullPipeline("reset"), cullPipeline("cull")] as const;

  const pipelines = new Map<string, CachedPipeline<GPURenderPipeline>>();
  function pipelineOf(key: string): CachedPipeline<GPURenderPipeline> {
    let cached = pipelines.get(key);
    if (cached) return cached;
    const [passId = "", program = "", state = ""] = key.split("/");
    const [modelId = "", ...on] = program.split("+");
    const model = models.get(modelId) as ShadingModel;
    const pass = materialPasses.find((p) => p.id === passId) as MaterialPass;
    const conditions: Record<string, boolean> = { icicle_alpha_mask: state.startsWith("mask") };
    for (const name of model.switches) {
      conditions[`${snakeCase(model.id)}_${snakeCase(name)}`] = on.includes(name);
    }
    const root = (m: ShadingModel) => `icicle_forward_plus::${passName(pass)}::${snakeCase(m.id)}`;
    const opaque = pass === opaqueMaterialPass;
    const outline = pass === outlineMaterialPass;
    const targets: GPUColorTargetState[] = opaque
      ? [{ format: "rgba16float" }]
      : pass === prepassMaterialPass || outline
        ? [{ format: "rgba16float" }, { format: "r32uint" }]
        : [];
    cached = session.pipelines.render(`${key}/${tier}`, {
      shader: () => link(root(model), conditions),
      // A failed opaque Draw Bucket still draws, in the error color.
      ...(opaque && { fallback: link(root(positionOnlyShadingModel)) }),
      descriptor: {
        label: key,
        layout: passLayouts[passId] as GPUPipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: { entryPoint: "fs", targets },
        // The hull shows only its back faces, double-sided or not.
        primitive: {
          cullMode: outline ? "front" : state.endsWith("doubleSided") ? "none" : "back",
        },
        depthStencil: {
          format: "depth32float",
          depthWriteEnabled: !opaque,
          depthCompare: opaque ? "equal" : outline ? "greater-equal" : "greater",
        },
      },
    });
    pipelines.set(key, cached);
    return cached;
  }

  const viewBuffers = new Map<string, GPUBuffer>();
  let bases: Optional<GPUBuffer>;
  // This frame's Draw Buckets by indirect draw slot, those on one pipeline next to each other.
  let drawOrder: number[] = [];
  let cachedBucketCount = -1;
  let cachedCapacities: number[] = [];
  let cachedInstancesVersion = -1;
  let cachedMaterialsVersion = -1;
  let cachedBasesTotal = 0;
  let basesDirty = true;

  /** The View's matrices and the sun's shadow cascade fit to it. */
  function viewMatrices(view: CameraView) {
    const viewFromWorld = invert(fromAffine(view.transform));
    const clipFromWorld = multiply(view.projection, viewFromWorld);
    const cascade = fitCascade(clipFromWorld, forwardPlus.lighting.sunDirection, {
      distance: shadowDistance,
      casters: shadowDistance,
      size: shadowMapSize,
    });
    return { viewFromWorld, clipFromWorld, cascade };
  }

  /** Writes the View's uniforms: matrices, light, cascade, culling planes and counts. */
  function writeView(view: CameraView, buckets: number): GPUBuffer {
    let buffer = viewBuffers.get(view.id);
    if (!buffer) {
      buffer = session.createBuffer({
        label: `icicle.view.${view.id}`,
        size: 4 * viewWords,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
      });
      viewBuffers.set(view.id, buffer);
    }
    const { viewFromWorld, clipFromWorld, cascade } = viewMatrices(view);
    const { sunDirection, sunColor, sky, ground } = forwardPlus.lighting;
    const words = new Float32Array(viewWords);
    const t = view.transform;
    words.set([...clipFromWorld, ...viewFromWorld, ...cascade.clipFromWorld]);
    words.set([t[3], t[7], t[11], 1] as number[], 48);
    words.set([...sunDirection, 0, ...sunColor, 0, ...sky, 0, ...ground, 0], 52);
    words.set([1.5 * cascade.texel, cascade.texel * cascade.depthPerMeter, 0, 0], 68);
    words.set([...frustumPlanes(clipFromWorld), ...frustumPlanes(cascade.clipFromWorld)], 72);
    const mode = viewModes.indexOf(views.modes?.get(view.id) ?? "lit");
    new Uint32Array(words.buffer).set([instances.length, buckets, mode, 0], 120);
    words[124] = forwardPlus.time;
    words[125] = view.viewport[2] / view.viewport[3];
    device.queue.writeBuffer(buffer, 0, words);
    return buffer;
  }

  /** Each Draw Bucket's capacity: the Clusters of the instances whose Material falls into it. */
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

  /**
   * Writes each Draw Bucket's first visible Cluster, packed one after another by capacity, at its
   * T0 dynamic offset, followed by its slot in `drawOrder`; returns the buffer and the visible
   * Clusters of all Draw Buckets together.
   */
  function writeBases(room: readonly number[]): [GPUBuffer, number] {
    if (bases && !basesDirty) return [bases, cachedBasesTotal];
    const size = offsetAlignment * Math.max(1, room.length);
    if (!bases || bases.size < size) {
      bases?.destroy();
      bases = session.createBuffer({
        label: "icicle.forwardPlus.bases",
        size,
        usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
      });
    }
    const words = new Uint32Array(size / 4);
    let total = 0;
    room.forEach((capacity, b) => {
      words[(offsetAlignment / 4) * b] = total;
      total += capacity;
    });
    drawOrder.forEach((b, slot) => {
      words[(offsetAlignment / 4) * b + 1] = slot;
    });
    device.queue.writeBuffer(bases, 0, words);
    cachedBasesTotal = total;
    basesDirty = false;
    return [bases, total];
  }

  const cullFeature: ViewFeature = {
    id: "icicle.cull",
    publishes: [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.materials",
      "icicle.texturePages",
      "icicle.drawBuckets",
      "icicle.visibleClusters",
    ],
    setup(graph, context) {
      const view = cameraView(views, context.id);
      const keys = materials.drawBuckets;
      const buckets = keys.length;
      // Pipelines are requested as soon as a Material brings a new Draw Bucket, not when first drawn.
      if (buckets !== cachedBucketCount) {
        drawOrder = [
          ...Map.groupBy(keys.keys(), (b) => pipelineOf(keys[b] as string)).values(),
        ].flat();
        cachedBucketCount = buckets;
        basesDirty = true;
      }
      const [baseBuffer, total] = writeBases(capacities());
      const uniforms = graph.importBuffer("icicle.view", writeView(view, buckets));
      const instanceBuffer = graph.importBuffer("icicle.instancePool", instances.upload(session));
      const materialBuffer = graph.importBuffer("icicle.materials", materials.upload(session));
      const offsets = graph.importBuffer("icicle.forwardPlus.bases", baseBuffer);
      const draws = graph.createBuffer("icicle.drawBuckets", { size: Math.max(16, 16 * buckets) });
      const visible = graph.createBuffer("icicle.visibleClusters", {
        size: Math.max(16, 8 * total),
      });
      graph.publish("icicle.view", uniforms);
      graph.publish(
        "icicle.geometryPool",
        graph.importBuffer("icicle.geometryPool", geometry.buffer),
      );
      graph.publish("icicle.instancePool", instanceBuffer);
      graph.publish("icicle.materials", materialBuffer);
      graph.publish(
        "icicle.texturePages",
        graph.importBuffer("icicle.texturePages", textures.upload(session)),
      );
      graph.publish("icicle.drawBuckets", draws);
      graph.publish("icicle.visibleClusters", visible);
      graph.computePass(
        "cull",
        {
          reads: [
            [uniforms, "uniform"],
            [instanceBuffer, "storage"],
            [materialBuffer, "storage"],
            [offsets, "storage"],
          ],
          writes: [
            [draws, "storage"],
            [visible, "storage"],
          ],
        },
        (pass, r) => {
          const [reset, cull] = culling;
          if (!reset.pipeline || !cull.pipeline || buckets === 0) return;
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: cullLayout,
              entries: [uniforms, instanceBuffer, materialBuffer, draws, visible, offsets].map(
                (handle, binding) => ({ binding, resource: { buffer: r.buffer(handle) } }),
              ),
            }),
          );
          pass.setPipeline(reset.pipeline);
          pass.dispatchWorkgroups(Math.ceil(buckets / 64));
          if (instances.length === 0) return;
          pass.setPipeline(cull.pipeline);
          pass.dispatchWorkgroups(Math.ceil(instances.length / 64));
        },
      );
    },
  };

  /**
   * The images `pass` of View `id` samples: those of the Materials it draws with more than positions,
   * of the instances inside the cascade for the shadow pass and the camera frustum otherwise.
   */
  function sampledImages(id: string, pass: MaterialPass): number[] {
    if (materials.images.size === 0) return [];
    const index = materialPasses.indexOf(pass);
    const sampling = new Map(
      [...materials.images].filter(([slot]) => {
        const key = materials.drawBuckets[materials.drawBucketOf(slot, index) ?? -1];
        return key !== undefined && !key.startsWith(`${pass.id}/icicle.positionOnly/`);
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

  /**
   * The published buffers and images a Material Pass of View `id` reads, and the encoder that draws
   * its Draw Buckets, each with its own pipeline or all with `pipeline` when given.
   */
  function drawing(
    graph: GraphBuilder,
    id: string,
    pass: MaterialPass,
    pipeline?: CachedPipeline<GPURenderPipeline>,
  ) {
    const buffers = [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.materials",
      "icicle.visibleClusters",
    ].map((name) => graph.published(name) as GraphBuffer);
    const draws = graph.published("icicle.drawBuckets") as GraphBuffer;
    const table = graph.published("icicle.texturePages") as GraphBuffer;
    // The Draw Bucket bases icicle.cull wrote this frame.
    const offsets =
      tier === "T0" && bases ? graph.importBuffer(`${pass.id}.bases`, bases) : undefined;
    const reads = [
      [buffers[0], "uniform"],
      ...buffers.slice(1).map((b) => [b, "storage"]),
      [draws, "indirect"],
      [table, "storage"],
      ...(offsets ? [[offsets, "uniform"]] : []),
      ...imageReads(graph, id, sampledImages(id, pass), views, (ref) => textures.handleOf(ref)),
    ] as Access[];
    const encode = (encoder: GPURenderPassEncoder, r: PassResources): void => {
      if (!culling[0].pipeline || !culling[1].pipeline) return;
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
      encoder.setBindGroup(1, pages.bindGroup(pagesLayout, r.buffer(table)));
      const keys = drawOrder.map((b) => materials.drawBuckets[b] as string);
      const ready = keys.map((key) =>
        key.startsWith(`${pass.id}/`) ? (pipeline ?? pipelineOf(key)).pipeline : undefined,
      );
      const args = r.buffer(draws);
      for (let slot = 0; slot < keys.length; ) {
        const current = ready[slot];
        if (!current) {
          slot++;
          continue;
        }
        // Draw Buckets on one pipeline sit in adjacent slots and go out as one multi-draw where
        // the tier has it; below T2 that is a draw each, so each is counted on its own.
        let count = 1;
        while (tier === "T2" && ready[slot + count] === current) count++;
        for (const key of keys.slice(slot, slot + count)) r.drawBucket(key);
        encoder.setPipeline(current);
        const base = offsetAlignment * (drawOrder[slot] as number);
        encoder.setBindGroup(0, group, offsets ? [base] : []);
        session.multiDrawIndirect(encoder, args, 16 * slot, count);
        slot += count;
      }
    };
    return { reads, encode };
  }

  const viewSize = (id: string): [number, number] => {
    const [, , width, height] = cameraView(views, id).viewport;
    return [width, height];
  };

  const shadowFeature: ViewFeature = {
    id: "icicle.shadow",
    after: ["icicle.cull"],
    publishes: ["icicle.shadowMap", "icicle.shadowCascades"],
    setup(graph, context) {
      const map = graph.createTexture("icicle.shadowMap", {
        format: "depth32float",
        size: [shadowMapSize, shadowMapSize],
        clear: 0,
      });
      const { reads, encode } = drawing(graph, context.id, shadowMaterialPass);
      graph.rasterPass("shadow", { depth: map, reads }, encode);
      graph.publish("icicle.shadowMap", map);
      // The cascade's matrix is `light_clip_from_world` of the View's uniforms.
      graph.publish("icicle.shadowCascades", graph.published("icicle.view"));
    },
  };

  const prepassFeature: ViewFeature = {
    id: "icicle.prepass",
    after: ["icicle.shadow"],
    publishes: ["icicle.sceneDepth", "icicle.sceneNormal", "icicle.sceneId"],
    setup(graph, context) {
      const size = viewSize(context.id);
      const depth = graph.createTexture("icicle.sceneDepth", {
        format: "depth32float",
        size,
        clear: 0,
      });
      const normal = graph.createTexture("icicle.sceneNormal", { format: "rgba16float", size });
      const id = graph.createTexture("icicle.sceneId", { format: "r32uint", size });
      const { reads, encode } = drawing(graph, context.id, prepassMaterialPass);
      graph.rasterPass("prepass", { color: [normal, id], depth, reads }, encode);
      graph.publish("icicle.sceneDepth", depth);
      graph.publish("icicle.sceneNormal", normal);
      graph.publish("icicle.sceneId", id);
    },
  };

  const sunShadowGroup = (r: PassResources, map: GraphTexture): GPUBindGroup =>
    device.createBindGroup({
      layout: shadowLayout,
      entries: [
        { binding: 0, resource: r.texture(map).createView({ dimension: "2d-array" }) },
        { binding: 1, resource: shadowSampler },
      ],
    });

  const opaqueFeature: ViewFeature = {
    id: "icicle.opaque",
    after: ["icicle.prepass"],
    publishes: ["icicle.sceneColor"],
    setup(graph, context) {
      const view = cameraView(views, context.id);
      const color = graph.createTexture("icicle.sceneColor", {
        format: "rgba16float",
        size: [view.viewport[2], view.viewport[3]],
        clear: view.clearColor ?? [0, 0, 0, 0],
      });
      const depth = graph.published("icicle.sceneDepth") as GraphTexture;
      const map = graph.published("icicle.shadowMap") as GraphTexture;
      const { reads, encode } = drawing(graph, context.id, opaqueMaterialPass);
      graph.rasterPass(
        "opaque",
        { color: [color], depth, reads: [...reads, [map, "sampled"]] },
        (encoder, r) => {
          encoder.setBindGroup(2, sunShadowGroup(r, map));
          encode(encoder, r);
        },
      );
      graph.publish("icicle.sceneColor", color);
    },
  };

  // Requested the first time a View is in a wireframe mode; draws nothing until compiled.
  const wireframePipeline = () =>
    session.pipelines.render(`icicle.wireframe/${tier}`, {
      shader: () => link("icicle_forward_plus::wireframe"),
      descriptor: {
        label: "icicle.wireframe",
        layout: passLayouts[prepassMaterialPass.id] as GPUPipelineLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [
            {
              format: "rgba16float",
              blend: {
                color: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
                alpha: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
              },
            },
          ],
        },
        primitive: { cullMode: "none" },
        depthStencil: { format: "depth32float", depthWriteEnabled: false, depthCompare: "equal" },
      },
    });

  /** Before outline, which writes depth the equal test would then miss near the hull. */
  const wireframeFeature: ViewFeature = {
    id: "icicle.wireframe",
    after: ["icicle.opaque"],
    before: ["icicle.outline"],
    setup(graph, context) {
      const mode = views.modes?.get(context.id) ?? "lit";
      if (mode !== "wireframe" && mode !== "litWireframe") return;
      const color = graph.published("icicle.sceneColor") as GraphTexture;
      const depth = graph.published("icicle.sceneDepth") as GraphTexture;
      // The prepass Draw Buckets cover every opaque Cluster, and the hull is not among them.
      const { reads, encode } = drawing(
        graph,
        context.id,
        prepassMaterialPass,
        wireframePipeline(),
      );
      graph.rasterPass("wireframe", { color: [color], depth, reads }, encode);
    },
  };

  const outlineFeature: ViewFeature = {
    id: "icicle.outline",
    after: ["icicle.opaque"],
    before: ["icicle.tonemap"],
    setup(graph, context) {
      if ((views.modes?.get(context.id) ?? "lit") === "wireframe") return;
      const color = graph.published("icicle.sceneColor") as GraphTexture;
      const id = graph.published("icicle.sceneId") as GraphTexture;
      const depth = graph.published("icicle.sceneDepth") as GraphTexture;
      const map = graph.published("icicle.shadowMap") as GraphTexture;
      const { reads, encode } = drawing(graph, context.id, outlineMaterialPass);
      graph.rasterPass(
        "outline",
        { color: [color, id], depth, reads: [...reads, [map, "sampled"]] },
        (encoder, r) => {
          encoder.setBindGroup(2, sunShadowGroup(r, map));
          encode(encoder, r);
        },
      );
    },
  };

  const forwardPlus: ForwardPlus = {
    materials,
    path: forwardPlusPath,
    features: [
      cullFeature,
      shadowFeature,
      prepassFeature,
      opaqueFeature,
      wireframeFeature,
      outlineFeature,
    ],
    lighting: {
      sunDirection: [0.4, 1, 0.3],
      sunColor: [3, 3, 3],
      sky: [0.3, 0.35, 0.4],
      ground: [0.1, 0.08, 0.06],
    },
    time: 0,
    drawBuckets() {
      const room = capacities();
      return materials.drawBuckets.map((key, b) => {
        const { status, diagnostics } = pipelineOf(key);
        return { drawBucket: key, status, diagnostics, capacity: room[b] ?? 0 };
      });
    },
    async ready() {
      forwardPlus.drawBuckets();
      await session.pipelines.ready();
    },
  };
  return forwardPlus;
}
