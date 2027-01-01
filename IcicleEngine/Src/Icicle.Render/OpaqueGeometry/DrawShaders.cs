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

    /// <summary>An entry that shades opaque surfaces: <see cref="ModelEntry"/> with <c>with_decals</c>.</summary>
    public static string OpaqueModelEntry(ShadingModelDefinition model, string entry) =>
        ModelEntry(model, DecalTiles.LayOverImports + entry + DecalTiles.LayOver(model.HasFunction("decal")));

    public static string ModelEntry(ShadingModelDefinition model, string entry) =>
        $"import {model.Shader.Module} as model;\nimport {model.ParamsLibrary.Name} as params;\n{entry}{(model.DeformReach is null ? "" : Moved)}";

    public const string AlphaTest = """
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(material);
  if (model::coverage(params::load(h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
""";

    /// <summary>
    /// The entries' <c>vertex</c>, and in <see cref="PickedVertex"/> the one for lists picked on the CPU: that of <c>icicle_draw</c>, or, where the material
    /// has the function <c>deform</c>, that with the vertex moved. The pages of the sun's shadow show the mesh as it is, since they are kept from frame to frame.
    /// </summary>
    public const string Vertex = """

@if(!(icicle_deform && !icicle_shadow_pages)) import icicle_draw::vertex;
@if(icicle_deform && !icicle_shadow_pages) fn vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  return moved(icicle_draw::vertex(vertex_index, instance_index, clip_from_world), clip_from_world);
}

""";

    public const string PickedVertex = """

@if(!icicle_deform) import icicle_draw::picked_vertex;
@if(icicle_deform) fn picked_vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  return moved(icicle_draw::picked_vertex(vertex_index, instance_index, clip_from_world), clip_from_world);
}

""";

    private const string Moved = """

@if(icicle_deform) fn moved(in: icicle_draw::Varyings, clip_from_world: mat4x4f) -> icicle_draw::Varyings {
  if (in.clip.w == 0.0) { return in; }
  var out = in;
  let inst = icicle_draw::instances[in.slot];
  let origin = vec3f(inst.world[0].w, inst.world[1].w, inst.world[2].w);
  icicle::frame::set_time(icicle_draw::view.frame.x);
  icicle::shading::set_eye(icicle_draw::view.camera.xyz);
  icicle::shading::set_air(icicle_draw::air_at(origin));
  out.world += model::deform(
    params::load(icicle_material_table::header(in.material).params),
    icicle::shading::VertexInput(in.world, in.normal, in.uv, in.color, in.slot, origin, inst.vanish),
  );
  out.clip = clip_from_world * vec4f(out.world, 1.0);
  return out;
}

""";

    /// <summary><c>triangle_at</c> of <c>icicle_draw::triangle</c> for the instance in a slot whose material has the function <c>deform</c>, with the corners moved.</summary>
    public const string MovedTriangle = """

@if(icicle_deform) fn moved_triangle_at(
  slot: u32, inst: icicle_instance_pool::Instance, cluster_index: u32, index: u32, at: vec2f, size: vec2f,
) -> icicle_draw::triangle::Triangle {
  icicle::frame::set_time(icicle_draw::view.frame.x);
  icicle::shading::set_eye(icicle_draw::view.camera.xyz);
  icicle::shading::set_air(icicle_draw::air_at(vec3f(inst.world[0].w, inst.world[1].w, inst.world[2].w)));
  let p = params::load(icicle_material_table::header(inst.material).params);
  let corners = icicle_draw::triangle::corners_of(slot, inst, cluster_index, index);
  icicle_draw::triangle::move_corners(mat3x3f(model::deform(p, corners[0]), model::deform(p, corners[1]), model::deform(p, corners[2])));
  return icicle_draw::triangle::triangle_at(inst, cluster_index, index, at, size);
}

""";

    /// <summary>The light a surface sends on once <c>light_surface</c> has set up what arrives: as a neutral surface in the View Mode <c>lighting</c>, else as its Shading Model has it.</summary>
    public const string Shade = """
fn shade(s: model::Surface, input: SurfaceInput, v: vec3f, mode: u32) -> vec3f {
  var lit = vec3f(0.0);
  if (mode != mode_lighting) { lit = model::indirect(s, v); }
  if (mode == mode_unlit || lightmap_has_direct()) { return lit; }
  let sun = sun_light(input);
  if (mode == mode_lighting) { return neutral_lit(input, v, sun); }
  let light_count = icicle_draw::dynamic_light_count();
  var li = 0u;
  loop {
    var l: LightSample;
    if (li == 0u) {
      l = sun;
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

@if(icicle_deform) fn air_at(origin: vec3f) -> icicle::shading::Air {
  var push = vec2f(0.0);
  for (var i = 0u; i < u32(view.air.w); i++) {
    let by = view.pushers[i];
    let away = origin - by.xyz;
    let far = length(away.xz);
    push += away.xz / max(far, 1e-3) * saturate(1.0 - far / by.w) * saturate(2.0 - abs(away.y));
  }
  return icicle::shading::Air(view.air.xy, view.air.z, push);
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
  set_time(view.frame.x);@if(icicle_eye) icicle::shading::set_eye(view.camera.xyz);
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
    dpdx(in.world) * g,
    dpdy(in.world) * g,
    icicle_instance_pool::number_of(instances[in.slot].flags),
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
    /// <remarks>Where a line has two halves, a material that moves no vertices compiles the first, with nothing left of the other.</remarks>
    private const string TriangleWesl = """
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_barycentrics::{BaryDeriv, calc_bary_deriv};
import icicle_draw::{view, world_normal};
import icicle::shading::SurfaceInput;
@if(icicle_deform) import icicle::shading::VertexInput;

struct Triangle {
  // Its vertices in the streams that deform, and in those that do not.
  moving: vec3u,
  still: vec3u,
  at: BaryDeriv,
  world: vec3f,
  world_ddx: vec3f,
  world_ddy: vec3f,
}

// How far the next `triangle_at` moves each corner.
@if(icicle_deform) var<private> moved_by: mat3x3f;
@if(icicle_deform) fn move_corners(by: mat3x3f) { moved_by = by; }

@if(icicle_deform) fn corners_of(slot: u32, inst: Instance, cluster_index: u32, index: u32) -> array<VertexInput, 3> {
  let c = cluster(cluster_index);
  let bases = vertex_bases(cluster_index, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let origin = vec3f(inst.world[0].w, inst.world[1].w, inst.world[2].w);
  var out: array<VertexInput, 3>;
  for (var k = 0u; k < 3u; k++) {
    let corner = cluster_vertex(c, index * 3u + k);
    let moving = bases.x + corner;
    let still = bases.y + corner;
    out[k] = VertexInput(vec4f(position(moving), 1.0) * inst.world, world_normal(normal(moving), inst.world), uv(still), color(still), slot, origin, inst.vanish);
  }
  return out;
}

// Of an instance, where a pixel sees it that lies at the fraction `at` of a View of `size` pixels.
fn triangle_at(inst: Instance, cluster_index: u32, index: u32, at: vec2f, size: vec2f) -> Triangle {
  let c = cluster(cluster_index);
  let corners = vec3u(cluster_vertex(c, index * 3u), cluster_vertex(c, index * 3u + 1u), cluster_vertex(c, index * 3u + 2u));
  let bases = vertex_bases(cluster_index, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let moving = bases.x + corners;
  @if(!icicle_deform) let p0 = vec4f(position(moving.x), 1.0) * inst.world;@if(icicle_deform) let p0 = vec4f(position(moving.x), 1.0) * inst.world + moved_by[0];
  @if(!icicle_deform) let p1 = vec4f(position(moving.y), 1.0) * inst.world;@if(icicle_deform) let p1 = vec4f(position(moving.y), 1.0) * inst.world + moved_by[1];
  @if(!icicle_deform) let p2 = vec4f(position(moving.z), 1.0) * inst.world;@if(icicle_deform) let p2 = vec4f(position(moving.z), 1.0) * inst.world + moved_by[2];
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
    t.world_ddx * grad_scale,
    t.world_ddy * grad_scale,
    icicle_instance_pool::number_of(inst.flags),
  );
}
""";

    private const string VisRasterEntryWesl = """
import icicle_draw::{view, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
""" + Vertex + AlphaTest + """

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

fn eval_instance_lightmap(tex: u32, params: u32, st: vec4f, input: SurfaceInput) -> vec4f {
  if (tex == 0u && (params & 1u) == 0u) { return vec4f(0.0); }
  let strength = unpack2x16float(params).y;
  if (tex != 0u) {
    let lm_uv = input.uv1 * st.xy + st.zw;
    let lm_ddx = input.uv1_ddx * st.xy;
    let lm_ddy = input.uv1_ddy * st.xy;
    let rgbm = sample(tex, lm_uv, lm_ddx, lm_ddy);
    return vec4f(rgbm.rgb * (rgbm.a * strength), 1.0);
  }
  return vec4f(st.rgb * strength, 2.0);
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
import icicle_draw::view_mode::{mode_unlit, mode_lighting};

// Sets up the indirect light at the surface: sky, GI, Environment Map, then the instance's lightmap over them. Without light it is
// white from everywhere, and neutral light has neither map. A shader has one call of it, for all View Modes.
fn light_surface(input: SurfaceInput, v: vec3f, mode: u32, lm_tex: u32, lm_params: u32, lm_st: vec4f) {
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    return;
  }
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  if (mode == mode_lighting) { return; }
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
import icicle::shading::{SurfaceInput, LightSample};
import icicle::pbr::{plain_surface, direct, indirect};
import icicle_draw::{dynamic_light_count, eval_dynamic_light};

""" + consts + """
const wireframe_base = vec3f(0.05);

// A neutral surface's lit color under the View's light, once `light_surface` has set that up.
fn neutral_lit(input: SurfaceInput, v: vec3f, sun: LightSample) -> vec3f {
  let n = normalize(input.normal);
  let s = plain_surface(vec3f(0.6), n, 0.0, 0.8);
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
import icicle_draw::{view, surface_input, Varyings};
@if(icicle_shadow_pages) import icicle_draw::visible;
@if(icicle_shadow_pages) import icicle_shadow_pages::{place_on_map, page_slot_shift};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
""" + Vertex + PickedVertex + AlphaTest + """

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
import icicle_draw::{view, instances, outward, surface_input, Varyings};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, outline_world, outline_screen};
import icicle::gi::lightmap_has_direct;
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
""" + Vertex + AlphaTest + "\n" + Shade + """

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(header(out.material).params);
  @if(!icicle_deform) let input = VertexInput(out.world, normalize(out.normal), out.uv, out.color, out.slot);@if(icicle_deform) let input = VertexInput(out.world, normalize(out.normal), out.uv, out.color, out.slot, vec3f(0.0), 0.0);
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
  var color = vec3f(1.0);
  if (mode != mode_unlit) {
    light_surface(input, v, mode, instances[in.slot].lightmap_texture, instances[in.slot].lightmap_params, instances[in.slot].lightmap_st);
    color = shade(s, input, v, mode);
  }
  if (mode != mode_lighting) { color = model::outline_color(s, color, v).rgb; }
  return Outline(vec4f(color, 1.0), in.slot + 1u);
}
""";

    private const string TransparentImportsWesl = """
import icicle_draw::{view, instances, surface_input, Varyings};
import icicle_view::{in_fog, fog_volume_before};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_draw::view_mode::{mode_unlit, mode_lighting, neutral_lit};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, Transmission};
import icicle::gi::lightmap_has_direct;
""";

    private const string TransparentBodyWesl = PickedVertex + Shade + """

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

// How many meters it is from a point along `toward` to a depth of the picture; the sky is far behind everything.
@if(icicle_through) fn meters_to(origin: vec3f, toward: vec3f, depth: f32) -> f32 {
  let at = view.clip_from_world * vec4f(origin, 1.0);
  let step = view.clip_from_world * vec4f(toward, 0.0);
  let nearer = step.z - depth * step.w;
  return select((depth * at.w - at.z) / nearer, 1e9, depth <= 0.0 || abs(nearer) < 1e-9);
}

// Where a point is on the picture.
@if(icicle_through) fn place_of(at: vec3f) -> vec2f {
  let clip = view.clip_from_world * vec4f(at, 1.0);
  let half = 0.5 / vec2f(textureDimensions(behind));
  return clamp(clip.xy / clip.w * vec2f(0.5, -0.5) + 0.5, half, 1.0 - half);
}
// What the picture shows where a point is on it.
@if(icicle_through) fn met_at(at: vec3f) -> vec3f {
  let eye = view.camera.xyz;
  let way = normalize(at - eye);
  return eye + way * meters_to(eye, way, textureLoad(behind, vec2i(place_of(at) * vec2f(textureDimensions(behind))), 0).a);
}

// Where a ray is on the picture at `t` of its way, near its start in small steps, and the depth of what the picture shows there.
@if(icicle_through) fn place_on(start: vec3f, way: vec3f, t: f32) -> vec2f {
  return (start.xy + way.xy * t * t) * vec2f(0.5, -0.5) + 0.5;
}
@if(icicle_through) fn depth_behind(start: vec3f, way: vec3f, t: f32) -> f32 {
  let size = vec2f(textureDimensions(behind));
  // Between two pixels there is no depth of anything.
  return textureLoad(behind, vec2i(min(place_on(start, way, t) * size, size - 1.0)), 0).a;
}

// What the picture behind shows in a direction from a point, and how surely that is what one would see there.
@if(icicle_through) fn mirrored_at(world: vec3f, toward: vec3f) -> vec4f {
  const steps = 20.0;
  let eye = view.camera.xyz;
  let from_clip = view.clip_from_world * vec4f(world, 1.0);
  let step_clip = view.clip_from_world * vec4f(toward, 0.0);
  // On the picture a ray hardly gets any further after that.
  var reach = 400.0;
  if (step_clip.w < 0.0) { reach = min(reach, (from_clip.w - 0.1) / -step_clip.w); }
  let to_clip = from_clip + step_clip * reach;
  let start = from_clip.xyz / from_clip.w;
  let way = to_clip.xyz / to_clip.w - start;
  var last = 0.0;
  for (var i = 1.0; i <= steps; i += 1.0) {
    var high = i / steps;
    if (any(abs(start.xy + way.xy * high * high) > vec2f(1.0))) { break; }
    if (depth_behind(start, way, high) > start.z + way.z * high * high) {
      var low = last;
      for (var k = 0u; k < 5u; k++) {
        let middle = 0.5 * (low + high);
        if (depth_behind(start, way, middle) > start.z + way.z * middle * middle) { high = middle; } else { low = middle; }
      }
      let at = world + toward * meters_to(world, toward, start.z + way.z * high * high) - eye;
      // A ray that passes far behind a thing does not end there. Far away one cannot tell, and what shows would be holes.
      if (length(at) - meters_to(eye, normalize(at), depth_behind(start, way, high)) < 1.5 + 0.1 * length(at)) {
        let edge = 1.0 - abs(start.xy + way.xy * high * high);
        return vec4f(textureSampleLevel(behind, behind_sampler, place_on(start, way, high), 1.0).rgb, saturate(min(edge.x, edge.y) * 6.0));
      }
      high = i / steps;
    }
    last = high;
  }
  return vec4f(0.0);
}

@if(!icicle_through) @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return picked_vertex(v, i, view.clip_from_world);
}
@if(icicle_through) @vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = picked_vertex(v, i, view.clip_from_world);
  if ((instances[out.slot].flags & icicle_instance_pool::instance_past_far) != 0u) { out.clip.z = max(out.clip.z, 0.0); }
  return out;
}

fn shade_transparent(in: Varyings, front: bool) -> vec4f {
  let input = surface_input(in, front);
  let h = header(in.material);
  let s = model::surface(params::load(h.params), input);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.mode.x;
  light_surface(input, v, mode, instances[in.slot].lightmap_texture, instances[in.slot].lightmap_params, instances[in.slot].lightmap_st);
  let lit = shade(s, input, v, mode);
  let c = model::resolve(s, lit, v);
  let a = saturate(c.a);
  var rgb = select(c.rgb * a, c.rgb, model_resolve_premultiplied);
  if (mode == mode_lighting) { rgb = lit * a; }
  var hides = vec3f(a);
  @if(icicle_see_through) var through = vec3f(0.0);
  @if(icicle_see_through && !icicle_through) if (mode != mode_lighting) {
    let world = instances[in.slot].world;
    let volume = abs(dot(world[0].xyz, cross(world[1].xyz, world[2].xyz)));
    let t = model::transmission(s, v, pow(volume, 1.0 / 3.0));
    through = seen_through(in, t);
    // The picture behind has its fog already.
    hides *= 1.0 - t.tint;
  }@if(icicle_through) if (mode != mode_lighting) {
    let met = met_at(in.world) - in.world;
    let aside = model::transmission(s, v, 1.0).path * min(abs(dot(met, input.normal)), 2.0);
    var to = in.world - v * min(length(met), 8.0) + aside;
    var seen = met_at(to) - in.world;
    // What is not under the surface is only in the way of the bent view.
    if (dot(seen, input.normal) > 0.0) {
      to = in.world;
      seen = met;
    }
    let uv = place_of(to);
    let toward = model::mirror(s, v);
    var mirrored = vec4f(0.0);
    if (view.mode.z != 0u && any(toward != vec3f(0.0))) { mirrored = mirrored_at(in.world, toward); }
    let body = model::through(s, input, v, seen, mirrored);
    through = body.left * textureSampleLevel(behind, behind_sampler, uv, 0.0).rgb;
    rgb += body.light;
    hides *= 1.0 - body.left;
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
