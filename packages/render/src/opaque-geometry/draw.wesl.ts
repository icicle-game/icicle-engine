import { snakeCase } from "../materials/material-schema.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { viewModes } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

const draw = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_view::{View, cascade_shadow};
import icicle::shading::SurfaceInput;
import icicle::frame::set_time;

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
  /** Which triangle of which visible Cluster, plus 1. */
  @if(icicle_vis_id) @location(8) @interpolate(flat) vis_id: u32,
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
  let index = first_visible() + instance_index;
  let entry = visible[index];
  let c = cluster(&geometry, entry.y);
  if (vertex_index / 3u >= c.triangle_count) { return out; }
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
  @if(icicle_vis_id) out.vis_id = ((index << 7u) | (vertex_index / 3u)) + 1u;
  return out;
}

/** The world-space unit direction a Hull Outline pushes corner \`vertex_index\` of visible Cluster \`instance_index\` out along. */
fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let v = vbases.x + cluster_vertex(&geometry, cluster(&geometry, entry.y), vertex_index);
  return world_normal(outline_direction(&geometry, v), inst.world);
}

fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  set_time(view.frame.x);
  // Back faces reach a pass only on double-sided Materials, whose normals then face the viewer.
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

/** How much sun reaches \`world\`. */
fn sun_shadow(world: vec3f, n: vec3f) -> f32 {
  return cascade_shadow(&view, shadow_map, shadow_sampler, world, n);
}
`;

/** View Mode numbers as `mode.x` holds them, and the surfaces the modes other than lit shade. */
const viewMode = /* wgsl */ `
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle::pbr::{Surface, direct, indirect};

${viewModes.map((mode, i) => `const mode_${snakeCase(mode)} = ${i}u;`).join("\n")}

/** The Wireframe mode's dark base color, linear. */
const wireframe_base = vec3f(0.05);

/** A neutral surface's lit color: matte gray PBR under GI and the shadowed sun. */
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

/** `entry` as the entry module of `model`, which it reaches as `model` and its params as `params`. */
export const modelEntry = (model: ShadingModel, entry: string): string =>
  `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n${entry}`;

/** For an entry module: discards what a `mask` Material leaves out. */
export const alphaTest: string = /* wgsl */ `
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(&materials, material);
  if (model::coverage(params::load(&materials, h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
`;

/** For an entry module: the model's lit color at a surface point: GI plus the sun with its shadow. */
export const shade: string = /* wgsl */ `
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
`;

const shadow = /* wgsl */ `
import icicle_draw::{view, materials, vertex, surface_input, Varyings};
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

const outline = /* wgsl */ `
import icicle_draw::{view, materials, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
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
  let mode = view.mode.x;
  var color: vec3f;
  if (mode == mode_unlit) {
    color = model::outline_color(s, vec3f(1.0), v).rgb;
  } else if (mode == mode_lighting) {
    color = neutral_lit(
      input,
      v,
      view.sky.rgb,
      view.ground.rgb,
      view.sun_direction.xyz,
      view.sun_color.rgb,
      sun_shadow(input.position, input.normal),
    );
  } else {
    color = model::outline_color(s, shade(s, input, v), v).rgb;
  }
  return Outline(vec4f(color, 1.0), in.slot + 1u);
}
`;

/**
 * `icicle_draw`: what draws a visible Cluster and lights it, the View Modes' shading, and the entry
 * modules of the shadow map and of outlines for each Shading Model.
 */
export function drawLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = { "./lib.wesl": draw, "./view_mode.wesl": viewMode };
  for (const model of models) {
    const id = snakeCase(model.id);
    modules[`./shadow/${id}.wesl`] = modelEntry(model, shadow);
    if (model.functions.includes("outline_extent") && model.functions.includes("outline_color")) {
      modules[`./outline/${id}.wesl`] = modelEntry(model, outline);
    }
  }
  return { name: "icicle_draw", edition: "2026_pre", modules };
}
