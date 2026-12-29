using System.Text;
using Icicle.Render.Decals;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;

namespace Icicle.Render.OpaqueGeometry;

/// <summary><c>icicle_draw</c> WESL library: shared vertex pull, visibility buffer, lighting/shadow evaluation, view modes, lightmaps, shadow &amp; outline entry points.</summary>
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

    /// <summary>An entry that shades opaque surfaces: <see cref="ModelEntry"/> with <c>set_footprint</c> and <c>with_decals</c>.</summary>
    public static string OpaqueModelEntry(ShadingModelDefinition model, string entry) =>
        ModelEntry(model, DecalTiles.LayOverImports + entry + DecalTiles.LayOver(model.HasFunction("decal")));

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
  light_surface(
    input,
    v,
    instances[input.instance].lightmap_texture,
    instances[input.instance].lightmap_params,
    instances[input.instance].lightmap_st,
  );
  var lit = model::indirect(s, v);
  if (lightmap_has_direct()) { return lit; }
  let light_count = icicle_draw::dynamic_light_count();
  var li = 0u;
  loop {
    var l: LightSample;
    if (li == 0u) {
      l = sun_light(input);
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

    private static readonly string DrawLibWesl = $$"""
import icicle_geometry::{
  cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color,
  cluster_lod, cluster_lod_is_leaf, page_is_resident, no_page_base,
};
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_view::{View, ShadowPlace, soft_sun_shadow, lamp_shadow};
@if(icicle_shadow_pages) import icicle_shadow_pages::page_instance;
import icicle::shading::{SurfaceInput, LightSample, light_directional, light_point};
import icicle::light::{GpuLight, LightBuffer, light_kind, arriving};
import icicle::frame::set_time;

{{LocalShadowAtlas.Wesl}}
{{LocalShadowAtlas.SoftWesl}}
@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> visible: array<vec2u>;
@if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;
@group(2) @binding(2) var<storage, read> scene_lights: LightBuffer;
@group(2) @binding(3) var<uniform> local_shadows: LocalShadowUniforms;
@group(2) @binding(4) var shadow_nearest: sampler;
@group(2) @binding(6) var shadow_pages: texture_2d<u32>;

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
  var entry = visible[index];
  @if(icicle_shadow_pages) entry.x &= page_instance;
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

// `vertex` for a list picked on the CPU: it holds every cluster of a streamed instance, of which the finest loaded ones draw.
fn picked_vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  if ((inst.flags & instance_deformed) == 0u && inst.page_base != no_page_base) {
    let lod = cluster_lod(entry.y);
    let child_local = lod.packed_pages >> 16u;
    let refined = (lod.packed_meta & cluster_lod_is_leaf) == 0u && child_local != 0xffffu && page_is_resident(inst.page_base + child_local);
    if (refined || !page_is_resident(inst.page_base + (lod.packed_pages & 0xffffu))) {
      var empty: Varyings;
      return empty;
    }
  }
  return vertex(vertex_index, instance_index, clip_from_world);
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
  return soft_sun_shadow(view, shadow_map, shadow_pages, shadow_sampler, shadow_nearest, world, n);
}

fn eval_dynamic_light(idx: u32, world_pos: vec3f, normal: vec3f) -> LightSample {
  let gl = scene_lights.lights[idx];
  let kind = light_kind(gl);
  let l = arriving(gl, world_pos);
  var shadow = 1.0;
  if (kind != light_directional && any(l.color > vec3f(0.0))) {
    shadow = soft_local_shadow(gl, kind, world_pos, normal, l.toward, l.distance);
  }
  return LightSample(l.toward, l.color, shadow, kind);
}

fn dynamic_light_count() -> u32 {
  return scene_lights.count;
}

fn light_intersects_aabb(idx: u32, bmin: vec3f, bmax: vec3f) -> bool {
  let gl = scene_lights.lights[idx];
  if (light_kind(gl) == light_directional) { return true; }
  let p = gl.pos_range.xyz;
  let range = max(gl.pos_range.w, 1e-4);
  let d = p - clamp(p, bmin, bmax);
  return dot(d, d) <= range * range;
}
""";

    /// <summary>What an entry of the visibility buffer sees at a pixel, rebuilt from the vertices of its triangle.</summary>
    private const string TriangleWesl = """
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_barycentrics::{BaryDeriv, calc_bary_deriv};
import icicle_draw::{view, world_normal};
import icicle::shading::SurfaceInput;

struct Triangle {
  // Its vertices in the streams that deform, and in those that do not.
  moving: vec3u,
  still: vec3u,
  at: BaryDeriv,
  world: vec3f,
  world_ddx: vec3f,
  world_ddy: vec3f,
}

// Of an instance, where a pixel sees it that lies at the fraction `at` of a View of `size` pixels.
fn triangle_at(inst: Instance, cluster_index: u32, index: u32, at: vec2f, size: vec2f) -> Triangle {
  let c = cluster(cluster_index);
  let corners = vec3u(cluster_vertex(c, index * 3u), cluster_vertex(c, index * 3u + 1u), cluster_vertex(c, index * 3u + 2u));
  let bases = vertex_bases(cluster_index, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let moving = bases.x + corners;
  let p0 = vec4f(position(moving.x), 1.0) * inst.world;
  let p1 = vec4f(position(moving.y), 1.0) * inst.world;
  let p2 = vec4f(position(moving.z), 1.0) * inst.world;
  let b = calc_bary_deriv(
    view.clip_from_world * vec4f(p0, 1.0),
    view.clip_from_world * vec4f(p1, 1.0),
    view.clip_from_world * vec4f(p2, 1.0),
    vec2f(at.x * 2.0 - 1.0, 1.0 - at.y * 2.0),
    size,
  );
  return Triangle(
    moving,
    bases.y + corners,
    b,
    p0 * b.lambda.x + p1 * b.lambda.y + p2 * b.lambda.z,
    p0 * b.ddx.x + p1 * b.ddx.y + p2 * b.ddx.z,
    p0 * b.ddy.x + p1 * b.ddy.y + p2 * b.ddy.z,
  );
}

fn surface_input_of(t: Triangle, inst: Instance, slot: u32) -> SurfaceInput {
  let l = t.at.lambda;
  let grad_scale = view.frame.z;
  let ddx = t.at.ddx * grad_scale;
  let ddy = t.at.ddy * grad_scale;

  let n_raw = world_normal(normal(t.moving.x) * l.x + normal(t.moving.y) * l.y + normal(t.moving.z) * l.z, inst.world);
  let t0 = tangent(t.moving.x);
  let t1 = tangent(t.moving.y);
  let t2 = tangent(t.moving.z);
  let along = vec4f(vec4f(t0.xyz, 0.0) * inst.world, t0.w) * l.x
    + vec4f(vec4f(t1.xyz, 0.0) * inst.world, t1.w) * l.y
    + vec4f(vec4f(t2.xyz, 0.0) * inst.world, t2.w) * l.z;

  let a0 = uv(t.still.x);
  let a1 = uv(t.still.y);
  let a2 = uv(t.still.z);
  let b0 = uv1(t.still.x);
  let b1 = uv1(t.still.y);
  let b2 = uv1(t.still.z);
  return SurfaceInput(
    t.world,
    select(-n_raw, n_raw, t.at.front_facing),
    along,
    a0 * l.x + a1 * l.y + a2 * l.z,
    a0 * ddx.x + a1 * ddx.y + a2 * ddx.z,
    a0 * ddy.x + a1 * ddy.y + a2 * ddy.z,
    b0 * l.x + b1 * l.y + b2 * l.z,
    b0 * ddx.x + b1 * ddx.y + b2 * ddx.z,
    b0 * ddy.x + b1 * ddy.y + b2 * ddy.z,
    color(t.still.x) * l.x + color(t.still.y) * l.y + color(t.still.z) * l.z,
    slot,
    t.at.front_facing,
  );
}
""";

    private const string VisRasterEntryWesl = """
import icicle_draw::{view, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
""" + AlphaTest + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) u32 {
  alpha_test(surface_input(in, front), in.material);
  return in.vis_id;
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

    /// <summary>What a surface needs before a Shading Model lights it, the same on every 3D Render Path. Each keeps its own loop over the other lights.</summary>
    private const string SurfaceLightWesl = """
import icicle_draw::{view, sun_shadow};
import icicle_draw::lightmap::apply_instance_lightmap;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, set_env};

// Sets up the indirect light at the surface: sky, GI, Environment Map, then the instance's lightmap over them.
fn light_surface(input: SurfaceInput, v: vec3f, lm_tex: u32, lm_params: u32, lm_st: vec4f) {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  set_env(view.mode.y, view.env.x, view.env.y, view.env.z, view.env.w);
  if (lm_tex != 0u || (lm_params & 1u) != 0u) {
    apply_instance_lightmap(lm_tex, lm_params, lm_st, input);
  }
}

fn sun_light(input: SurfaceInput) -> LightSample {
  return LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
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
import icicle::pbr::{plain_surface, direct, indirect};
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
  let s = plain_surface(vec3f(0.6), n, 0.0, 0.8);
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
@if(icicle_shadow_pages) enable clip_distances;
import icicle_draw::{view, vertex, picked_vertex, surface_input, Varyings};
@if(icicle_shadow_pages) import icicle_draw::visible;
@if(icicle_shadow_pages) import icicle_shadow_pages::{place_on_map, page_slot_shift};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
""" + AlphaTest + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.light_clip_from_world);
}

@vertex fn vs_picked(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return picked_vertex(v, i, view.light_clip_from_world);
}

@if(icicle_shadow_pages) @group(0) @binding(6) var<storage, read> page_slots: array<vec4i>;

// `Varyings`, and how far a vertex is within its page.
@if(icicle_shadow_pages) struct PageVaryings {
  @builtin(position) @invariant clip: vec4f,
  @location(0) world: vec3f,
  @location(1) normal: vec3f,
  @location(2) tangent: vec4f,
  @location(3) uv: vec2f,
  @location(4) color: vec4f,
  @location(5) @interpolate(flat) slot: u32,
  @location(6) @interpolate(flat) material: u32,
  @location(7) uv1: vec2f,
  @builtin(clip_distances) inside: array<f32, 4>,
}

@if(icicle_shadow_pages) @vertex fn vs_page(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> PageVaryings {
  let out = vertex(v, i, view.light_clip_from_world);
  if (out.clip.w == 0.0) {
    var empty: PageVaryings;
    return empty;
  }
  let slot = visible[i].x >> page_slot_shift;
  let on_map = place_on_map(view.pages, out.clip, slot, page_slots[slot]);
  let inside = array<f32, 4>(on_map.inside.x, on_map.inside.y, on_map.inside.z, on_map.inside.w);
  return PageVaryings(on_map.clip, out.world, out.normal, out.tangent, out.uv, out.color, out.slot, out.material, out.uv1, inside);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) {
  alpha_test(surface_input(in, front), in.material);
}
""";

    private const string OutlineEntryWesl = """
import icicle_draw::{view, instances, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, outline_world, outline_screen};
import icicle::gi::lightmap_has_direct;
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
import icicle_draw::{view, instances, picked_vertex, surface_input, sun_shadow, Varyings};
import icicle_view::{in_fog, fog_volume_before};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, Transmission};
import icicle::gi::{set_hemisphere, lightmap_has_direct};
""";

    private const string TransparentBodyWesl = Shade + """

@group(0) @binding(6) var fog_volume: texture_2d_array<f32>;
@group(0) @binding(7) var fog_sampler: sampler;
// The picture of what does not blend, each level half as sharp, and in its alpha the depth of it.
@if(icicle_see_through) @group(0) @binding(8) var behind: texture_2d<f32>;
@if(icicle_see_through) @group(0) @binding(9) var behind_sampler: sampler;

@if(icicle_see_through) fn seen_through(in: Varyings, t: Transmission) -> vec3f {
  let size = vec2f(textureDimensions(behind));
  let exit = view.clip_from_world * vec4f(in.world + t.path, 1.0);
  var uv = exit.xy / exit.w * vec2f(0.5, -0.5) + 0.5;
  // Where something in front of the surface is in the way of the bent view, the straight one.
  if (textureLoad(behind, vec2i(clamp(uv * size, vec2f(0.0), size - 1.0)), 0).a > in.clip.z) { uv = in.clip.xy / size; }
  return textureSampleLevel(behind, behind_sampler, uv, t.blur * log2(size.x)).rgb * t.tint;
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return picked_vertex(v, i, view.clip_from_world);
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
  var hides = a;
  @if(icicle_see_through) var through = vec3f(0.0);
  @if(icicle_see_through) if (mode != mode_lighting) {
    let world = instances[in.slot].world;
    let volume = abs(dot(world[0].xyz, cross(world[1].xyz, world[2].xyz)));
    let t = model::transmission(s, v, pow(volume, 1.0 / 3.0));
    through = seen_through(in, t);
    // The picture behind has its fog already.
    hides *= 1.0 - max(t.tint.r, max(t.tint.g, t.tint.b));
  }
  rgb = in_fog(view, fog_volume_before(view, fog_volume, fog_sampler, in.world), max(rgb, vec3f(0.0)), hides, in.world, h.additive);
  @if(icicle_see_through) rgb += through;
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
            ["./surface_light.wesl"] = SurfaceLightWesl,
            ["./decals.wesl"] = DecalTiles.Wesl,
            ["./triangle.wesl"] = TriangleWesl,
        };
        foreach (var model in models)
        {
            var id = MaterialSchema.SnakeCase(model.Id);
            modules[$"./shadow/{id}.wesl"] = ModelEntry(model, ShadowEntryWesl);
            modules[$"./vis_raster/{id}.wesl"] = ModelEntry(model, VisRasterEntryWesl);
            modules[$"./sampled_pages/{id}.wesl"] = ModelEntry(model, TextureFeedback.Entry);
            if (model.HasFunction("outline_extent") && model.HasFunction("outline_color"))
                modules[$"./outline/{id}.wesl"] = ModelEntry(model, OutlineEntryWesl);
            var premul = string.Equals(model.Id, BuiltInShadingModels.Pbr.Id, StringComparison.Ordinal) ? "true" : "false";
            modules[$"./transparent/{id}.wesl"] = ModelEntry(model, $"{TransparentImportsWesl}const model_resolve_premultiplied = {premul};\n{TransparentBodyWesl}");
        }
        return ShaderLibrary.GetOrAdd("icicle_draw", modules);
    }
}
