import { enumOf, f32, u32, vec2f, vec3f, vec4f } from "@icicle-engine/core";
import { giModuleWesl } from "../gi/ddgi-binding.ts";
import { globalSdfWesl } from "../gi/global-sdf.wesl.ts";
import { param, texture } from "../materials/material-schema.ts";
import { type DefinedShadingModel, defineShadingModel } from "../materials/shading-model.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

/**
 * The engine's Shader Library `icicle`. `icicle::shading` holds the inputs a Shading Model
 * receives, `icicle::gi` the GI function, `icicle::frame` the frame time, and `icicle::pbr`,
 * `icicle::unlit`, `icicle::toon` and `icicle::position_only` the engine's Shading Models.
 */
export const icicleLibrary: ShaderLibrary = {
  name: "icicle",
  edition: "2026_pre",
  modules: {
    "./shading.wesl": /* wgsl */ `
const light_directional = 0u;
const light_point = 1u;
const light_spot = 2u;

/** What a Material Pass knows about the surface point it shades. */
struct SurfaceInput {
  position: vec3f,
  /** Interpolated and facing the viewer on a double-sided Material's back faces. */
  normal: vec3f,
  /** xyz, and w the bitangent sign. */
  tangent: vec4f,
  uv0: vec2f,
  /** Screen-space gradients of uv0, for icicle_texture::sample. */
  uv0_ddx: vec2f,
  uv0_ddy: vec2f,
  /** The second UV set and its gradients; zero where the Mesh has none. */
  uv1: vec2f,
  uv1_ddx: vec2f,
  uv1_ddy: vec2f,
  color: vec4f,
  /** Instance Pool slot. */
  instance: u32,
  front_facing: bool,
}

/** One light's contribution at a surface point. */
struct LightSample {
  /** Unit vector toward the light. */
  direction: vec3f,
  /** Linear, intensity and attenuation included, shadow not. */
  color: vec3f,
  /** 0 fully shadowed to 1 fully lit. */
  shadow: f32,
  kind: u32,
}

/** What a Material Pass knows about a vertex it places. */
struct VertexInput {
  /** World space, like normal. */
  position: vec3f,
  normal: vec3f,
  uv0: vec2f,
  color: vec4f,
  /** Instance Pool slot. */
  instance: u32,
}

/** OutlineExtent spaces, in the order of icicle.toon's outlineWidthMode. */
const outline_none = 0u;
/** Width in meters. */
const outline_world = 1u;
/** Width as a fraction of the screen height. */
const outline_screen = 2u;

/** How far the Hull Outline reaches out from a vertex along its Outline Normal. */
struct OutlineExtent {
  width: f32,
  space: u32,
}
`,
    "./gi.wesl": giModuleWesl,
    "./frame.wesl": /* wgsl */ `
var<private> elapsed: f32;

/** Seconds summed over every Step's dt, not wall-clock time, so Headless runs repeat exactly. */
fn time() -> f32 {
  return elapsed;
}

/** Set by the Material Pass before it calls any Shading Model. */
fn set_time(seconds: f32) {
  elapsed = seconds;
}
`,
    "./global_sdf.wesl": globalSdfWesl,
    "./pbr.wesl": /* wgsl */ `
import icicle_pbr_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
import icicle::gi::{irradiance, specular_indirect};
import icicle_texture::sample;

const pi = 3.14159265;

struct Surface {
  albedo: vec3f,
  alpha: f32,
  n: vec3f,
  metallic: f32,
  roughness: f32,
  emissive: vec3f,
  occlusion: f32,
}

/** Texture \`handle\` at the surface's UV set \`uv_set\`, 0 or 1, moved by the Material's UV scale and offset. */
fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let base = p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i) * i.color;
  // glTF packs roughness in green and metalness in blue.
  let mr = texel(p, p.metallic_roughness_texture, p.metallic_roughness_texture_tex_coord, i);
  var n = normalize(i.normal);
  if (p.normal_texture != 0u) {
    let t = normalize(i.tangent.xyz);
    let b = cross(n, t) * i.tangent.w;
    let m = (texel(p, p.normal_texture, p.normal_texture_tex_coord, i).xyz * 2.0 - 1.0) * vec3f(vec2f(p.normal_texture_scale), 1.0);
    n = normalize(t * m.x + b * m.y + n * m.z);
  }
  let occlusion = 1.0 + p.occlusion_strength * (texel(p, p.occlusion_texture, p.occlusion_texture_tex_coord, i).r - 1.0);
  return Surface(
    base.rgb,
    base.a,
    n,
    p.metallic_factor * mr.b,
    p.roughness_factor * mr.g,
    p.emissive_factor * texel(p, p.emissive_texture, p.emissive_texture_tex_coord, i).rgb,
    occlusion,
  );
}

fn f0(s: Surface) -> vec3f {
  return mix(vec3f(0.04), s.albedo, s.metallic);
}

/** GGX specular with height-correlated Smith visibility, plus Lambert diffuse. */
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let ndl = saturate(dot(s.n, l.direction));
  let ndv = max(dot(s.n, v), 1e-4);
  let h = normalize(l.direction + v);
  let ndh = saturate(dot(s.n, h));
  let a = max(s.roughness * s.roughness, 1e-3);
  let a2 = a * a;
  let k = ndh * ndh * (a2 - 1.0) + 1.0;
  let d = a2 / (pi * k * k);
  let vis = 0.5 / (ndl * sqrt(ndv * ndv * (1.0 - a2) + a2) + ndv * sqrt(ndl * ndl * (1.0 - a2) + a2) + 1e-5);
  let f = f0(s) + (1.0 - f0(s)) * pow(1.0 - saturate(dot(v, h)), 5.0);
  let diffuse = (1.0 - f) * (1.0 - s.metallic) * s.albedo / pi;
  return (diffuse + d * vis * f) * l.color * l.shadow * ndl;
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  let diffuse = s.albedo * (1.0 - s.metallic) * irradiance(s.n);
  return (diffuse + f0(s) * specular_indirect(reflect(-v, s.n), s.roughness)) * s.occlusion;
}

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(lit + s.emissive, s.alpha);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  return p.base_color_factor.a * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i).a * i.color.a;
}
`,
    "./unlit.wesl": /* wgsl */ `
import icicle_unlit_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
import icicle_texture::sample;

struct Surface {
  color: vec4f,
}

/** Texture \`handle\` at the surface's UV set \`uv_set\`, 0 or 1, moved by the Material's UV scale and offset. */
fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i) * i.color);
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  return vec3f(0.0);
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  return vec3f(0.0);
}

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return s.color;
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  return surface(p, i).color.a;
}
`,
    "./toon.wesl": /* wgsl */ `
import icicle_toon_params::Params;
import icicle::shading::{SurfaceInput, LightSample, VertexInput, OutlineExtent, light_directional};
import icicle::gi::irradiance;
import icicle_texture::sample;

struct Surface {
  base: vec3f,
  alpha: f32,
  shade: vec3f,
  n: vec3f,
  shading_shift: f32,
  toony: f32,
  receive_shadow: f32,
  gi_equalization: f32,
  emissive: vec3f,
  outline_color: vec3f,
  outline_lighting_mix: f32,
}

/** Texture \`handle\` at the surface's UV set \`uv_set\`, 0 or 1, moved by the Material's UV scale and offset. */
fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

// MToon leaves vertex colors out.
fn surface(p: Params, i: SurfaceInput) -> Surface {
  let base = p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i);
  return Surface(
    base.rgb,
    base.a,
    p.shade_color_factor * texel(p, p.shade_multiply_texture, p.shade_multiply_texture_tex_coord, i).rgb,
    normalize(i.normal),
    p.shading_shift_factor,
    p.shading_toony_factor,
    p.receive_shadow_factor,
    p.gi_equalization_factor,
    p.emissive_factor * texel(p, p.emissive_texture, p.emissive_texture_tex_coord, i).rgb,
    p.outline_color_factor,
    p.outline_lighting_mix_factor,
  );
}

/** MToon's blend from shade to base color; shadow pulls it toward the shade color, not to black. */
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let lo = -1.0 + s.toony;
  // MToon's linearstep, kept finite when a toony of 1 closes the band.
  let width = max(1.0 - s.toony - lo, 1e-5);
  let lit = saturate((dot(s.n, l.direction) + s.shading_shift - lo) / width);
  if (l.kind != light_directional) {
    return s.base * (lit * l.shadow) * l.color;
  }
  return mix(s.shade, s.base, lit * mix(1.0, l.shadow, s.receive_shadow)) * l.color;
}

/** GI blended toward the average of straight up and straight down, by giEqualizationFactor. */
fn indirect(s: Surface, v: vec3f) -> vec3f {
  let even = (irradiance(vec3f(0.0, 1.0, 0.0)) + irradiance(vec3f(0.0, -1.0, 0.0))) * 0.5;
  return mix(irradiance(s.n), even, s.gi_equalization) * s.base;
}

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(lit + s.emissive, s.alpha);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  return p.base_color_factor.a * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i).a;
}

// outlineWidthMode's values come in the order of the outline_* spaces.
fn outline_extent(p: Params, i: VertexInput) -> OutlineExtent {
  return OutlineExtent(p.outline_width_factor, p.outline_width_mode);
}

/** The outline color, lit by outlineLightingMixFactor. */
fn outline_color(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(s.outline_color * mix(vec3f(1.0), lit, s.outline_lighting_mix), 1.0);
}
`,
    "./position_only.wesl": /* wgsl */ `
import icicle_position_only_params::Params;
import icicle::shading::{SurfaceInput, LightSample};

struct Surface {
  unused: f32,
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(0.0);
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  return vec3f(0.0);
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  return vec3f(0.0);
}

/** Where a pass asks it for color, it stands in for a pipeline that failed: magenta. */
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(1.0, 0.0, 1.0, 1.0);
}
`,
  },
};

const unit = { min: 0, max: 1 };
/** A texture's `<texture>TexCoord` param, named as glTF's `texCoord`. */
const texCoord = (title: string) =>
  param(u32, { default: 0, min: 0, max: 1, title, doc: "The UV set the texture reads: 0 or 1." });
const map = (title: string) => param(texture, { title });
const baseColor = {
  baseColorFactor: param(vec4f.color(), {
    default: [1, 1, 1, 1],
    ...unit,
    title: "Base Color",
    doc: "Linear RGBA.",
  }),
  baseColorTexture: map("Base Color Map"),
  baseColorTextureTexCoord: texCoord("Base Color UV"),
};
const emissive = {
  emissiveFactor: param(vec3f.color(), {
    default: [0, 0, 0],
    min: 0,
    title: "Emissive",
    doc: "Linear RGB.",
  }),
  emissiveTexture: map("Emissive Map"),
  emissiveTextureTexCoord: texCoord("Emissive UV"),
};

/** Every texture the Shading Model reads by UV reads at `uv * uvScale + uvOffset`, on either UV set. */
const uvTransform = {
  uvScale: param(vec2f, {
    default: [1, 1],
    title: "UV Scale",
    doc: "Scales the UV of every UV-read texture.",
  }),
  uvOffset: param(vec2f, {
    default: [0, 0],
    title: "UV Offset",
    doc: "Added to the UV of every UV-read texture after uvScale.",
  }),
};
/** Version 2 added uvScale and uvOffset, whose defaults leave version 1 Materials as they were. */
const migrateFrom1 = { 1: (params: object) => params };

/** glTF metallic-roughness: params named as in glTF, with glTF's defaults. */
export const pbrShadingModel: DefinedShadingModel = defineShadingModel({
  id: "icicle.pbr",
  version: 2,
  migrate: migrateFrom1,
  shader: { library: icicleLibrary, module: "icicle::pbr" },
  schema: {
    ...baseColor,
    metallicFactor: param(f32, { default: 1, ...unit, title: "Metallic" }),
    roughnessFactor: param(f32, { default: 1, ...unit, title: "Roughness" }),
    metallicRoughnessTexture: map("Metal Rough"),
    metallicRoughnessTextureTexCoord: texCoord("Metal Rough UV"),
    normalTexture: map("Normal Map"),
    normalTextureTexCoord: texCoord("Normal UV"),
    normalTextureScale: param(f32, { default: 1, title: "Normal Scale" }),
    occlusionTexture: map("Occlusion Map"),
    occlusionTextureTexCoord: texCoord("Occlusion UV"),
    occlusionStrength: param(f32, { default: 1, ...unit, title: "Occlusion" }),
    ...emissive,
    ...uvTransform,
  },
  functions: ["coverage"],
});

/** Base color only, untouched by light. */
export const unlitShadingModel: DefinedShadingModel = defineShadingModel({
  id: "icicle.unlit",
  version: 2,
  migrate: migrateFrom1,
  shader: { library: icicleLibrary, module: "icicle::unlit" },
  schema: { ...baseColor, ...uvTransform },
  functions: ["coverage"],
});

const later = { evaluated: false } as const;
const rgb = { min: 0, max: 1, doc: "Linear RGB." };

/**
 * Toon shading as a superset of VRM MToon 1.0: MToon's params by MToon's names and defaults,
 * plus the engine's extensions; params it does not evaluate yet are stored and validated.
 */
export const toonShadingModel: DefinedShadingModel = defineShadingModel({
  id: "icicle.toon",
  version: 2,
  migrate: migrateFrom1,
  shader: { library: icicleLibrary, module: "icicle::toon" },
  schema: {
    ...baseColor,
    normalTexture: param(texture, { title: "Normal Map", ...later }),
    normalTextureTexCoord: param(u32, { default: 0, min: 0, max: 1, title: "Normal UV", ...later }),
    normalTextureScale: param(f32, { default: 1, title: "Normal Scale", ...later }),
    ...emissive,
    shadeColorFactor: param(vec3f.color(), { default: [0, 0, 0], ...rgb, title: "Shade Color" }),
    shadeMultiplyTexture: map("Shade Map"),
    shadeMultiplyTextureTexCoord: texCoord("Shade UV"),
    shadingShiftFactor: param(f32, { default: 0, title: "Shading Shift" }),
    shadingShiftTexture: param(texture, { title: "Shift Map", ...later }),
    shadingShiftTextureScale: param(f32, { default: 1, title: "Shift Scale", ...later }),
    shadingToonyFactor: param(f32, { default: 0.9, ...unit, title: "Toony" }),
    rampTexture: param(texture, {
      title: "Ramp Map",
      doc: "Replaces the shading blend per channel: mix(shade, base, ramp.rgb).",
      ...later,
    }),
    rampRow: param(u32, {
      default: 0,
      title: "Ramp Row",
      doc: "The row of rampTexture to read.",
      ...later,
    }),
    receiveShadowFactor: param(f32, {
      default: 1,
      ...unit,
      title: "Shadow Mix",
      doc: "How far cast shadow pulls the surface to its shade color.",
    }),
    giEqualizationFactor: param(f32, { default: 0.9, ...unit, title: "GI Equalization" }),
    matcapFactor: param(vec3f.color(), { default: [1, 1, 1], ...rgb, title: "Matcap", ...later }),
    matcapTexture: param(texture, { title: "Matcap Map", ...later }),
    parametricRimColorFactor: param(vec3f.color(), {
      default: [0, 0, 0],
      ...rgb,
      title: "Rim Color",
      ...later,
    }),
    parametricRimFresnelPowerFactor: param(f32, {
      default: 5,
      min: 0,
      title: "Rim Power",
      ...later,
    }),
    parametricRimLiftFactor: param(f32, { default: 0, title: "Rim Lift", ...later }),
    rimMultiplyTexture: param(texture, { title: "Rim Map", ...later }),
    rimLightingMixFactor: param(f32, { default: 1, ...unit, title: "Rim Lighting", ...later }),
    outlineWidthMode: param(enumOf("none", "worldCoordinates", "screenCoordinates"), {
      default: "none",
      title: "Outline Mode",
      doc: "worldCoordinates measures outlineWidthFactor in meters, screenCoordinates in screen heights.",
    }),
    outlineWidthFactor: param(f32, { default: 0, min: 0, title: "Outline Width" }),
    outlineWidthMultiplyTexture: param(texture, { title: "Outline Map", ...later }),
    outlineColorFactor: param(vec3f.color(), {
      default: [0, 0, 0],
      ...rgb,
      title: "Outline Color",
    }),
    outlineLightingMixFactor: param(f32, { default: 1, ...unit, title: "Outline Lighting" }),
    uvAnimationMaskTexture: param(texture, { title: "UV Anim Mask", ...later }),
    uvAnimationScrollXSpeedFactor: param(f32, { default: 0, title: "UV Scroll X", ...later }),
    uvAnimationScrollYSpeedFactor: param(f32, { default: 0, title: "UV Scroll Y", ...later }),
    uvAnimationRotationSpeedFactor: param(f32, { default: 0, title: "UV Rotation", ...later }),
    vertexColorMode: param(enumOf("ignore", "multiplyBase", "toonControl"), {
      default: "ignore",
      title: "Vertex Color",
      doc: "toonControl: R shifts the shading threshold (0 is always in shade), G scales the outline width.",
      ...later,
    }),
    faceShadowTexture: param(texture, {
      title: "Face Shadow",
      doc: "A Face Shadow Map.",
      ...later,
    }),
    faceShadowSoftnessFactor: param(f32, { default: 0, min: 0, title: "Face Softness", ...later }),
    ...uvTransform,
  },
  functions: ["coverage", "outline_extent", "outline_color"],
  participates: (pass, p) =>
    pass !== "icicle.outline" || (p.outlineWidthMode !== "none" && p.outlineWidthFactor > 0),
  outlineReach: (p) => ({
    world: p.outlineWidthMode === "worldCoordinates" ? p.outlineWidthFactor : 0,
    screen: p.outlineWidthMode === "screenCoordinates" ? p.outlineWidthFactor : 0,
  }),
});

/**
 * The program prepass and shadow share for Materials that neither deform nor alpha-test; drawn
 * with color, it is the error color of a Draw Bucket whose own pipeline failed.
 */
export const positionOnlyShadingModel: DefinedShadingModel = defineShadingModel({
  id: "icicle.positionOnly",
  version: 1,
  shader: { library: icicleLibrary, module: "icicle::position_only" },
  schema: {},
});
