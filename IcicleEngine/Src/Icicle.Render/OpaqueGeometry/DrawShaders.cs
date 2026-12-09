using System.Text;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;

namespace Icicle.Render.OpaqueGeometry;

/// <summary><c>icicle_draw</c> WESL library: shared vertex pull, lighting/shadow evaluation, view modes, lightmaps, shadow &amp; outline entry points.</summary>
public static class DrawShaders
{
    public static readonly IReadOnlyDictionary<string, int> DrawConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0,
            ["geometry_binding"] = 1,
            ["materials_group"] = 0,
            ["materials_binding"] = 3,
        };

    public static string ModelEntry(ShadingModelDefinition model, string entry) =>
        $"import {model.Shader.Module} as model;\nimport {model.ParamsLibrary.Name} as params;\n{entry}";

    public const string AlphaTest = """
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(material);
  if (model::coverage(params::load(h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
""";

    public const string Shade = """
fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  set_env(view.mode.y, view.env.x, view.env.y, view.env.z, view.env.w);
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
      l = icicle_draw::eval_dynamic_light(li - 1u, input.position, input.normal);
    }
    if (li == 0u || any(l.color > vec3f(0.0))) {
      lit += model::direct(s, l, v);
    }
    if (li >= light_count) { break; }
    li += 1u;
  }
  return lit;
}
""";

    private const string DrawLibWesl = """
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_view::{View, cascade_shadow};
import icicle::shading::{SurfaceInput, LightSample, light_directional, light_point, light_spot};
import icicle::frame::set_time;

struct GpuLight {
  pos_range: vec4f,
  dir_kind: vec4f,
  color_inner: vec4f,
  spot_outer: vec4f,
}

struct LightBuffer {
  count: u32,
  _pad0: u32,
  _pad1: u32,
  _pad2: u32,
  lights: array<GpuLight>,
}

struct LocalShadowTile {
  clip_from_world: mat4x4f,
  atlas_rect: vec4f,
}

struct LocalShadowUniforms {
  info: vec4f,
  tiles: array<LocalShadowTile, 64>,
}

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> visible: array<vec2u>;
@if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;
@group(2) @binding(2) var<storage, read> scene_lights: LightBuffer;
@group(2) @binding(3) var<uniform> local_shadows: LocalShadowUniforms;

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
  @if(icicle_vis_id) @location(8) @interpolate(flat) vis_id: u32,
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

fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let vbases = vertex_bases(entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let v = vbases.x + cluster_vertex(cluster(entry.y), vertex_index);
  return world_normal(outline_direction(v), inst.world);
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

fn eval_dynamic_light(idx: u32, world_pos: vec3f, normal: vec3f) -> LightSample {
  let gl = scene_lights.lights[idx];
  let kind = u32(gl.dir_kind.w + 0.5);
  if (kind == light_directional) {
    return LightSample(gl.dir_kind.xyz, gl.color_inner.rgb, 1.0, light_directional);
  }
  let to_light = gl.pos_range.xyz - world_pos;
  let dist_sq = dot(to_light, to_light);
  let range = max(gl.pos_range.w, 1e-4);
  if (dist_sq >= range * range) {
    return LightSample(vec3f(0.0, 1.0, 0.0), vec3f(0.0), 1.0, kind);
  }
  let dist = sqrt(dist_sq);
  let dir = to_light / max(dist, 1e-5);
  let ratio = dist / range;
  let ratio2 = ratio * ratio;
  let win = max(0.0, 1.0 - ratio2 * ratio2);
  var atten = (win * win) / (dist_sq + 0.01);
  if (kind == light_spot) {
    let cos_theta = dot(-dir, gl.dir_kind.xyz);
    let cos_outer = gl.spot_outer.x;
    let cos_inner = max(gl.color_inner.w, cos_outer + 1e-4);
    let cone = saturate((cos_theta - cos_outer) / (cos_inner - cos_outer));
    atten *= cone * cone;
  }
  var shadow = 1.0;
  let shadow_slot = bitcast<u32>(gl.spot_outer.y);
  if (shadow_slot != 0u && atten > 0.0) {
    let n_len_sq = dot(normal, normal);
    let n = select(dir, normal * inverseSqrt(max(n_len_sq, 1e-12)), n_len_sq > 1e-12);
    let bias_dir = select(dir, n, dot(n, dir) > 0.0);
    let base_span = select(2.0, gl.spot_outer.w, gl.spot_outer.w > 0.0);
    let span_scale = select(base_span, base_span * (1.0 + 2.0 * local_shadows.info.w), kind == light_point);
    let world_bias = max(gl.spot_outer.z, 1.5 * dist * span_scale * local_shadows.info.w);
    let biased_pos = world_pos + bias_dir * world_bias;
    var tile_idx = shadow_slot - 1u;
    if (kind == light_point) {
      let v = biased_pos - gl.pos_range.xyz;
      let av = abs(v);
      var face = 0u;
      if (av.x >= av.y && av.x >= av.z) {
        face = select(1u, 0u, v.x >= 0.0);
      } else if (av.y >= av.z) {
        face = select(3u, 2u, v.y >= 0.0);
      } else {
        face = select(5u, 4u, v.z >= 0.0);
      }
      tile_idx += face;
    }
    let tile_count = u32(local_shadows.info.x + 0.5);
    if (tile_idx < tile_count && tile_idx < 64u) {
      let tile = local_shadows.tiles[tile_idx];
      let clip = tile.clip_from_world * vec4f(biased_pos, 1.0);
      if (clip.w > 0.0) {
        let ndc = clip.xyz / clip.w;
        let tile_uv = ndc.xy * vec2f(0.5, -0.5) + 0.5;
        if (all(tile_uv >= vec2f(0.0)) && all(tile_uv <= vec2f(1.0)) && ndc.z > 0.0 && ndc.z <= 1.0) {
          let half_texel = 0.5 * local_shadows.info.y;
          let rect = tile.atlas_rect;
          let uv = clamp(rect.xy + tile_uv * rect.zw, rect.xy + half_texel, rect.xy + rect.zw - half_texel);
          shadow = textureSampleCompareLevel(shadow_map, shadow_sampler, uv, 1, ndc.z);
        }
      }
    }
  }
  return LightSample(dir, gl.color_inner.rgb * atten, shadow, kind);
}

fn dynamic_light_count() -> u32 {
  return scene_lights.count;
}

fn light_intersects_aabb(idx: u32, bmin: vec3f, bmax: vec3f) -> bool {
  let gl = scene_lights.lights[idx];
  let kind = u32(gl.dir_kind.w + 0.5);
  if (kind == light_directional) { return true; }
  let p = gl.pos_range.xyz;
  let range = max(gl.pos_range.w, 1e-4);
  let d = p - clamp(p, bmin, bmax);
  return dot(d, d) <= range * range;
}
""";

    private const string LightmapWesl = """
import icicle_texture::sample;
import icicle::shading::SurfaceInput;
import icicle::gi::set_lightmap_irradiance;

const LIGHTMAP_RGBM_MAX = 16.0;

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

fn apply_instance_lightmap(tex: u32, params: u32, st: vec4f, input: SurfaceInput) {
  let lm = eval_instance_lightmap(tex, params, st, input);
  if (lm.a > 0.0) {
    let hybrid = (params & 2u) != 0u;
    let baked_direct = (tex != 0u) && ((params & 4u) != 0u);
    set_lightmap_irradiance(lm.rgb, hybrid, baked_direct);
  }
}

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
""";

    private static readonly string ViewModeWesl = BuildViewModeWesl();

    private static string BuildViewModeWesl()
    {
        var consts = new StringBuilder();
        for (var i = 0; i < ViewModeExtensions.WireNames.Length; i++)
            consts.Append("const mode_").Append(MaterialSchema.SnakeCase(ViewModeExtensions.WireNames[i])).Append(" = ").Append(i).Append("u;\n");

        return """
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle::pbr::{Surface, direct, indirect};
import icicle_draw::{dynamic_light_count, eval_dynamic_light};

""" + consts + """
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
  var lit = indirect(s, v) + direct(s, sun, v);
  let count = dynamic_light_count();
  for (var li = 0u; li < count; li++) {
    let dl = eval_dynamic_light(li, input.position, n);
    let ndl = saturate(dot(n, dl.direction));
    lit += (s.albedo / 3.14159265) * dl.color * ndl * dl.shadow;
  }
  return lit;
}
""";
    }

    private const string ShadowEntryWesl = """
import icicle_draw::{view, instances, visible, first_visible, vertex, surface_input, Varyings};
import icicle_geometry::{cluster_lod, cluster_lod_is_leaf, page_is_resident, no_page_base};
import icicle_instance_pool::instance_deformed;
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
""" + AlphaTest + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  let entry = visible[first_visible() + i];
  let inst = instances[entry.x];
  if ((inst.flags & instance_deformed) == 0u && inst.page_base != no_page_base) {
    let lod = cluster_lod(entry.y);
    let local_page = lod.packed_pages & 0xffffu;
    if (!page_is_resident(inst.page_base + local_page)) {
      var empty: Varyings;
      return empty;
    }
    if (view.mode.w != 0u) {
      let is_leaf = (lod.packed_meta & cluster_lod_is_leaf) != 0u;
      let child_local = (lod.packed_pages >> 16u) & 0xffffu;
      if (!is_leaf && child_local != 0xffffu && page_is_resident(inst.page_base + child_local)) {
        var empty: Varyings;
        return empty;
      }
    }
  }
  return vertex(v, i, view.light_clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) {
  alpha_test(surface_input(in, front), in.material);
}
""";

    private const string OutlineEntryWesl = """
import icicle_draw::{view, instances, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_draw::lightmap::apply_instance_lightmap;
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::{set_hemisphere, set_gi_context, set_env, lightmap_has_direct};
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
""" + AlphaTest + "\n" + Shade + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(header(out.material).params);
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
""";

    private const string TransparentImportsWesl = """
import icicle_draw::{view, instances, visible, first_visible, vertex, surface_input, sun_shadow, Varyings};
import icicle_draw::lightmap::apply_instance_lightmap;
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
import icicle_geometry::{cluster_lod, cluster_lod_is_leaf, page_is_resident, no_page_base};
import icicle_instance_pool::instance_deformed;
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, set_env, lightmap_has_direct};
""";

    private const string TransparentBodyWesl = Shade + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  let entry = visible[first_visible() + i];
  let inst = instances[entry.x];
  if ((inst.flags & instance_deformed) == 0u && inst.page_base != no_page_base) {
    let lod = cluster_lod(entry.y);
    let local_page = lod.packed_pages & 0xffffu;
    if (!page_is_resident(inst.page_base + local_page)) {
      var empty: Varyings;
      return empty;
    }
    let is_leaf = (lod.packed_meta & cluster_lod_is_leaf) != 0u;
    let child_local = (lod.packed_pages >> 16u) & 0xffffu;
    if (!is_leaf && child_local != 0xffffu && page_is_resident(inst.page_base + child_local)) {
      var empty: Varyings;
      return empty;
    }
  }
  return vertex(v, i, view.clip_from_world);
}

fn apply_transparent_fog(rgb: vec3f, alpha_eff: f32, world_pos: vec3f, additive: bool) -> vec3f {
  let fog_mode = view.mode.z;
  if (fog_mode == 0u) { return rgb; }
  let dist = length(world_pos - view.camera.xyz);
  var fog_factor = 0.0;
  if (fog_mode == 1u) {
    let fog_start = view.ground.w;
    let fog_end = view.shadow.w;
    fog_factor = saturate((dist - fog_start) / max(fog_end - fog_start, 1e-4));
  } else {
    let fd = dist * view.frame.w;
    fog_factor = 1.0 - exp(-(fd * fd));
  }
  if (additive) {
    return rgb * (1.0 - fog_factor);
  }
  let fog_color = vec3f(view.sun_direction.w, view.sun_color.w, view.sky.w);
  return mix(rgb, fog_color * alpha_eff, fog_factor);
}

fn shade_transparent(in: Varyings, front: bool) -> vec4f {
  let input = surface_input(in, front);
  let h = header(in.material);
  let s = model::surface(params::load(h.params), input);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.mode.x;
  var rgb: vec3f;
  var a: f32;
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    let c = model::resolve(s, model::indirect(s, v), v);
    a = saturate(c.a);
    rgb = select(c.rgb * a, c.rgb, model_resolve_premultiplied);
  } else if (mode == mode_lighting) {
    let lit = neutral_lit(
      input,
      v,
      view.sky.rgb,
      view.ground.rgb,
      view.sun_direction.xyz,
      view.sun_color.rgb,
      sun_shadow(input.position, input.normal),
    );
    a = saturate(model::resolve(s, vec3f(0.0), v).a);
    rgb = lit * a;
  } else {
    let c = model::resolve(s, shade(s, input, v), v);
    a = saturate(c.a);
    rgb = select(c.rgb * a, c.rgb, model_resolve_premultiplied);
  }
  rgb = apply_transparent_fog(max(rgb, vec3f(0.0)), a, in.world, h.additive);
  return vec4f(max(rgb, vec3f(0.0)), select(a, 0.0, h.additive));
}

struct TransparentReactiveOut {
  @location(0) color: vec4f,
  @location(1) reactive: vec4f,
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
  let c = shade_transparent(in, front);
  if (all(c == vec4f(0.0))) { discard; }
  return c;
}

@fragment fn fs_reactive(in: Varyings, @builtin(front_facing) front: bool) -> TransparentReactiveOut {
  let c = shade_transparent(in, front);
  if (all(c == vec4f(0.0))) { discard; }
  let h = header(in.material);
  let luma = dot(max(c.rgb, vec3f(0.0)), vec3f(0.2126, 0.7152, 0.0722));
  let reactive = select(saturate(c.a * 0.9 + min(luma, 1.0) * 0.6), 1.0, h.reactive);
  return TransparentReactiveOut(c, vec4f(reactive, 0.0, 0.0, 1.0));
}
""";

    public static ShaderLibrary BuildLibrary(IEnumerable<ShadingModelDefinition> models)
    {
        var modules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = DrawLibWesl,
            ["./view_mode.wesl"] = ViewModeWesl,
            ["./lightmap.wesl"] = LightmapWesl,
        };
        foreach (var model in models)
        {
            var id = MaterialSchema.SnakeCase(model.Id);
            modules[$"./shadow/{id}.wesl"] = ModelEntry(model, ShadowEntryWesl);
            if (model.HasFunction("outline_extent") && model.HasFunction("outline_color"))
                modules[$"./outline/{id}.wesl"] = ModelEntry(model, OutlineEntryWesl);
            var premul = string.Equals(model.Id, BuiltInShadingModels.Pbr.Id, StringComparison.Ordinal) ? "true" : "false";
            modules[$"./transparent/{id}.wesl"] = ModelEntry(model, $"{TransparentImportsWesl}const model_resolve_premultiplied = {premul};\n{TransparentBodyWesl}");
        }
        return ShaderLibrary.GetOrAdd("icicle_draw", modules);
    }
}
