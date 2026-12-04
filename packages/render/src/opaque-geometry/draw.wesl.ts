import { snakeCase } from "../materials/material-schema.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { viewModes } from "../protocol.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

const draw = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_view::{View, cascade_shadow};
import icicle::shading::{SurfaceInput, LightSample, light_directional, light_point, light_spot};
import icicle::frame::set_time;

struct GpuLight {
  /** xyz: world position (point/spot), w: range in meters. */
  pos_range: vec4f,
  /** xyz: normalized direction (toward light for directional, emission dir for spot), w: kind (0/1/2). */
  dir_kind: vec4f,
  /** rgb: linear color * intensity, w: cos(innerAngle). */
  color_inner: vec4f,
  /** x: cos(outerAngle), yzw: unused. */
  spot_outer: vec4f,
}

struct LightBuffer {
  count: u32,
  _pad0: u32,
  _pad1: u32,
  _pad2: u32,
  lights: array<GpuLight>,
}

@group(0) @binding(0) var<uniform> view: View;
// Bindings 1 (geometry) and 3 (materials) are declared by their libraries, from link constants.
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> visible: array<vec2u>;
@if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;
@group(2) @binding(2) var<storage, read> scene_lights: LightBuffer;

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
  let c = cluster(entry.y);
  if (vertex_index / 3u >= c.triangle_count) { return out; }
  let inst = instances[entry.x];
  let corner = cluster_vertex(c, vertex_index);
  let vbases = vertex_bases(entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let deformed = vbases.x + corner;
  let unchanged = vbases.y + corner;
  let world = vec4f(position(deformed), 1.0) * inst.world;
  out.clip = clip_from_world * vec4f(world, 1.0);
  out.world = world;
  out.normal = world_normal(normal(deformed), inst.world);
  let t = tangent(deformed);
  out.tangent = vec4f(vec4f(t.xyz, 0.0) * inst.world, t.w);
  out.uv = uv(unchanged);
  out.uv1 = uv1(unchanged);
  out.color = color(unchanged);
  out.slot = entry.x;
  out.material = inst.material;
  @if(icicle_vis_id) out.vis_id = ((index << 7u) | (vertex_index / 3u)) + 1u;
  return out;
}

/** The world-space unit direction a Hull Outline pushes corner \`vertex_index\` of visible Cluster \`instance_index\` out along. */
fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let vbases = vertex_bases(entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let v = vbases.x + cluster_vertex(cluster(entry.y), vertex_index);
  return world_normal(outline_direction(v), inst.world);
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
  if (view.shadow.z > 0.5) { return 1.0; }
  return cascade_shadow(
    view.light_clip_from_world,
    view.shadow,
    shadow_map,
    shadow_sampler,
    world,
    n,
  );
}

/** Evaluates dynamic light \`idx\` at \`world_pos\`, returning zero color when out of range/cone. */
fn eval_dynamic_light(idx: u32, world_pos: vec3f) -> LightSample {
  let gl = scene_lights.lights[idx];
  let kind = u32(gl.dir_kind.w + 0.5);
  if (kind == light_directional) {
    return LightSample(normalize(gl.dir_kind.xyz), gl.color_inner.rgb, 1.0, light_directional);
  }
  let to_light = gl.pos_range.xyz - world_pos;
  let dist_sq = dot(to_light, to_light);
  let range = max(gl.pos_range.w, 1e-4);
  if (dist_sq >= range * range) {
    return LightSample(vec3f(0.0, 1.0, 0.0), vec3f(0.0), 1.0, kind);
  }
  let dist = sqrt(dist_sq);
  let dir = to_light / max(dist, 1e-5);
  // Smooth range-windowed inverse-square attenuation.
  let ratio = dist / range;
  let ratio2 = ratio * ratio;
  let win = max(0.0, 1.0 - ratio2 * ratio2);
  var atten = (win * win) / (dist_sq + 0.01);
  if (kind == light_spot) {
    let cos_theta = dot(-dir, normalize(gl.dir_kind.xyz));
    let cos_outer = gl.spot_outer.x;
    let cos_inner = max(gl.color_inner.w, cos_outer + 1e-4);
    let cone = saturate((cos_theta - cos_outer) / (cos_inner - cos_outer));
    atten *= cone * cone;
  }
  return LightSample(dir, gl.color_inner.rgb * atten, 1.0, kind);
}

/** Number of dynamic lights in \`scene_lights\`. */
fn dynamic_light_count() -> u32 {
  return scene_lights.count;
}
`;

/** View Mode numbers as `mode.x` holds them, and the surfaces the modes other than lit shade. */
const viewMode = /* wgsl */ `
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle::pbr::{Surface, direct, indirect};
import icicle_draw::{dynamic_light_count, eval_dynamic_light};

${viewModes.map((mode, i) => `const mode_${snakeCase(mode)} = ${i}u;`).join("\n")}

/** The Wireframe mode's dark base color, linear. */
const wireframe_base = vec3f(0.05);

/** A neutral surface's lit color: matte gray PBR under GI, shadowed sun, and dynamic lights. */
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
  var lit = indirect(s, v) + direct(s, sun, v);
  let count = dynamic_light_count();
  for (var li = 0u; li < count; li++) {
    let dl = eval_dynamic_light(li, input.position);
    let ndl = saturate(dot(n, dl.direction));
    lit += (s.albedo / 3.14159265) * dl.color * ndl;
  }
  return lit;
}
`;

/** `entry` as the entry module of `model`, which it reaches as `model` and its params as `params`. */
/** Where `icicle_draw` binds the Geometry Pool and the Material Table, as link constants. */
export const drawConstants: Readonly<Record<string, number>> = {
  geometry_group: 0,
  geometry_binding: 1,
  materials_group: 0,
  materials_binding: 3,
};

export const modelEntry = (model: ShadingModel, entry: string): string =>
  `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n${entry}`;

/** For an entry module: discards what a `mask` Material leaves out. */
export const alphaTest: string = /* wgsl */ `
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(material);
  if (model::coverage(params::load(h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
`;

const lightmap = /* wgsl */ `
import icicle_texture::sample;
import icicle::shading::SurfaceInput;
import icicle::gi::set_lightmap_irradiance;

const LIGHTMAP_RGBM_MAX = 16.0;

/** Decodes an instance's baked RGBM lightmap or dynamic probe irradiance; alpha is 0 none, 1 atlas, 2 probe. */
fn eval_instance_lightmap(tex: u32, params: u32, st: vec4f, input: SurfaceInput) -> vec4f {
  if (tex == 0u && (params & 1u) == 0u) { return vec4f(0.0); }
  let intensity = f32(params >> 16u) * (1.0 / 4095.0);
  if (tex != 0u) {
    let lm_uv = input.uv1 * st.xy + st.zw;
    let lm_ddx = input.uv1_ddx * st.xy;
    let lm_ddy = input.uv1_ddy * st.xy;
    let rgbm = sample(tex, lm_uv, lm_ddx, lm_ddy);
    return vec4f(rgbm.rgb * (rgbm.a * LIGHTMAP_RGBM_MAX) * intensity, 1.0);
  }
  return vec4f(st.rgb * intensity, 2.0);
}

/** Uploads baked lightmap or volumetric probe irradiance into icicle::gi for the current pixel. */
fn apply_instance_lightmap(tex: u32, params: u32, st: vec4f, input: SurfaceInput) {
  let lm = eval_instance_lightmap(tex, params, st, input);
  if (lm.a > 0.0) {
    let hybrid = (params & 2u) != 0u;
    let baked_direct = (tex != 0u) && ((params & 4u) != 0u);
    set_lightmap_irradiance(lm.rgb, hybrid, baked_direct);
  }
}

/** False-color UV1 checkerboard visualizing baked lightmap chart density and probe fallback. */
fn lightmap_density_color(tex: u32, params: u32, st: vec4f, input: SurfaceInput) -> vec3f {
  if (tex != 0u) {
    let uv = input.uv1 * st.xy * 64.0;
    let checker = select(0.55, 1.0, ((i32(floor(uv.x)) + i32(floor(uv.y))) & 1) == 0);
    return vec3f(0.18, 0.85, 0.35) * checker;
  }
  if ((params & 1u) != 0u) {
    return vec3f(0.2, 0.65, 0.9);
  }
  return vec3f(0.18, 0.18, 0.22);
}
`;

/** For an entry module: the model's lit color at a surface point: GI plus the sun and dynamic lights. */
export const shade: string = /* wgsl */ `
fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  // Read only the two lightmap header words on the common unbaked path instead of a full Instance.
  let lm_tex = instances[input.instance].lightmap_texture;
  let lm_params = instances[input.instance].lightmap_params;
  if (lm_tex != 0u || (lm_params & 1u) != 0u) {
    apply_instance_lightmap(lm_tex, lm_params, instances[input.instance].lightmap_st, input);
  }
  var lit = model::indirect(s, v);
  if (lightmap_has_direct()) { return lit; }
  let light_count = icicle_draw::dynamic_light_count();
  var li = 0u;
  loop {
    var l: LightSample;
    if (li == 0u) {
      l = LightSample(
        normalize(view.sun_direction.xyz),
        view.sun_color.rgb,
        sun_shadow(input.position, input.normal),
        light_directional,
      );
    } else {
      l = icicle_draw::eval_dynamic_light(li - 1u, input.position);
    }
    if (li == 0u || any(l.color > vec3f(0.0))) {
      lit += model::direct(s, l, v);
    }
    if (li >= light_count) { break; }
    li += 1u;
  }
  return lit;
}
`;

const shadow = /* wgsl */ `
import icicle_draw::{view, vertex, surface_input, Varyings};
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
import icicle_draw::{view, instances, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_draw::lightmap::apply_instance_lightmap;
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::{set_hemisphere, set_gi_context, lightmap_has_direct};
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
${alphaTest}
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  // Corners past a Cluster's triangles come back collapsed to zero.
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(header(out.material).params);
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
  let s = model::surface(params::load(header(in.material).params), input);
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
  const modules: Record<string, string> = {
    "./lib.wesl": draw,
    "./view_mode.wesl": viewMode,
    "./lightmap.wesl": lightmap,
  };
  for (const model of models) {
    const id = snakeCase(model.id);
    modules[`./shadow/${id}.wesl`] = modelEntry(model, shadow);
    if (model.functions.includes("outline_extent") && model.functions.includes("outline_color")) {
      modules[`./outline/${id}.wesl`] = modelEntry(model, outline);
    }
  }
  return { name: "icicle_draw", edition: "2026_pre", modules };
}
