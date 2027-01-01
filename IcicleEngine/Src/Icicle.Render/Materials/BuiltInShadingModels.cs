using System.Text.Json.Nodes;
using Icicle.Core;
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
  // How far it is on the surface to the next pixel to the right, and below: for textures that are laid out in the world.
  position_ddx: vec3f,
  position_ddy: vec3f,
  // What the MeshRenderer of the object says: for one that differs from others with the same material.
  number: u32,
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

// What a surface lets through of the picture behind it. A Shading Model with a part "transmission" has a function
// `transmission(s: Surface, v: vec3f, scale: f32) -> Transmission`, which materials with the alpha mode "blend" that use the part are drawn with.
struct Transmission {
  // From the surface to where the ray leaves the body again, in meters.
  path: vec3f,
  // 0 shows it as it is, 1 as blurred as it gets.
  blur: f32,
  tint: vec3f,
}

// What a body of water or the like shows of the picture behind it, and the light it sends itself. A Shading Model with a function
// `through(s: Surface, i: SurfaceInput, v: vec3f, seen: vec3f, mirrored: vec4f) -> Through` is given the way in meters from the
// surface to what one sees through it, and what lies in the direction that its function `mirror(s: Surface, v: vec3f) -> vec3f` names:
// the color, and in alpha how surely one sees it there. It needs the part "transmission", of which only the path counts: how far the
// view is bent aside for each meter that lies between the surface and what one sees.
struct Through {
  left: vec3f,
  light: vec3f,
}

// `origin` is where the origin of the mesh is in the world, and `vanish` how many meters from the camera the instance is drawn no more, 0
// for one that always is; only `deform` has them.
struct VertexInput {
  position: vec3f,
  normal: vec3f,
  uv0: vec2f,
  color: vec4f,
  instance: u32,@if(icicle_deform) origin: vec3f,@if(icicle_deform) vanish: f32,
}

// The air around the origin of the mesh: the wind along X and Z in meters per second, from 0 to 1 how much it comes in gusts, and the
// way along X and Z that somebody who walks past pushes things, about 1 long next to them.
struct Air {
  wind: vec2f,
  gusts: f32,
  push: vec2f,
}

@if(icicle_deform) var<private> at_air: Air;
@if(icicle_deform) fn air() -> Air { return at_air; }
@if(icicle_deform) fn set_air(now: Air) { at_air = now; }

// Where the camera is, or the light whose shadow is drawn.
@if(icicle_eye) var<private> at_eye: vec3f;
@if(icicle_eye) fn eye() -> vec3f { return at_eye; }
@if(icicle_eye) fn set_eye(at: vec3f) { at_eye = at; }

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
import icicle::shading::{SurfaceInput, LightSample, DecalLayer, Transmission};
@if(icicle_deform) import icicle::shading::{VertexInput, eye, air};
@if(icicle_deform) import icicle::frame::time;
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
  // What it reflects straight on and from the side where it is no metal.
  @if(icicle_pbr_specular) dielectric_f0: vec3f,
  @if(icicle_pbr_specular) dielectric_f90: f32,
  // The direction its reflections are stretched in, the one across it, and how much.
  @if(icicle_pbr_anisotropy) t: vec3f,
  @if(icicle_pbr_anisotropy) b: vec3f,
  @if(icicle_pbr_anisotropy) anisotropy: f32,
  @if(icicle_pbr_sheen) sheen_color: vec3f,
  @if(icicle_pbr_sheen) sheen_roughness: f32,
  @if(icicle_pbr_clearcoat) coat: f32,
  @if(icicle_pbr_clearcoat) coat_roughness: f32,
  @if(icicle_pbr_clearcoat) coat_n: vec3f,
  // The share of the light that is not mirrored which goes through instead of being scattered, and what it goes through:
  // how thick the body is, and how much of each color is left after a meter of it.
  @if(icicle_pbr_transmission) transmitted: f32,
  @if(icicle_pbr_transmission) ior: f32,
  @if(icicle_pbr_transmission) thickness: f32,
  // What a meter of the body takes of the light, as the exponent of e.
  @if(icicle_pbr_transmission) absorbed: vec3f,
  // The color of light that shines through from behind.
  @if(icicle_pbr_translucency) through: vec3f,
}

// A plant leans with the wind and away from who walks past, the more the higher up, and shrinks into the ground where it vanishes.
@if(icicle_deform) fn deform(p: Params, i: VertexInput) -> vec3f {
  let up = i.position - i.origin;
  let now = air();
  let speed = length(now.wind);
  let along = now.wind / max(speed, 1e-4);
  // Gusts run over the field with the wind.
  let row = dot(i.origin.xz, along);
  let beside = dot(i.origin.xz, vec2f(-along.y, along.x));
  let gust = 0.5 + 0.5 * sin(0.45 * row - (0.6 + 0.25 * speed) * time() + 1.3 * sin(0.21 * beside + 0.11 * row));
  let force = saturate(speed / 12.0);
  let tremble = 0.18 * sqrt(force) * sin((3.0 + 0.4 * speed) * time() + dot(i.position.xz, vec2f(7.3, 9.1)) + 3.0 * up.y);
  let lean = along * (force * mix(1.0, 1.5 * gust, now.gusts) + tremble) + vec2f(-along.y, along.x) * 0.5 * tremble;
  let give = saturate(up.y / max(p.wind_height, 1e-3));
  let aside = p.wind_sway * give * give * (lean + 1.6 * now.push / max(length(now.push), 1.0));
  // It bends and does not stretch.
  let down = min(dot(aside, aside) / max(2.0 * up.y, 1e-3), 0.5 * length(aside));
  let stands = select(1.0, saturate(5.0 - 5.0 * distance(eye(), i.origin) / max(i.vanish, 1e-3)), i.vanish > 0.0);
  return (up + vec3f(aside.x, -down, aside.y)) * stands - up;
}

// From 0 to 1, smooth, about `p` apart by one.
@if(icicle_pbr_variation) fn patches(p: vec2f) -> f32 {
  let cell = floor(p);
  let t = fract(p);
  let s = t * t * (3.0 - 2.0 * t);
  let h = fract(sin(vec4f(0.0, 1.0, 0.0, 1.0) * 127.1 + vec4f(0.0, 0.0, 1.0, 1.0) * 311.7 + dot(cell - 289.0 * floor(cell / 289.0), vec2f(127.1, 311.7))) * 43758.5453);
  return mix(mix(h.x, h.y, s.x), mix(h.z, h.w, s.x), s.y);
}

fn texel(p: Params, handle: u32, uv_set: u32, i: SurfaceInput) -> vec4f {
  let second = uv_set == 1u;
  let uv = select(i.uv0, i.uv1, second) * p.uv_scale + p.uv_offset;
  return sample(handle, uv, select(i.uv0_ddx, i.uv1_ddx, second) * p.uv_scale, select(i.uv0_ddy, i.uv1_ddy, second) * p.uv_scale);
}

fn mapped_normal(p: Params, handle: u32, uv_set: u32, scale: f32, i: SurfaceInput) -> vec3f {
  let n = normalize(i.normal);
  // A mesh without tangents has none to turn the normal by.
  if (handle == 0u || all(i.tangent.xyz == vec3f(0.0))) { return n; }
  let t = normalize(i.tangent.xyz);
  let b = cross(n, t) * i.tangent.w;
  let ns = texel(p, handle, uv_set, i).xyz;
  let raw_xy = ns.xy * 2.0 - 1.0;
  let raw_z = select(ns.z * 2.0 - 1.0, sqrt(max(1.0 - dot(raw_xy, raw_xy), 1e-6)), ns.z < 0.01);
  let m = vec3f(raw_xy * scale, raw_z);
  return normalize(t * m.x + b * m.y + n * m.z);
}

// A surface without a coat, sheen or a direction, that reflects like most plastics.
fn plain_surface(albedo: vec3f, n: vec3f, metallic: f32, roughness: f32) -> Surface {
  var s: Surface;
  s.albedo = albedo;
  s.alpha = 1.0;
  s.n = n;
  s.metallic = metallic;
  s.roughness = roughness;
  s.occlusion = 1.0;
  @if(icicle_pbr_specular) s.dielectric_f0 = vec3f(0.04);
  @if(icicle_pbr_specular) s.dielectric_f90 = 1.0;
  @if(icicle_pbr_anisotropy) s.t = normalize(cross(n, select(vec3f(0.0, 1.0, 0.0), vec3f(1.0, 0.0, 0.0), abs(n.y) > 0.9)));
  @if(icicle_pbr_anisotropy) s.b = cross(n, s.t);
  @if(icicle_pbr_clearcoat) s.coat_n = n;
  return s;
}

fn surface(p: Params, i: SurfaceInput) -> Surface {
  let base = p.base_color_factor * texel(p, p.base_color_texture, p.base_color_texture_tex_coord, i) * i.color;
  let mr = texel(p, p.metallic_roughness_texture, p.metallic_roughness_texture_tex_coord, i);
  var s = plain_surface(
    base.rgb,
    mapped_normal(p, p.normal_texture, p.normal_texture_tex_coord, p.normal_texture_scale, i),
    p.metallic_factor * mr.b,
    p.roughness_factor * mr.g,
  );
  // Fresh here and dry there, in patches of a few meters and of a step.
  @if(icicle_pbr_variation) {
    let dry = 0.6 * patches(i.position.xz * 0.16) + 0.4 * patches(i.position.zx * 1.3 + 17.0);
    s.albedo *= mix(vec3f(1.0), mix(vec3f(0.66, 0.86, 0.62), vec3f(1.5, 1.22, 0.72), smoothstep(0.2, 0.85, dry)), p.variation_factor);
  }
  @if(icicle_pbr_translucency) s.through = s.albedo * p.translucency_factor;
  s.alpha = base.a;
  s.emissive = p.emissive_factor * texel(p, p.emissive_texture, p.emissive_texture_tex_coord, i).rgb;
  s.occlusion = 1.0 + p.occlusion_strength * (texel(p, p.occlusion_texture, p.occlusion_texture_tex_coord, i).r - 1.0);
  @if(icicle_pbr_specular) {
    let straight = (p.ior - 1.0) / (p.ior + 1.0);
    let color = p.specular_color_factor * texel(p, p.specular_color_texture, p.specular_color_texture_tex_coord, i).rgb;
    s.dielectric_f90 = p.specular_factor * texel(p, p.specular_texture, p.specular_texture_tex_coord, i).a;
    s.dielectric_f0 = min(straight * straight * color, vec3f(1.0)) * s.dielectric_f90;
  }
  @if(icicle_pbr_anisotropy) {
    let along = i.tangent.xyz - s.n * dot(s.n, i.tangent.xyz);
    if (dot(along, along) > 1e-8) {
      let t = normalize(along);
      let b = cross(s.n, t) * i.tangent.w;
      let m = texel(p, p.anisotropy_texture, p.anisotropy_texture_tex_coord, i).xyz;
      let drawn = m.xy * 2.0 - 1.0;
      let dir = select(vec2f(1.0, 0.0), normalize(drawn), p.anisotropy_texture != 0u && dot(drawn, drawn) > 1e-4);
      let turn = vec2f(cos(p.anisotropy_rotation), sin(p.anisotropy_rotation));
      s.t = t * (dir.x * turn.x - dir.y * turn.y) + b * (dir.x * turn.y + dir.y * turn.x);
      s.b = cross(s.n, s.t);
      s.anisotropy = p.anisotropy_strength * m.z;
    }
  }
  @if(icicle_pbr_sheen) {
    s.sheen_color = p.sheen_color_factor * texel(p, p.sheen_color_texture, p.sheen_color_texture_tex_coord, i).rgb;
    s.sheen_roughness = p.sheen_roughness_factor * texel(p, p.sheen_roughness_texture, p.sheen_roughness_texture_tex_coord, i).a;
  }
  @if(icicle_pbr_clearcoat) {
    s.coat = p.clearcoat_factor * texel(p, p.clearcoat_texture, p.clearcoat_texture_tex_coord, i).r;
    s.coat_roughness = p.clearcoat_roughness_factor * texel(p, p.clearcoat_roughness_texture, p.clearcoat_roughness_texture_tex_coord, i).g;
    s.coat_n = mapped_normal(p, p.clearcoat_normal_texture, p.clearcoat_normal_texture_tex_coord, p.clearcoat_normal_texture_scale, i);
  }
  @if(icicle_pbr_transmission) {
    s.transmitted = p.transmission_factor * texel(p, p.transmission_texture, p.transmission_texture_tex_coord, i).r;
    s.ior = max(p.ior, 1.0);
    s.thickness = p.thickness_factor * texel(p, p.thickness_texture, p.thickness_texture_tex_coord, i).g;
    if (p.attenuation_distance > 0.0) { s.absorbed = -log(max(p.attenuation_color, vec3f(1e-9))) / max(p.attenuation_distance, 1e-6); }
  }
  return s;
}

// A Decal lies on the surface, under its coat.
fn decal(bare: Surface, d: DecalLayer) -> Surface {
  var s = bare;
  s.albedo = mix(bare.albedo, d.base_color, d.cover);
  s.n = normalize(mix(bare.n, d.normal, d.normal_cover));
  s.metallic = mix(bare.metallic, d.metallic, d.cover);
  s.roughness = mix(bare.roughness, d.roughness, d.cover);
  s.emissive = mix(bare.emissive, d.emissive, d.cover);
  s.occlusion = mix(bare.occlusion, d.occlusion, d.cover);
  @if(icicle_pbr_specular) s.dielectric_f0 = mix(bare.dielectric_f0, vec3f(0.04), d.cover);
  @if(icicle_pbr_specular) s.dielectric_f90 = mix(bare.dielectric_f90, 1.0, d.cover);
  @if(icicle_pbr_anisotropy) s.t = normalize(bare.t - s.n * dot(s.n, bare.t));
  @if(icicle_pbr_anisotropy) s.b = cross(s.n, s.t);
  @if(icicle_pbr_anisotropy) s.anisotropy = bare.anisotropy * (1.0 - d.cover);
  @if(icicle_pbr_sheen) s.sheen_color = bare.sheen_color * (1.0 - d.cover);
  @if(icicle_pbr_transmission) s.transmitted = bare.transmitted * (1.0 - d.cover);
  return s;
}

fn pow5(x: f32) -> f32 {
  let x2 = x * x;
  return x2 * x2 * x;
}

fn max3(c: vec3f) -> f32 {
  return max(c.r, max(c.g, c.b));
}

@if(!icicle_pbr_specular) fn f0(s: Surface) -> vec3f {
  return mix(vec3f(0.04), s.albedo, s.metallic);
}
@if(icicle_pbr_specular) fn f0(s: Surface) -> vec3f {
  return mix(s.dielectric_f0, s.albedo, s.metallic);
}

@if(!icicle_pbr_specular) fn f90(s: Surface) -> f32 {
  return 1.0;
}
@if(icicle_pbr_specular) fn f90(s: Surface) -> f32 {
  return mix(s.dielectric_f90, 1.0, s.metallic);
}

// How much of the light that a surface reflects at `x` it does not scatter.
@if(!icicle_pbr_specular) fn not_reflected(s: Surface, reflected: vec3f, x: f32) -> vec3f {
  return 1.0 - reflected;
}
@if(icicle_pbr_specular) fn not_reflected(s: Surface, reflected: vec3f, x: f32) -> vec3f {
  return vec3f(1.0 - max3(s.dielectric_f0 + (s.dielectric_f90 - s.dielectric_f0) * x));
}

// GGX: the share of the microfacets that mirror l to v, times how many of them are in sight.
fn ggx(n: vec3f, h: vec3f, a: f32, ndl: f32, ndv: f32) -> f32 {
  let ndh = saturate(dot(n, h));
  let a2 = a * a;
  let k = ndh * ndh * (a2 - 1.0) + 1.0;
  let d = a2 / (pi * k * k);
  let vis = 0.5 / (ndl * sqrt(ndv * ndv * (1.0 - a2) + a2) + ndv * sqrt(ndl * ndl * (1.0 - a2) + a2) + 1e-5);
  return d * vis;
}

@if(icicle_pbr_anisotropy) fn stretched_ggx(s: Surface, l: vec3f, v: vec3f, h: vec3f, a: f32, ndl: f32, ndv: f32) -> f32 {
  let at = mix(a, 1.0, s.anisotropy * s.anisotropy);
  let f = vec3f(a * dot(s.t, h), at * dot(s.b, h), at * a * dot(s.n, h));
  let w2 = at * a / max(dot(f, f), 1e-12);
  let d = at * a * w2 * w2 / pi;
  let from_eye = length(vec3f(at * dot(s.t, v), a * dot(s.b, v), ndv));
  let from_light = length(vec3f(at * dot(s.t, l), a * dot(s.b, l), ndl));
  return d * 0.5 / (ndl * from_eye + ndv * from_light + 1e-5);
}

// Charlie: fibres that stand up from the cloth.
@if(icicle_pbr_sheen) fn charlie(s: Surface, h: vec3f, ndl: f32, ndv: f32) -> f32 {
  let r = max(s.sheen_roughness, 0.1);
  let a = r * r;
  let ndh = saturate(dot(s.n, h));
  let d = (2.0 + 1.0 / a) * pow(max(1.0 - ndh * ndh, 0.0078125), 0.5 / a) / (2.0 * pi);
  return d * saturate(1.0 / (4.0 * (ndl + ndv - ndl * ndv)));
}

// The share of an even light that such cloth throws back: a fit to the sum of `charlie` over the hemisphere, off by 0.034 at most.
@if(icicle_pbr_sheen) fn sheen_share(s: Surface, ndv: f32) -> f32 {
  let q = 1.0 / (max(s.sheen_roughness, 0.1) + 0.05);
  return exp(min(0.0, -1.03 + 0.485 * q - 0.03 * q * q + ndv * (-0.217 - 1.078 * q - 0.094 * q * q)));
}

@if(icicle_pbr_clearcoat) fn coat_reflects(s: Surface, v: vec3f) -> f32 {
  return s.coat * (0.04 + 0.96 * pow5(1.0 - saturate(abs(dot(s.coat_n, v)))));
}

// The share of the light on the base that the layers on it let through.
fn under_layers(s: Surface, v: vec3f) -> f32 {
  var share = 1.0;
  @if(icicle_pbr_sheen) share *= 1.0 - max3(s.sheen_color) * sheen_share(s, max(dot(s.n, v), 1e-4));
  @if(icicle_pbr_clearcoat) share *= 1.0 - coat_reflects(s, v);
  return share;
}

// The share of the light that is neither mirrored nor taken by metal which the surface scatters.
@if(!(icicle_pbr_transmission && icicle_alpha_blend)) fn scatters(s: Surface) -> f32 {
  return 1.0 - s.metallic;
}
@if(icicle_pbr_transmission && icicle_alpha_blend) fn scatters(s: Surface) -> f32 {
  return (1.0 - s.metallic) * (1.0 - s.transmitted);
}

fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  var lit = base_direct(s, l, v);
  @if(icicle_pbr_clearcoat) lit += coat_direct(s, l, v);
  @if(icicle_pbr_translucency) lit += light_through(s, l, v);
  return lit;
}

@if(icicle_pbr_clearcoat) fn coat_direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let ndl = min(dot(s.coat_n, l.direction), 1.0);
  if (ndl <= 0.0) { return vec3f(0.0); }
  let a = max(s.coat_roughness * s.coat_roughness, 1e-3);
  var mirrored = coat_reflects(s, v) * ggx(s.coat_n, normalize(l.direction + v), a, ndl, max(dot(s.coat_n, v), 1e-4));
  @if(icicle_alpha_blend) mirrored *= saturate(s.alpha * 20.0);
  return mirrored * l.color * l.shadow * ndl;
}

// Light from behind: what the other side scatters, and most of it straight on, toward an eye that looks at the light.
@if(icicle_pbr_translucency) fn light_through(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let on = saturate(-dot(v, l.direction));
  return s.through / pi * l.color * l.shadow * (0.35 * saturate(-dot(s.n, l.direction)) + 1.6 * on * on * on);
}

fn base_direct(s: Surface, l: LightSample, v: vec3f) -> vec3f {
  let ndl = dot(s.n, l.direction);
  if (ndl <= 0.0) { return vec3f(0.0); }
  let ndl_c = min(ndl, 1.0);
  let ndv = max(dot(s.n, v), 1e-4);
  let h = normalize(l.direction + v);
  let a = max(s.roughness * s.roughness, 1e-3);
  @if(!icicle_pbr_anisotropy) let mirrored = ggx(s.n, h, a, ndl_c, ndv);
  @if(icicle_pbr_anisotropy) let mirrored = stretched_ggx(s, l.direction, v, h, a, ndl_c, ndv);
  let base_f0 = f0(s);
  let x = pow5(clamp(1.0 - dot(v, h), 0.0, 1.0));
  let f = base_f0 + (f90(s) - base_f0) * x;
  var diffuse = not_reflected(s, f, x) * scatters(s) * s.albedo / pi;
  var specular = mirrored * f;
  @if(icicle_pbr_sheen || icicle_pbr_clearcoat) {
    let share = under_layers(s, v);
    diffuse *= share;
    specular *= share;
  }
  @if(icicle_pbr_sheen) {
    var cloth = s.sheen_color * charlie(s, h, ndl_c, ndv);
    @if(icicle_pbr_clearcoat) cloth *= 1.0 - coat_reflects(s, v);
    diffuse += cloth;
  }
  @if(icicle_alpha_blend) let a_cov = saturate(s.alpha);
  @if(icicle_alpha_blend) return (diffuse * a_cov + specular * saturate(a_cov * 20.0)) * l.color * l.shadow * ndl_c;
  @if(!icicle_alpha_blend) return (diffuse + specular) * l.color * l.shadow * ndl_c;
}

fn env_brdf_approx(spec_f0: vec3f, spec_f90: f32, roughness: f32, ndv: f32) -> vec3f {
  let c0 = vec4f(-1.0, -0.0275, -0.572, 0.022);
  let c1 = vec4f(1.0, 0.0425, 1.04, -0.04);
  let r = roughness * c0 + c1;
  let a004 = min(r.x * r.x, exp2(-9.28 * ndv)) * r.x + r.y;
  let ab = vec2f(-1.04, 1.04) * a004 + r.zw;
  return max(spec_f0 * ab.x + spec_f90 * ab.y, vec3f(0.0));
}

fn indirect(s: Surface, v: vec3f) -> vec3f {
  let base_f0 = f0(s);
  let ndv = saturate(dot(s.n, v));
  let diffuse_irradiance = irradiance(s.n);
  var weight = base_f0;
  var kd = vec3f(scatters(s));
  if (has_env()) {
    @if(!icicle_pbr_specular) weight = env_brdf_approx(base_f0, saturate(50.0 * base_f0.g), s.roughness, ndv);
    @if(!icicle_pbr_specular) kd = (1.0 - min(weight, vec3f(1.0))) * scatters(s);
    @if(icicle_pbr_specular) weight = env_brdf_approx(base_f0, f90(s), s.roughness, ndv);
    @if(icicle_pbr_specular) kd = vec3f((1.0 - min(max3(env_brdf_approx(s.dielectric_f0, s.dielectric_f90, s.roughness, ndv)), 1.0)) * scatters(s));
  }
  @if(icicle_alpha_blend) let a_cov = saturate(s.alpha);
  @if(icicle_alpha_blend) let spec_mask = saturate(a_cov * 20.0);
  @if(icicle_alpha_blend) weight *= spec_mask;
  var scattered = s.albedo * kd * s.occlusion;
  var mirrored = weight * s.occlusion;
  @if(icicle_pbr_sheen || icicle_pbr_clearcoat) {
    let share = under_layers(s, v);
    scattered *= share;
    mirrored *= share;
  }
  @if(icicle_pbr_sheen) {
    var cloth = s.sheen_color * sheen_share(s, max(dot(s.n, v), 1e-4)) * s.occlusion;
    @if(icicle_pbr_clearcoat) cloth *= 1.0 - coat_reflects(s, v);
    scattered += cloth;
  }
  var light = scatter(diffuse_irradiance, scattered);
  @if(icicle_alpha_blend) light *= a_cov;
  var n = s.n;
  @if(icicle_pbr_anisotropy) {
    // Mirrors about the plane across the brushing, less so where the surface is rough.
    let bent = v - s.b * dot(s.b, v);
    let less = 1.0 - s.anisotropy * (1.0 - s.roughness);
    n = normalize(mix(bent / max(length(bent), 1e-4), s.n, max(less * less * less * less, 1e-3)));
  }
  @if(!icicle_pbr_clearcoat) return light + reflection(n, v, s.roughness, mirrored);
  @if(icicle_pbr_clearcoat) {
    var coat = coat_reflects(s, v) * s.occlusion;
    @if(icicle_alpha_blend) coat *= spec_mask;
    // Screen-space reflections go in place of the last: let that be the one that mirrors most clearly.
    let last = coat * (1.0 - s.coat_roughness) > max3(mirrored) * (1.0 - s.roughness);
    light += reflection(select(s.coat_n, n, last), v, select(s.coat_roughness, s.roughness, last), select(vec3f(coat), mirrored, last));
    return light + reflection(select(n, s.coat_n, last), v, select(s.roughness, s.coat_roughness, last), select(mirrored, vec3f(coat), last));
  }
}

@if(!icicle_alpha_blend) fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  @if(icicle_pbr_clearcoat) return vec4f(lit + s.emissive * (1.0 - coat_reflects(s, v)), s.alpha);
  @if(!icicle_pbr_clearcoat) return vec4f(lit + s.emissive, s.alpha);
}
@if(icicle_alpha_blend) fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f {
  let a_cov = saturate(s.alpha);
  let spec_mask = saturate(a_cov * 20.0);
  let base_f0 = f0(s);
  let fresnel = base_f0 + (f90(s) - base_f0) * pow5(1.0 - saturate(dot(s.n, v)));
  var alpha_eff = saturate(a_cov + (1.0 - a_cov) * max3(fresnel) * spec_mask);
  var emissive = s.emissive * a_cov;
  @if(icicle_pbr_clearcoat) {
    let coat = coat_reflects(s, v);
    alpha_eff += (1.0 - alpha_eff) * coat * spec_mask;
    emissive *= 1.0 - coat;
  }
  // What is mirrored shows at full strength however clear the surface is, so the alpha it will be multiplied by comes out of the sum.
  return vec4f((lit + emissive) / max(alpha_eff, 1e-4), alpha_eff);
}

@if(icicle_pbr_transmission) fn transmission(s: Surface, v: vec3f, scale: f32) -> Transmission {
  let ndv = saturate(dot(s.n, v));
  let thickness = s.thickness * scale;
  @if(!icicle_pbr_specular) let mirrored = env_brdf_approx(vec3f(0.04), 1.0, s.roughness, ndv);
  @if(icicle_pbr_specular) let mirrored = env_brdf_approx(s.dielectric_f0, s.dielectric_f90, s.roughness, ndv);
  let share = saturate(s.alpha) * (1.0 - min(max3(mirrored), 1.0)) * (1.0 - s.metallic) * s.transmitted * under_layers(s, v);
  return Transmission(
    refract(-v, s.n, 1.0 / s.ior) * thickness,
    // Glass that bends no light does not spread it either.
    s.roughness * saturate(s.ior * 2.0 - 2.0),
    s.albedo * share * exp(-s.absorbed * thickness),
  );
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

    private static MaterialField Scalar(string title, double value, double? max, string? doc = null, double? min = 0) =>
        MaterialSchema.Param(FieldSchema.F32, new ParamOptions { Default = JsonValue.Create(value), Min = min, Max = max, Title = title, Doc = doc });

    private static KeyValuePair<string, MaterialField>[] MapFields(string name, string title, string? doc = null) =>
        [Kv(name, Map($"{title} Map", doc)), Kv($"{name}TexCoord", TexCoord($"{title} UV"))];

    public static readonly ShadingModelDefinition Pbr = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.pbr",
        Version = 2,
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
            Kv("ior", Scalar("IOR", 1.5, max: null, "The index of refraction: 1.33 is water, 1.5 glass and most plastics, 2.42 diamond.")),
            Kv("specularFactor", Scalar("Specular", 1.0, max: 1, "How strongly a surface that is no metal reflects.")),
            .. MapFields("specularTexture", "Specular", "Alpha scales Specular."),
            Kv("specularColorFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions
            {
                Default = MaterialSchema.Vec(1, 1, 1),
                Min = 0,
                Title = "Specular Color",
                Doc = "Linear RGB. Tints what a surface that is no metal reflects straight on.",
            })),
            .. MapFields("specularColorTexture", "Specular Color"),
            Kv("clearcoatFactor", Scalar("Clearcoat", 0.0, max: 1, "A thin clear coat over everything else, as on car paint.")),
            .. MapFields("clearcoatTexture", "Clearcoat", "Red scales Clearcoat."),
            Kv("clearcoatRoughnessFactor", Scalar("Clearcoat Rough", 0.0, max: 1)),
            .. MapFields("clearcoatRoughnessTexture", "Clearcoat Rough", "Green scales Clearcoat Rough."),
            .. MapFields("clearcoatNormalTexture", "Clearcoat Normal", "Without one the coat is as smooth as the mesh, whatever the Normal Map says."),
            Kv("clearcoatNormalTextureScale", Scalar("Clearcoat Normal Scale", 1.0, max: null)),
            Kv("sheenColorFactor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions
            {
                Default = MaterialSchema.Vec(0, 0, 0),
                Min = 0,
                Max = 1,
                Title = "Sheen",
                Doc = "Linear RGB. The shine of cloth, brightest seen from the side.",
            })),
            .. MapFields("sheenColorTexture", "Sheen"),
            Kv("sheenRoughnessFactor", Scalar("Sheen Rough", 0.0, max: 1, "Low values are shown as 0.1.")),
            .. MapFields("sheenRoughnessTexture", "Sheen Rough", "Alpha scales Sheen Rough."),
            Kv("anisotropyStrength", Scalar("Anisotropy", 0.0, max: 1, "Stretches reflections along the tangents of the mesh, as on brushed metal. A mesh without tangents shows none.")),
            Kv("anisotropyRotation", Scalar("Anisotropy Turn", 0.0, max: null, "Radians, counterclockwise from the tangent.", min: null)),
            .. MapFields("anisotropyTexture", "Anisotropy", "Red and green are the direction, blue scales Anisotropy."),
            Kv("transmissionFactor", Scalar("Transmission", 0.0, max: 1, "How much of the light that is not mirrored goes through, as through glass. Needs the alpha mode blend.")),
            .. MapFields("transmissionTexture", "Transmission", "Red scales Transmission."),
            Kv("thicknessFactor", Scalar("Thickness", 0.0, max: null, "How thick the body is, in the units of the mesh. 0 is a thin pane, which does not bend the view.")),
            .. MapFields("thicknessTexture", "Thickness", "Green scales Thickness."),
            Kv("attenuationDistance", Scalar("Attenuation Distance", 0.0, max: null, "Meters of the body after which white light has the Attenuation Color. 0: it takes none.")),
            Kv("attenuationColor", MaterialSchema.Param(FieldSchema.Vec3f.Color(), new ParamOptions
            {
                Default = MaterialSchema.Vec(1, 1, 1),
                Min = 0,
                Max = 1,
                Title = "Attenuation Color",
                Doc = "Linear RGB.",
            })),
            Kv("translucencyFactor", Scalar("Translucency", 0.0, max: 1, "How much light from behind shines through, as through leaves and blades of grass.")),
            Kv("variationFactor", Scalar("Variation", 0.0, max: 1, "How much the color changes from place to place in the world, from fresh to dry, as in a meadow.")),
            Kv("windSway", Scalar("Wind Sway", 0.0, max: null, "How many meters a strong wind moves the plant aside at Wind Height, and half as much again who walks past. 0: it stands still.")),
            Kv("windHeight", Scalar("Wind Height", 1.0, max: null, "How many meters above its origin the plant gives way fully; below, it is stiffer.", min: 0.01)),
        ],
        Functions = ["coverage", "decal", "deform"],
        DeformReach = static p => 3.5f * (float)(p["windSway"]?.GetValue<double>() ?? 0.0),
        Parts =
        [
            new("clearcoat", "clearcoatFactor"),
            new("sheen", "sheenColorFactor"),
            new("anisotropy", "anisotropyStrength"),
            new(ShadingModelPart.Transmission, "transmissionFactor"),
            new("translucency", "translucencyFactor"),
            new("variation", "variationFactor"),
            new("specular", "ior", "specularFactor", "specularTexture", "specularColorFactor", "specularColorTexture"),
        ],
    });

    public static readonly ShadingModelDefinition Unlit = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.unlit",
        Version = 2,
        Shader = new ShadingModelShader(IcicleLibrary, "icicle::unlit"),
        Schema = [.. BaseColorFields(), .. UvTransformFields()],
        Functions = ["coverage", "decal"],
    });

    public static readonly ShadingModelDefinition Toon = ShadingModelDefinition.Define(new ShadingModelOptions
    {
        Id = "icicle.toon",
        Version = 2,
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
