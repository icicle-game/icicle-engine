using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Shaders;

namespace Icicle.Render.Materials;

/// <summary>Built-in <c>icicle</c> WESL library and the four core Shading Models (<c>pbr@2</c>, <c>unlit@2</c>, <c>toon@2</c>, <c>positionOnly@1</c>).</summary>
public static class BuiltInShadingModels
{
    public static readonly ShaderLibrary IcicleLibrary = new(
        "icicle",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./shading.wesl"] = """
const light_directional = 0u;
const light_point = 1u;
const light_spot = 2u;

struct SurfaceInput {
  position: vec3f,
  normal: vec3f,
  tangent: vec4f,
  uv0: vec2f,
  uv0_ddx: vec2f,
  uv0_ddy: vec2f,
  uv1: vec2f,
  uv1_ddx: vec2f,
  uv1_ddy: vec2f,
  color: vec4f,
  instance: u32,
  front_facing: bool,
}

struct LightSample {
  direction: vec3f,
  color: vec3f,
  shadow: f32,
  kind: u32,
}

// What a Decal lays over a surface. A Shading Model that Decals show on has a function `decal(s: Surface, d: DecalLayer) -> Surface`.
struct DecalLayer {
  // How much of the surface it hides, and how much of the surface's own normal.
  cover: f32,
  normal_cover: f32,
  base_color: vec3f,
  metallic: f32,
  normal: vec3f,
  roughness: f32,
  emissive: vec3f,
  occlusion: f32,
}

struct VertexInput {
  position: vec3f,
  normal: vec3f,
  uv0: vec2f,
  color: vec4f,
  instance: u32,
}

const outline_none = 0u;
const outline_world = 1u;
const outline_screen = 2u;

struct OutlineExtent {
  width: f32,
  space: u32,
}
""",
            ["./light.wesl"] = SceneLight.Wesl,
            ["./gi.wesl"] = DdgiBinding.GiModuleWesl,
            ["./frame.wesl"] = """
var<private> elapsed: f32;

fn time() -> f32 {
  return elapsed;
}

fn set_time(seconds: f32) {
  elapsed = seconds;
}
""",
            ["./global_sdf.wesl"] = DdgiBinding.GlobalSdfWesl,
            ["./pbr.wesl"] = """
import icicle_pbr_params::Params;
import icicle::shading::{SurfaceInput, LightSample, DecalLayer};
import icicle::gi::{irradiance, reflection, scatter, has_env};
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

fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let base = p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i) * i.color;
  let mr = texel(p, p.metallic_roughness_texture, p.metallic_roughness_texture_tex_coord, i);
  var n = normalize(i.normal);
  if (p.normal_texture != 0u) {
    let t = normalize(i.tangent.xyz);
    let b = cross(n, t) * i.tangent.w;
    let ns = texel(p, p.normal_texture, p.normal_texture_tex_coord, i).xyz;
    let raw_xy = ns.xy * 2.0 - 1.0;
    let raw_z = select(ns.z * 2.0 - 1.0, sqrt(max(1.0 - dot(raw_xy, raw_xy), 1e-6)), ns.z < 0.01);
    let m = vec3f(raw_xy * p.normal_texture_scale, raw_z);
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

fn decal(s: Surface, d: DecalLayer) -> Surface {
  return Surface(
    mix(s.albedo, d.base_color, d.cover),
    s.alpha,
    normalize(mix(s.n, d.normal, d.normal_cover)),
    mix(s.metallic, d.metallic, d.cover),
    mix(s.roughness, d.roughness, d.cover),
    mix(s.emissive, d.emissive, d.cover),
    mix(s.occlusion, d.occlusion, d.cover),
  );
}

fn f0(s: Surface) -> vec3f {
  return mix(vec3f(0.04), s.albedo, s.metallic);
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let ndl = dot(s.n, l.direction);
  if (ndl <= 0.0) { return vec3f(0.0); }
  let ndl_c = min(ndl, 1.0);
  let ndv = max(dot(s.n, v), 1e-4);
  let h = normalize(l.direction + v);
  let ndh = saturate(dot(s.n, h));
  let a = max(s.roughness * s.roughness, 1e-3);
  let a2 = a * a;
  let k = ndh * ndh * (a2 - 1.0) + 1.0;
  let d = a2 / (pi * k * k);
  let vis = 0.5 / (ndl_c * sqrt(ndv * ndv * (1.0 - a2) + a2) + ndv * sqrt(ndl_c * ndl_c * (1.0 - a2) + a2) + 1e-5);
  let base_f0 = f0(s);
  let x = clamp(1.0 - dot(v, h), 0.0, 1.0);
  let x2 = x * x;
  let f = base_f0 + (1.0 - base_f0) * (x2 * x2 * x);
  let diffuse = (1.0 - f) * (1.0 - s.metallic) * s.albedo / pi;
  @if(icicle_alpha_blend) let a_cov = saturate(s.alpha);
  @if(icicle_alpha_blend) return (diffuse * a_cov + d * vis * f * saturate(a_cov * 20.0)) * l.color * l.shadow * ndl_c;
  @if(!icicle_alpha_blend) return (diffuse + d * vis * f) * l.color * l.shadow * ndl_c;
}

fn env_brdf_approx(spec_f0: vec3f, roughness: f32, ndv: f32) -> vec3f {
  let c0 = vec4f(-1.0, -0.0275, -0.572, 0.022);
  let c1 = vec4f(1.0, 0.0425, 1.04, -0.04);
  let r = roughness * c0 + c1;
  let a004 = min(r.x * r.x, exp2(-9.28 * ndv)) * r.x + r.y;
  let ab = vec2f(-1.04, 1.04) * a004 + r.zw;
  return max(spec_f0 * ab.x + saturate(50.0 * spec_f0.g) * ab.y, vec3f(0.0));
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  let base_f0 = f0(s);
  let diffuse_irradiance = irradiance(s.n);
  @if(icicle_alpha_blend) let a_cov = saturate(s.alpha);
  @if(icicle_alpha_blend) let spec_mask = saturate(a_cov * 20.0);
  if (has_env()) {
    let ndv = saturate(dot(s.n, v));
    let brdf = env_brdf_approx(base_f0, s.roughness, ndv);
    let kd = (1.0 - min(brdf, vec3f(1.0))) * (1.0 - s.metallic);
    let diffuse = scatter(diffuse_irradiance, s.albedo * kd * s.occlusion);
    @if(icicle_alpha_blend) return diffuse * a_cov + reflection(s.n, v, s.roughness, brdf * spec_mask * s.occlusion);
    @if(!icicle_alpha_blend) return diffuse + reflection(s.n, v, s.roughness, brdf * s.occlusion);
  }
  let diffuse = scatter(diffuse_irradiance, s.albedo * (1.0 - s.metallic) * s.occlusion);
  @if(icicle_alpha_blend) return diffuse * a_cov + reflection(s.n, v, s.roughness, base_f0 * spec_mask * s.occlusion);
  @if(!icicle_alpha_blend) return diffuse + reflection(s.n, v, s.roughness, base_f0 * s.occlusion);
}

@if(!icicle_alpha_blend) fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(lit + s.emissive, s.alpha);
}
@if(icicle_alpha_blend) fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  let a_cov = saturate(s.alpha);
  let spec_mask = saturate(a_cov * 20.0);
  let base_f0 = f0(s);
  let ndv = saturate(dot(s.n, v));
  let x = 1.0 - ndv;
  let x2 = x * x;
  let fresnel = base_f0 + (1.0 - base_f0) * (x2 * x2 * x);
  let f_max = max(fresnel.r, max(fresnel.g, fresnel.b));
  let alpha_eff = saturate(a_cov + (1.0 - a_cov) * f_max * spec_mask);
  return vec4f(lit + s.emissive * a_cov, alpha_eff);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  return p.base_color_factor.a * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i).a * i.color.a;
}
""",
            ["./unlit.wesl"] = """
import icicle_unlit_params::Params;
import icicle::shading::{SurfaceInput, LightSample, DecalLayer};
import icicle_texture::sample;

struct Surface {
  color: vec4f,
}

fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i) * i.color);
}

fn decal(s: Surface, d: DecalLayer) -> Surface {
  return Surface(vec4f(mix(s.color.rgb, d.base_color, d.cover), s.color.a));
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
""",
            ["./toon.wesl"] = """
import icicle_toon_params::Params;
import icicle::shading::{SurfaceInput, LightSample, DecalLayer, VertexInput, OutlineExtent, light_directional};
import icicle::gi::{irradiance, scatter};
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

fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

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

// The shaded side of the Decal is as much darker as that of the surface.
fn decal(bare: Surface, d: DecalLayer) -> Surface {
  var s = bare;
  s.base = mix(bare.base, d.base_color, d.cover);
  s.shade = mix(bare.shade, d.base_color * min(bare.shade / max(bare.base, vec3f(1e-3)), vec3f(1.0)), d.cover);
  s.n = normalize(mix(bare.n, d.normal, d.normal_cover));
  s.emissive = mix(bare.emissive, d.emissive, d.cover);
  return s;
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let lo = -1.0 + s.toony;
  let width = max(1.0 - s.toony - lo, 1e-5);
  let lit = saturate((dot(s.n, l.direction) + s.shading_shift - lo) / width);
  if (l.kind != light_directional) {
    return s.base * (lit * l.shadow) * l.color;
  }
  return mix(s.shade, s.base, lit * mix(1.0, l.shadow, s.receive_shadow)) * l.color;
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  let even = (irradiance(vec3f(0.0, 1.0, 0.0)) + irradiance(vec3f(0.0, -1.0, 0.0))) * 0.5;
  return scatter(mix(irradiance(s.n), even, s.gi_equalization), s.base);
}

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(lit + s.emissive, s.alpha);
}

fn coverage(p: Params, i: SurfaceInput) -> f32 {
  return p.base_color_factor.a * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i).a;
}

fn outline_extent(p: Params, i: VertexInput) -> OutlineExtent {
  return OutlineExtent(p.outline_width_factor, p.outline_width_mode);
}

fn outline_color(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(s.outline_color * mix(vec3f(1.0), lit, s.outline_lighting_mix), 1.0);
}
""",
            ["./position_only.wesl"] = """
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

fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  return vec4f(1.0, 0.0, 1.0, 1.0);
}
""",
        });

    private static readonly IReadOnlyDictionary<int, MaterialParamsMigration> MigrateFrom1 =
        new Dictionary<int, MaterialParamsMigration> { [1] = p => p };

    private static KeyValuePair<string, MaterialField> Kv(string k, MaterialField v) => new(k, v);

    private static MaterialField TexCoord(string title, bool evaluated = true) =>
        MaterialSchema.Param(FieldSchema.U32, new ParamOptions
        {
            Default = JsonValue.Create(0),
            Min = 0,
            Max = 1,
            Title = title,
            Doc = "The UV set the texture reads: 0 or 1.",
            Evaluated = evaluated,
        });

    private static MaterialField Map(string title, string? doc = null, bool evaluated = true) =>
        MaterialSchema.Param(MaterialField.Texture, new ParamOptions
        {
            Title = title,
            Doc = doc,
            Evaluated = evaluated,
        });

    private static KeyValuePair<string, MaterialField>[] BaseColorFields() =>
    [
        Kv("baseColorFactor", MaterialSchema.Param(FieldSchema.Vec4f.Color(), new ParamOptions
        {
            Default = MaterialSchema.Vec(1, 1, 1, 1),
            Min = 0,
            Max = 1,
            Title = "Base Color",
            Doc = "Linear RGBA.",
        })),
        Kv("baseColorTexture", Map("Base Color Map")),
        Kv("baseColorTextureTexCoord", TexCoord("Base Color UV")),
    ];

    private static KeyValuePair<string, MaterialField>[] EmissiveFields() =>
    [
        Kv("emissiveFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions
        {
            Default = MaterialSchema.Vec(0, 0, 0),
            Min = 0,
            Title = "Emissive",
            Doc = "Linear RGB.",
        })),
        Kv("emissiveTexture", Map("Emissive Map")),
        Kv("emissiveTextureTexCoord", TexCoord("Emissive UV")),
    ];

    private static KeyValuePair<string, MaterialField>[] UvTransformFields() =>
    [
        Kv("uvScale", MaterialSchema.Param(FieldSchema.Vec2f, new ParamOptions
        {
            Default = MaterialSchema.Vec(1, 1),
            Title = "UV Scale",
            Doc = "Scales the UV of every UV-read texture.",
        })),
        Kv("uvOffset", MaterialSchema.Param(FieldSchema.Vec2f, new ParamOptions
        {
            Default = MaterialSchema.Vec(0, 0),
            Title = "UV Offset",
            Doc = "Added to the UV of every UV-read texture after uvScale.",
        })),
    ];

    public static readonly ShadingModelDefinition Pbr = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.pbr",
        Version = 2,
        Migrate = MigrateFrom1,
        Shader = new ShadingModelShader(IcicleLibrary, "icicle::pbr"),
        Schema =
        [
            .. BaseColorFields(),
            Kv("metallicFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Metallic" })),
            Kv("roughnessFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Roughness" })),
            Kv("metallicRoughnessTexture", Map("Metal Rough")),
            Kv("metallicRoughnessTextureTexCoord", TexCoord("Metal Rough UV")),
            Kv("normalTexture", Map("Normal Map")),
            Kv("normalTextureTexCoord", TexCoord("Normal UV")),
            Kv("normalTextureScale", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Title = "Normal Scale" })),
            Kv("occlusionTexture", Map("Occlusion Map")),
            Kv("occlusionTextureTexCoord", TexCoord("Occlusion UV")),
            Kv("occlusionStrength", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Occlusion" })),
            .. EmissiveFields(),
            .. UvTransformFields(),
        ],
        Functions = ["coverage", "decal"],
    });

    public static readonly ShadingModelDefinition Unlit = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.unlit",
        Version = 2,
        Migrate = MigrateFrom1,
        Shader = new ShadingModelShader(IcicleLibrary, "icicle::unlit"),
        Schema = [.. BaseColorFields(), .. UvTransformFields()],
        Functions = ["coverage", "decal"],
    });

    public static readonly ShadingModelDefinition Toon = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.toon",
        Version = 2,
        Migrate = MigrateFrom1,
        Shader = new ShadingModelShader(IcicleLibrary, "icicle::toon"),
        Schema =
        [
            .. BaseColorFields(),
            Kv("normalTexture", Map("Normal Map", evaluated: false)),
            Kv("normalTextureTexCoord", TexCoord("Normal UV", evaluated: false)),
            Kv("normalTextureScale", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Title = "Normal Scale", Evaluated = false })),
            .. EmissiveFields(),
            Kv("shadeColorFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions { Default = MaterialSchema.Vec(0, 0, 0), Min = 0, Max = 1, Doc = "Linear RGB.", Title = "Shade Color" })),
            Kv("shadeMultiplyTexture", Map("Shade Map")),
            Kv("shadeMultiplyTextureTexCoord", TexCoord("Shade UV")),
            Kv("shadingShiftFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Title = "Shading Shift" })),
            Kv("shadingShiftTexture", Map("Shift Map", evaluated: false)),
            Kv("shadingShiftTextureScale", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Title = "Shift Scale", Evaluated = false })),
            Kv("shadingToonyFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.9), Min = 0, Max = 1, Title = "Toony" })),
            Kv("rampTexture", Map("Ramp Map", "Replaces the shading blend per channel: mix(shade, base, ramp.rgb).", evaluated: false)),
            Kv("rampRow", MaterialSchema.Param(FieldSchema.U32, new ParamOptions { Default = JsonValue.Create(0), Title = "Ramp Row", Doc = "The row of rampTexture to read.", Evaluated = false })),
            Kv("receiveShadowFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Shadow Mix", Doc = "How far cast shadow pulls the surface to its shade color." })),
            Kv("giEqualizationFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.9), Min = 0, Max = 1, Title = "GI Equalization" })),
            Kv("matcapFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions { Default = MaterialSchema.Vec(1, 1, 1), Min = 0, Max = 1, Doc = "Linear RGB.", Title = "Matcap", Evaluated = false })),
            Kv("matcapTexture", Map("Matcap Map", evaluated: false)),
            Kv("parametricRimColorFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions { Default = MaterialSchema.Vec(0, 0, 0), Min = 0, Max = 1, Doc = "Linear RGB.", Title = "Rim Color", Evaluated = false })),
            Kv("parametricRimFresnelPowerFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(5.0), Min = 0, Title = "Rim Power", Evaluated = false })),
            Kv("parametricRimLiftFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Title = "Rim Lift", Evaluated = false })),
            Kv("rimMultiplyTexture", Map("Rim Map", evaluated: false)),
            Kv("rimLightingMixFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Rim Lighting", Evaluated = false })),
            Kv("outlineWidthMode", MaterialSchema.Param(FieldSchema.EnumOf("none", "worldCoordinates", "screenCoordinates"), new ParamOptions
            {
                Default = JsonValue.Create("none"),
                Title = "Outline Mode",
                Doc = "worldCoordinates measures outlineWidthFactor in meters, screenCoordinates in screen heights.",
            })),
            Kv("outlineWidthFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Min = 0, Title = "Outline Width" })),
            Kv("outlineWidthMultiplyTexture", Map("Outline Map", evaluated: false)),
            Kv("outlineColorFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions { Default = MaterialSchema.Vec(0, 0, 0), Min = 0, Max = 1, Doc = "Linear RGB.", Title = "Outline Color" })),
            Kv("outlineLightingMixFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(1.0), Min = 0, Max = 1, Title = "Outline Lighting" })),
            Kv("uvAnimationMaskTexture", Map("UV Anim Mask", evaluated: false)),
            Kv("uvAnimationScrollXSpeedFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Title = "UV Scroll X", Evaluated = false })),
            Kv("uvAnimationScrollYSpeedFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Title = "UV Scroll Y", Evaluated = false })),
            Kv("uvAnimationRotationSpeedFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Title = "UV Rotation", Evaluated = false })),
            Kv("vertexColorMode", MaterialSchema.Param(FieldSchema.EnumOf("ignore", "multiplyBase", "toonControl"), new ParamOptions
            {
                Default = JsonValue.Create("ignore"),
                Title = "Vertex Color",
                Doc = "toonControl: R shifts the shading threshold (0 is always in shade), G scales the outline width.",
                Evaluated = false,
            })),
            Kv("faceShadowTexture", Map("Face Shadow", "A Face Shadow Map.", evaluated: false)),
            Kv("faceShadowSoftnessFactor", MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(0.0), Min = 0, Title = "Face Softness", Evaluated = false })),
            .. UvTransformFields(),
        ],
        Functions = ["coverage", "decal", "outline_extent", "outline_color"],
        Participates = (pass, p) =>
        {
            if (pass != "icicle.outline") return true;
            var mode = p.TryGetValue("outlineWidthMode", out var mn) && mn is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : "none";
            var width = p.TryGetValue("outlineWidthFactor", out var wn) && wn is JsonValue wv && wv.TryGetValue<double>(out var wd) ? wd : 0.0;
            return mode != "none" && width > 0.0;
        },
        OutlineReach = p =>
        {
            var mode = p.TryGetValue("outlineWidthMode", out var mn) && mn is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : "none";
            var width = p.TryGetValue("outlineWidthFactor", out var wn) && wn is JsonValue wv && wv.TryGetValue<double>(out var wd) ? (float)wd : 0f;
            return new OutlineReach(
                mode == "worldCoordinates" ? width : 0f,
                mode == "screenCoordinates" ? width : 0f);
        },
    });

    public static readonly ShadingModelDefinition PositionOnly = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.positionOnly",
        Version = 1,
        Shader = new ShadingModelShader(IcicleLibrary, "icicle::position_only"),
        Schema = [],
    });

    public static readonly IReadOnlyList<ShadingModelDefinition> All = [Pbr, Unlit, Toon, PositionOnly];
}
