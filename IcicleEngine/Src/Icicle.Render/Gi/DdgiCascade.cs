using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.Gi;

public enum GiPreset
{
    Test,
    Low,
    Medium,
    High,
}

public sealed record GiPresetSpec(
    int CascadeCount,
    int SdfResolution,
    (int X, int Y, int Z) ProbeDims,
    float BaseSpacing,
    float[] CascadeRadii,
    int RaysPerProbe);

public static class GiPresets
{
    public static readonly GiPresetSpec Test = new(1, 32, (8, 4, 8), 1f, [8f], 32);
    public static readonly GiPresetSpec Low = new(2, 48, (8, 6, 8), 1f, [8f, 24f], 96);
    public static readonly GiPresetSpec Medium = new(2, 64, (16, 8, 16), 1f, [8f, 24f], 128);
    public static readonly GiPresetSpec High = new(3, 80, (16, 8, 16), 1f, [8f, 24f, 72f], 192);

    public static GiPresetSpec Of(GiPreset preset) => preset switch
    {
        GiPreset.Test => Test,
        GiPreset.Low => Low,
        GiPreset.High => High,
        _ => Medium,
    };

    public static GiPreset Parse(string? name) => (name?.ToLowerInvariant()) switch
    {
        "test" => GiPreset.Test,
        "low" => GiPreset.Low,
        "high" => GiPreset.High,
        _ => GiPreset.Medium,
    };

    public static string ToWireName(this GiPreset preset) => preset switch
    {
        GiPreset.Test => "test",
        GiPreset.Low => "low",
        GiPreset.High => "high",
        _ => "medium",
    };

    public static float[] ResolveRadii(GiPreset preset, ReadOnlySpan<float> overrideRadii)
    {
        var spec = Of(preset);
        var result = new float[spec.CascadeRadii.Length];
        for (var i = 0; i < result.Length; i++)
        {
            var v = i < overrideRadii.Length ? overrideRadii[i] : 0f;
            result[i] = v > 0f ? v : spec.CascadeRadii[i];
        }
        return result;
    }
}

public sealed record DdgiFrameParams
{
    public (float X, float Y, float Z) CameraPos { get; init; }
    public (float X, float Y, float Z) CameraForward { get; init; }
    public float GiIntensity { get; init; } = 1f;
    public float Hysteresis { get; init; } = 0.98f;
    public float NormalBias { get; init; } = 0.2f;
    public float ViewBias { get; init; } = 0.1f;
    public float BounceIntensity { get; init; } = 1f;
    public bool RelocationEnabled { get; init; } = true;
}

public sealed record DdgiStats(
    GiPreset Preset,
    int CascadeCount,
    int[] ProbeDims,
    int TotalProbes,
    int RaysPerProbe,
    int FrameIndex);

/// <summary>
/// Multi-cascade Dynamic Diffuse Global Illumination probe grid (<c>gi.ddgi_relocate</c>,
/// <c>gi.ddgi_fallback</c> 3D Jump Flood, <c>gi.ddgi_trace</c> Global SDF + local Mesh SDF sphere trace,
/// and <c>gi.ddgi_update</c> octahedral irradiance + Chebyshev distance moment atlases with toroidal scrolling).
/// Uses <c>rg16float</c> distance atlas when <c>texture-formats-tier1</c> is enabled, otherwise <c>rgba16float</c>.
/// </summary>
public sealed class DdgiCascade : IDisposable
{
    private sealed class DdgiHistoryState(int frameIndex, (int X, int Y, int Z)[] origins, float[] cascadeRadii)
    {
        public int FrameIndex = frameIndex;
        public readonly (int X, int Y, int Z)[] Origins = origins;
        public readonly float[] CascadeRadii = cascadeRadii;
    }

    private sealed record ProbeBuffers(
        IGpuBuffer Fallback0,
        IGpuBuffer Fallback1,
        IGpuBuffer Rays,
        int Cols,
        int Rows,
        int ProbesPerCascade,
        int TotalProbes);

    private const string RayDirWesl = """
const two_pi = 6.28318530718;
const golden_ratio = 1.61803398875;

fn spherical_fibonacci(i: u32, n: u32) -> vec3f {
  let phi = two_pi * fract(f32(i) / golden_ratio);
  let cos_theta = 1.0 - (2.0 * f32(i) + 1.0) / f32(n);
  let sin_theta = sqrt(saturate(1.0 - cos_theta * cos_theta));
  return vec3f(cos(phi) * sin_theta, sin(phi) * sin_theta, cos_theta);
}

fn ddgi_hash_u32(x: u32) -> u32 {
  var h = x * 0x9e3779b9u;
  h ^= h >> 16u;
  h *= 0x85ebca6bu;
  h ^= h >> 13u;
  h *= 0xc2b2ae35u;
  h ^= h >> 16u;
  return h;
}

fn ddgi_probe_quat(grid_coord: vec3i) -> vec4f {
  let seed = ddgi_hash_u32(
    (bitcast<u32>(grid_coord.x) * 73856093u) ^
    (bitcast<u32>(grid_coord.y) * 19349663u) ^
    (bitcast<u32>(grid_coord.z) * 83492791u),
  );
  let u1 = f32(seed & 0xffffu) / 65536.0;
  let u2 = f32((seed >> 16u) & 0xffffu) / 65536.0;
  let u3 = f32(ddgi_hash_u32(seed ^ 0x6c62272eu) & 0xffffu) / 65536.0;
  let a = sqrt(max(0.0, 1.0 - u1));
  let b = sqrt(max(0.0, u1));
  let t2 = two_pi * u2;
  let t3 = two_pi * u3;
  return vec4f(a * sin(t2), a * cos(t2), b * sin(t3), b * cos(t3));
}

fn ddgi_rotate_quat(v: vec3f, q: vec4f) -> vec3f {
  let t = 2.0 * cross(q.xyz, v);
  return v + q.w * t + cross(q.xyz, t);
}

fn probe_ray_dir(ray_idx: u32, ray_count: u32, grid_coord: vec3i) -> vec3f {
  let base = spherical_fibonacci(ray_idx, ray_count);
  let per_probe = ddgi_rotate_quat(base, ddgi_probe_quat(grid_coord));
  return normalize(vec3f(
    dot(ddgi.ray_rot0.xyz, per_probe),
    dot(ddgi.ray_rot1.xyz, per_probe),
    dot(ddgi.ray_rot2.xyz, per_probe),
  ));
}
""";

    private static readonly string TraceShader = """
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_cascade_origin,
  ddgi_toroidal_slot,
  ddgi_slot_to_grid,
  ddgi_atlas_uv,
  ddgi_select_cascade_ex,
  ddgi_probes,
};
import icicle_ddgi_sdf::{
  GlobalSdfUniforms,
  global_sdf_select_cascade,
  sample_global_sdf,
  sample_global_sdf_cascade,
  trace_global_sdf_shadow,
};
import icicle_instance_pool::Instance;
import icicle_instance_sdf::instance_sdf;

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf: texture_3d<f32>;
@group(0) @binding(3) var global_surface: texture_3d<f32>;
@group(0) @binding(4) var sdf_sampler: sampler;
@group(0) @binding(5) var prev_irradiance: texture_2d_array<f32>;
@group(0) @binding(6) var prev_distance: texture_2d_array<f32>;
@group(0) @binding(7) var ddgi_sampler: sampler;
@group(0) @binding(9) var<storage, read_write> rays: array<vec4f>;
@group(0) @binding(10) var global_nearest: texture_3d<u32>;
@group(0) @binding(11) var<storage, read> instances: array<Instance>;

struct DdgiLight {
  pos_range: vec4f,
  dir_kind: vec4f,
  color_inner: vec4f,
  spot_outer: vec4f,
}

struct DdgiLightBuffer {
  count: u32,
  _pad0: u32,
  _pad1: u32,
  _pad2: u32,
  lights: array<DdgiLight>,
}

@group(0) @binding(13) var<storage, read> scene_lights: DdgiLightBuffer;

const no_instance = 0u;

struct Cell {
  base: vec3i,
  f: vec3f,
  lo: vec3i,
  hi: vec3i,
}

fn cell_at(cascade: u32, p: vec3f) -> Cell {
  let c = sdf_cfg.cascades[cascade];
  let n = f32(sdf_cfg.info.y);
  let g = clamp((p - c.xyz) / c.w + 0.5 * n - 0.5, vec3f(0.0), vec3f(n - 1.0));
  let base = vec3i(floor(g));
  let x0 = i32(cascade * sdf_cfg.info.y);
  return Cell(base + vec3i(x0, 0, 0), g - floor(g), vec3i(x0, 0, 0), vec3i(x0 + i32(n) - 1, vec2i(i32(n) - 1)));
}

fn cell_corner(cell: Cell, k: u32) -> vec3i {
  let off = vec3i(i32(k & 1u), i32((k >> 1u) & 1u), i32((k >> 2u) & 1u));
  return clamp(cell.base + off, cell.lo, cell.hi);
}

struct Nearest {
  distance: f32,
  normal: vec3f,
  instance: u32,
}

fn nearest_instance(cascade: u32, p: vec3f) -> Nearest {
  let cell = cell_at(cascade, p);
  var last = no_instance;
  var first = no_instance;
  var best = Nearest(1e4, vec3f(0.0), no_instance);
  for (var k = 0u; k < 8u; k++) {
    let id = textureLoad(global_nearest, cell_corner(cell, k), 0).r;
    if (id == no_instance || id == last || id == first) { continue; }
    if (first == no_instance) { first = id; }
    last = id;
    let s = instance_sdf(instances[id - 1u], p);
    if (s.valid && s.distance < best.distance) { best = Nearest(s.distance, s.normal, id); }
  }
  return best;
}

struct RayHit {
  hit: bool,
  unknown: bool,
  t: f32,
  cascade: u32,
  instance: u32,
  normal: vec3f,
}

fn trace_scene(origin: vec3f, dir: vec3f, t_max: f32) -> RayHit {
  let count = sdf_cfg.info.x;
  var t = 0.0;
  let miss = RayHit(false, false, t_max, 0u, no_instance, vec3f(0.0));
  for (var step = 0u; step < 96u; step++) {
    if (t >= t_max) { return miss; }
    let p = origin + dir * t;
    let ci = global_sdf_select_cascade(sdf_cfg, p, 0.5);
    if (ci >= count) { return miss; }
    let voxel = sdf_cfg.cascades[ci].w;
    let d = sample_global_sdf_cascade(global_sdf, sdf_sampler, sdf_cfg, ci, p);
    if (d >= 0.75 * voxel) {
      t += d;
      continue;
    }
    let near = nearest_instance(ci, p);
    if (near.instance == no_instance) {
      t += max(d, 0.25 * voxel);
      continue;
    }
    if (step == 0u && near.distance < 0.0) { return RayHit(true, true, 0.0, ci, near.instance, near.normal); }
    if (near.distance < 0.02 * voxel) {
      let back = min(near.distance, 0.0) / max(-dot(dir, near.normal), 0.2);
      return RayHit(true, false, max(t + back, 0.0), ci, near.instance, near.normal);
    }
    t += clamp(near.distance, 0.05 * voxel, voxel);
  }
  return RayHit(false, true, t, 0u, no_instance, vec3f(0.0));
}

fn hemisphere_dir(n: vec3f, ray: u32) -> vec3f {
  let h = ddgi_hash_u32(ray ^ (ddgi.info.z * 0x9e3779b9u));
  let z = 1.0 - 2.0 * (f32(h & 0xffffu) + 0.5) / 65536.0;
  let phi = two_pi * f32(h >> 16u) / 65536.0;
  let r = sqrt(1.0 - z * z);
  let d = n + vec3f(r * cos(phi), r * sin(phi), z) * 0.999;
  return d / length(d);
}

struct HitSurface {
  albedo: vec3f,
  emissive: vec3f,
}

fn hit_surface(cascade: u32, p: vec3f, instance: u32) -> HitSurface {
  let cell = cell_at(cascade, p);
  var sum = vec4f(0.0);
  var emissive = vec3f(0.0);
  for (var k = 0u; k < 8u; k++) {
    let at = cell_corner(cell, k);
    if (textureLoad(global_nearest, at, 0).r != instance) { continue; }
    let off = vec3f(f32(k & 1u), f32((k >> 1u) & 1u), f32((k >> 2u) & 1u));
    let w3 = mix(1.0 - cell.f, cell.f, off);
    let w = w3.x * w3.y * w3.z + 1e-4;
    let s = textureLoad(global_surface, at, 0).rgb;
    sum += vec4f(s * s, 1.0) * w;
    emissive += textureLoad(global_sdf, at, 0).gba * w;
  }
  return HitSurface(sum.rgb / max(sum.w, 1e-6), max(emissive / max(sum.w, 1e-6), vec3f(0.0)));
}

const pi = 3.14159265359;
""" + DdgiBinding.DdgiCageWesl + RayDirWesl + """
@compute @workgroup_size(64) fn trace(@builtin(global_invocation_id) id: vec3u) {
  let rays_per_probe = ddgi.info.y;
  let probes_per_cascade = ddgi.grid_dims.w;
  let total_probes = ddgi.info.x * probes_per_cascade;
  let total_rays = total_probes * rays_per_probe;
  let idx = id.x;
  if (idx >= total_rays) { return; }

  let probe_global = idx / rays_per_probe;
  let ray_idx = idx - probe_global * rays_per_probe;
  let p_state = ddgi_probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let cascade = probe_global / probes_per_cascade;
  let local_probe = probe_global - cascade * probes_per_cascade;

  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let row = local_probe / cols;
  let col = local_probe - row * cols;
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let spacing = ddgi.cascade_origins[cascade].w;
  let min_grid = origin_i - dims / 2;
  let grid_coord = ddgi_slot_to_grid(slot, min_grid, dims);

  let probe_pos = vec3f(grid_coord) * spacing + p_state.xyz;
  let ray_dir = probe_ray_dir(ray_idx, rays_per_probe, grid_coord);
  let max_dist = spacing * f32(max(dims.x, dims.z)) * ddgi.tuning.w;

  let hit = trace_scene(probe_pos, ray_dir, max_dist);
  if (hit.unknown) {
    rays[idx] = vec4f(0.0, 0.0, 0.0, -max(hit.t, 0.02));
    return;
  }
  if (!hit.hit) {
    let sky = mix(ddgi.ground.rgb, ddgi.sky.rgb, saturate(ray_dir.y * 0.5 + 0.5));
    rays[idx] = vec4f(sky, max_dist);
    return;
  }

  let voxel = sdf_cfg.cascades[hit.cascade].w;
  let hit_pos = probe_pos + ray_dir * hit.t;
  let n_hit = hit.normal;
  let surf = hit_surface(hit.cascade, hit_pos, hit.instance);
  let albedo = surf.albedo;

  let shadow_origin = hit_pos + n_hit * (0.75 * voxel);
  let sun_dir = normalize(ddgi.sun_direction.xyz);
  let ndl = max(dot(n_hit, sun_dir), 0.0);
  var sun_vis = 0.0;
  if (ndl > 0.0 && any(ddgi.sun_color.rgb > vec3f(0.0))) {
    sun_vis = trace_global_sdf_shadow(
      global_sdf,
      sdf_sampler,
      sdf_cfg,
      shadow_origin,
      sun_dir,
      max_dist,
      32u,
    );
  }
  var direct = (ddgi.sun_color.rgb * ndl * sun_vis) / pi;

  // Evaluate dynamic lights (extra directionals + all point & spot lights; primary sun is excluded by extraction).
  let dyn_count = min(scene_lights.count, min(256u, arrayLength(&scene_lights.lights)));
  for (var li = 0u; li < dyn_count; li++) {
    let gl = scene_lights.lights[li];
    let kind = u32(gl.dir_kind.w + 0.5);
    var l_dir = gl.dir_kind.xyz;
    var l_rad = gl.color_inner.rgb;
    var l_max_t = max_dist;
    if (kind != 0u) {
      let to_light = gl.pos_range.xyz - hit_pos;
      let dist_sq = dot(to_light, to_light);
      let range = max(gl.pos_range.w, 1e-4);
      if (dist_sq >= range * range) { continue; }
      let dist = sqrt(dist_sq);
      l_dir = to_light / max(dist, 1e-5);
      let ratio = dist / range;
      let ratio2 = ratio * ratio;
      let win = max(0.0, 1.0 - ratio2 * ratio2);
      var atten = (win * win) / (dist_sq + 0.01);
      if (kind == 2u) {
        let cos_theta = dot(-l_dir, gl.dir_kind.xyz);
        let cos_outer = gl.spot_outer.x;
        let cos_inner = max(gl.color_inner.w, cos_outer + 1e-4);
        let cone = saturate((cos_theta - cos_outer) / (cos_inner - cos_outer));
        if (cone <= 0.0) { continue; }
        atten *= cone * cone;
      }
      l_rad *= atten;
      l_max_t = max(dist - voxel, 0.0);
    }
    let l_ndl = dot(n_hit, l_dir);
    if (l_ndl <= 0.0 || !any(l_rad > vec3f(0.0))) { continue; }
    var l_vis = 1.0;
    if (l_max_t > 0.0) {
      l_vis = trace_global_sdf_shadow(
        global_sdf,
        sdf_sampler,
        sdf_cfg,
        shadow_origin,
        l_dir,
        l_max_t,
        16u,
      );
    }
    direct += (l_rad * l_ndl * l_vis) / pi;
  }

  var indirect = vec3f(0.0);
  let bounce = ddgi.tuning.z;
  if (ddgi.info.z > 0u && (ddgi.info.w & 2u) == 0u && bounce > 0.0) {
    let prev_c = min(ddgi_select_cascade_ex(ddgi, hit_pos, true), ddgi.info.x - 1u);
    let prev = ddgi_sample_cascade_ex(
      ddgi,
      prev_irradiance,
      prev_distance,
      ddgi_sampler,
      sdf_cfg,
      global_sdf,
      sdf_sampler,
      prev_c,
      hit_pos,
      n_hit,
      -ray_dir,
      n_hit,
      true,
    );
    if (prev.w > 1e-5) {
      indirect = prev.rgb;
      let near_origin = hit_pos + n_hit * (0.1 * voxel);
      let near_dir = hemisphere_dir(n_hit, idx);
      let near = trace_scene(near_origin, near_dir, 1.5 * ddgi.cascade_origins[prev_c].w);
      if (near.hit) {
        let near_surf = hit_surface(near.cascade, near_origin + near_dir * near.t, near.instance);
        indirect = prev.rgb * near_surf.albedo + near_surf.emissive;
      }
    }
  }

  let radiance = direct * albedo + indirect * min(albedo * bounce, vec3f(0.95)) + surf.emissive;
  rays[idx] = vec4f(max(radiance, vec3f(0.0)), hit.t + 0.05 * spacing);
}
""";

    private static string BuildUpdateShader(string distanceFormatWgsl) => $$"""
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_oct_decode,
  ddgi_oct_border_source,
  ddgi_slot_to_grid,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<storage, read> rays: array<vec4f>;
@group(0) @binding(2) var<storage, read> probes: array<vec4f>;
@group(0) @binding(3) var prev_irradiance: texture_2d_array<f32>;
@group(0) @binding(4) var prev_distance: texture_2d_array<f32>;
@group(0) @binding(5) var curr_irradiance: texture_storage_2d_array<rgba16float, write>;
@group(0) @binding(6) var curr_distance: texture_storage_2d_array<{{distanceFormatWgsl}}, write>;

const max_rays = 256u;
var<workgroup> irrad_tile: array<vec4f, 64>;
var<workgroup> prev_tile: array<vec4f, 64>;
var<workgroup> dist_tile: array<vec2f, 256>;
var<workgroup> ray_dirs: array<vec3f, max_rays>;
var<workgroup> ray_values: array<vec4f, max_rays>;
{{RayDirWesl}}
fn probe_grid_coord(cascade: u32, col: u32, row: u32) -> vec3i {
  let dims = vec3i(ddgi.grid_dims.xyz);
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  return ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
}

fn probe_is_new(cascade: u32, grid_coord: vec3i) -> bool {
  if (ddgi.info.z == 0u || (ddgi.info.w & 2u) != 0u || ddgi.prev_origins[cascade].w > 0.5) {
    return true;
  }
  let dims = vec3i(ddgi.grid_dims.xyz);
  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let prev_min = prev_origin_i - dims / 2;
  let prev_max = prev_min + dims - vec3i(1);
  return any(grid_coord < prev_min) || any(grid_coord > prev_max);
}

@compute @workgroup_size(8, 8, 1) fn update_irradiance(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(local_invocation_index) li: u32,
) {
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let col = wg.x;
  let row = wg.y;
  let cascade = wg.z;
  if (col >= cols || row >= dims.y || cascade >= ddgi.info.x) { return; }

  let probe_global = cascade * ddgi.grid_dims.w + row * cols + col;
  let p_state = probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let grid_coord = probe_grid_coord(cascade, col, row);
  let force_reset = probe_is_new(cascade, grid_coord) || (p_state.w > 1.5 && p_state.w < 2.5);
  let is_inner = lid.x >= 1u && lid.x <= 6u && lid.y >= 1u && lid.y <= 6u;

  for (var i = li; i < ray_count; i += 64u) {
    ray_dirs[i] = probe_ray_dir(i, ray_count, grid_coord);
    ray_values[i] = rays[ray_base + i];
  }
  workgroupBarrier();

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 6.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_rad = vec3f(0.0);
    var sum_w = 0.0;
    for (var i = 0u; i < ray_count; i++) {
      let r = ray_values[i];
      if (r.w < 0.0) { continue; }
      let ray_dir = ray_dirs[i];
      let w = max(dot(dir, ray_dir), 0.0);
      if (w > 1e-5) {
        sum_rad += r.rgb * w;
        sum_w += w;
      }
    }

    var new_lin = vec3f(0.0);
    if (sum_w > 1e-5) { new_lin = max(sum_rad / sum_w, vec3f(0.0)); }
    let coord = vec2u(col * {{DdgiBinding.IrradianceTile}}u + lid.x, row * {{DdgiBinding.IrradianceTile}}u + lid.y);
    irrad_tile[lid.y * 8u + lid.x] = vec4f(new_lin, select(0.0, 1.0, sum_w > 1e-5));
    prev_tile[lid.y * 8u + lid.x] = textureLoad(prev_irradiance, coord, cascade, 0);
  }

  workgroupBarrier();

  var new_mean = 0.0;
  var prev_mean = 0.0;
  for (var y = 1u; y <= 6u; y++) {
    for (var x = 1u; x <= 6u; x++) {
      new_mean += dot(irrad_tile[y * 8u + x].rgb, vec3f(1.0));
      prev_mean += dot(prev_tile[y * 8u + x].rgb, vec3f(1.0));
    }
  }
  let change = abs(new_mean - prev_mean) / max(max(new_mean, prev_mean), 1e-4);

  var at = lid.xy;
  if (!is_inner) { at = ddgi_oct_border_source(lid.xy, {{DdgiBinding.IrradianceTile}}u); }
  let fresh = irrad_tile[at.y * 8u + at.x];
  let prev = prev_tile[at.y * 8u + at.x];
  var frames = select(prev.a, 0.0, force_reset);
  if (change > 0.5) { frames = min(frames, 4.0); }
  let h = min(frames / (frames + 1.0), ddgi.params.x);
  var out = vec4f(mix(fresh.rgb, prev.rgb, h), min(frames + 1.0, 256.0));
  if (fresh.a == 0.0) { out = select(prev, vec4f(0.0), force_reset); }
  let out_coord = vec2u(col * {{DdgiBinding.IrradianceTile}}u + lid.x, row * {{DdgiBinding.IrradianceTile}}u + lid.y);
  textureStore(curr_irradiance, out_coord, cascade, out);
}

@compute @workgroup_size(16, 16, 1) fn update_distance(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(local_invocation_index) li: u32,
) {
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let col = wg.x;
  let row = wg.y;
  let cascade = wg.z;
  if (col >= cols || row >= dims.y || cascade >= ddgi.info.x) { return; }

  let probe_global = cascade * ddgi.grid_dims.w + row * cols + col;
  let p_state = probes[probe_global];
  if (!ddgi_probe_is_active(p_state.w)) { return; }

  let ray_base = probe_global * ddgi.info.y;
  let ray_count = ddgi.info.y;
  let spacing = ddgi.cascade_origins[cascade].w;
  let max_d = 2.6 * spacing;
  let sharpness = ddgi.tuning.y;
  let grid_coord = probe_grid_coord(cascade, col, row);
  let force_reset = probe_is_new(cascade, grid_coord) || (p_state.w > 1.5 && p_state.w < 2.5);
  let is_inner = lid.x >= 1u && lid.x <= 14u && lid.y >= 1u && lid.y <= 14u;

  for (var i = li; i < ray_count; i += 256u) {
    ray_dirs[i] = probe_ray_dir(i, ray_count, grid_coord);
    ray_values[i] = rays[ray_base + i];
  }
  workgroupBarrier();

  if (is_inner) {
    let oct = ((vec2f(f32(lid.x - 1u), f32(lid.y - 1u)) + 0.5) / 14.0) * 2.0 - 1.0;
    let dir = ddgi_oct_decode(oct);

    var sum_d = 0.0;
    var sum_d2 = 0.0;
    var sum_w = 0.0;
    for (var i = 0u; i < ray_count; i++) {
      let r = ray_values[i];
      let ray_dir = ray_dirs[i];
      let ndr = max(dot(dir, ray_dir), 0.0);
      let w = pow(ndr, sharpness);
      if (w > 1e-9) {
        let d = min(abs(r.w), max_d);
        sum_d += d * w;
        sum_d2 += d * d * w;
        sum_w += w;
      }
    }

    let coord = vec2u(col * {{DdgiBinding.DistanceTile}}u + lid.x, row * {{DdgiBinding.DistanceTile}}u + lid.y);
    let prev_m = textureLoad(prev_distance, coord, cascade, 0).rg;
    var out_m = prev_m;
    if (sum_w > 1e-9) {
      let new_m = vec2f(sum_d / sum_w, sum_d2 / sum_w);
      let own = vec2u(col * {{DdgiBinding.IrradianceTile}}u + 1u, row * {{DdgiBinding.IrradianceTile}}u + 1u);
      let frames = select(textureLoad(prev_irradiance, own, cascade, 0).a, 0.0, force_reset);
      out_m = mix(new_m, prev_m, min(frames / (frames + 1.0), ddgi.params.x));
    } else if (force_reset) {
      out_m = vec2f(max_d, max_d * max_d);
    }
    dist_tile[lid.y * 16u + lid.x] = out_m;
  }

  workgroupBarrier();

  var final_m: vec2f;
  if (is_inner) {
    final_m = dist_tile[lid.y * 16u + lid.x];
  } else {
    let src = ddgi_oct_border_source(lid.xy, {{DdgiBinding.DistanceTile}}u);
    final_m = dist_tile[src.y * 16u + src.x];
  }
  let out_coord = vec2u(col * {{DdgiBinding.DistanceTile}}u + lid.x, row * {{DdgiBinding.DistanceTile}}u + lid.y);
  textureStore(curr_distance, out_coord, cascade, vec4f(final_m.x, final_m.y, 0.0, 1.0));
}
""";

    private const string RelocateShader = """
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_slot_to_grid,
};
import icicle_ddgi_sdf::{
  GlobalSdfUniforms,
  global_sdf_select_cascade,
  sample_global_sdf,
  sample_global_sdf_gradient,
  trace_global_sdf,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf: texture_3d<f32>;
@group(0) @binding(3) var sdf_sampler: sampler;
@group(0) @binding(4) var<storage, read_write> probes: array<vec4f>;
@group(0) @binding(5) var<storage, read> prev_probes: array<vec4f>;

@compute @workgroup_size(64) fn relocate(@builtin(global_invocation_id) id: vec3u) {
  let probes_per_cascade = ddgi.grid_dims.w;
  let total_probes = ddgi.info.x * probes_per_cascade;
  let probe_global = id.x;
  if (probe_global >= total_probes) { return; }

  let cascade = probe_global / probes_per_cascade;
  let local_probe = probe_global - cascade * probes_per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let row = local_probe / cols;
  let col = local_probe - row * cols;
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let spacing = ddgi.cascade_origins[cascade].w;
  let grid_coord = ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
  let prev_origin_i = vec3i(round(ddgi.prev_origins[cascade].xyz));
  let prev_min = prev_origin_i - dims / 2;
  let prev_max = prev_min + dims - vec3i(1);
  let is_new = ddgi.info.z == 0u || (ddgi.info.w & 2u) != 0u ||
    ddgi.prev_origins[cascade].w > 0.5 || any(grid_coord < prev_min) || any(grid_coord > prev_max);

  let p_state = prev_probes[probe_global];
  let was_active = !is_new && ddgi_probe_is_active(p_state.w);
  let prev_offset = select(vec3f(0.0), p_state.xyz, was_active);
  let base_pos = vec3f(grid_coord) * spacing;

  if (sdf_cfg.info.x == 0u) {
    probes[probe_global] = vec4f(vec3f(0.0), select(0.0, 2.0, !was_active));
    return;
  }

  let sdf_ci = global_sdf_select_cascade(sdf_cfg, base_pos, 0.5);
  let sdf_voxel = select(
    sdf_cfg.cascades[sdf_cfg.info.x - 1u].w,
    sdf_cfg.cascades[sdf_ci].w,
    sdf_ci < sdf_cfg.info.x,
  );
  let voxel_limit = 0.8 * sdf_voxel;
  let relocate_limit = 0.45 * spacing;

  if ((ddgi.info.w & 1u) == 0u) {
    let base_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos);
    if (base_sdf < -0.05 * spacing) {
      probes[probe_global] = vec4f(0.0, 0.0, 0.0, 1.0);
    } else {
      probes[probe_global] = vec4f(0.0, 0.0, 0.0, select(0.0, 2.0, !was_active));
    }
    return;
  }

  let cur_pos = base_pos + prev_offset;
  let cur_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, cur_pos);

  if (was_active && cur_sdf > voxel_limit) {
    probes[probe_global] = vec4f(prev_offset, 0.0);
    return;
  }
  if (!was_active && cur_sdf > voxel_limit) {
    probes[probe_global] = vec4f(0.0, 0.0, 0.0, 2.0);
    return;
  }

  let grad = sample_global_sdf_gradient(global_sdf, sdf_sampler, sdf_cfg, cur_pos, 0.5 * sdf_voxel);
  let push = max(voxel_limit * 1.15 - cur_sdf, 0.0);
  var best_offset = clamp(prev_offset + grad * push, vec3f(-relocate_limit), vec3f(relocate_limit));
  var best_sdf = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos + best_offset);

  if (best_sdf <= voxel_limit) {
    var found_same_side = false;
    var found_valid = false;
    var best_valid_dist = 1e6;
    for (var gx = 0; gx < 4; gx++) {
      let fx = (f32(gx) / 1.5 - 1.0) * relocate_limit;
      for (var gy = 0; gy < 4; gy++) {
        let fy = (f32(gy) / 1.5 - 1.0) * relocate_limit;
        for (var gz = 0; gz < 4; gz++) {
          let fz = (f32(gz) / 1.5 - 1.0) * relocate_limit;
          let try_off = vec3f(fx, fy, fz);
          let d = sample_global_sdf(global_sdf, sdf_sampler, sdf_cfg, base_pos + try_off);
          let dist_from_home = length(try_off);
          let same_side = dot(try_off - prev_offset, grad) >= -0.05 * relocate_limit;
          if (d > voxel_limit) {
            if (same_side) {
              if (!found_same_side || dist_from_home < best_valid_dist) {
                found_same_side = true;
                found_valid = true;
                best_valid_dist = dist_from_home;
                best_sdf = d;
                best_offset = try_off;
              }
            } else if (!found_same_side && (!found_valid || dist_from_home < best_valid_dist)) {
              found_valid = true;
              best_valid_dist = dist_from_home;
              best_sdf = d;
              best_offset = try_off;
            }
          } else if (!found_valid && d > best_sdf) {
            best_sdf = d;
            best_offset = try_off;
          }
        }
      }
    }
  }

  if (best_sdf <= voxel_limit * 0.5) {
    probes[probe_global] = vec4f(0.0, 0.0, 0.0, 1.0);
    return;
  }

  var state = select(0.0, 2.0, !was_active);
  if (was_active) {
    let delta = best_offset - prev_offset;
    let move_dist = length(delta);
    if (move_dist > 0.25 * spacing) {
      let hit = trace_global_sdf(global_sdf, sdf_sampler, sdf_cfg, cur_pos, delta / move_dist, 0.02, move_dist, 16u);
      if (hit.hit && hit.t < move_dist) { state = 2.0; }
    }
  }
  probes[probe_global] = vec4f(best_offset, state);
}
""";

    private const string FallbackShader = """
import icicle_ddgi_common::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_toroidal_slot,
};

@group(0) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(1) var<uniform> jfa: vec4u;
@group(0) @binding(2) var<storage, read> fb_in: array<vec4i>;
@group(0) @binding(3) var<storage, read_write> fb_out: array<vec4i>;
@group(0) @binding(4) var<storage, read_write> probes: array<vec4f>;

fn local_to_probe_index(cascade: u32, local_coord: vec3i) -> u32 {
  let dims = vec3i(ddgi.grid_dims.xyz);
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let min_grid = origin_i - dims / 2;
  let slot = ddgi_toroidal_slot(min_grid + local_coord, dims);
  let cols = u32(dims.x * dims.z);
  let col = u32(slot.x + slot.z * dims.x);
  let row = u32(slot.y);
  return cascade * ddgi.grid_dims.w + row * cols + col;
}

@compute @workgroup_size(64) fn fallback_init(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);

  let p_idx = local_to_probe_index(cascade, local_coord);
  let p_state = probes[p_idx];
  if (ddgi_probe_is_active(p_state.w)) {
    fb_out[lin] = vec4i(local_coord, 1);
  } else {
    fb_out[lin] = vec4i(0, 0, 0, 0);
  }
}

@compute @workgroup_size(64) fn fallback_step(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);
  let step = i32(jfa.x);
  let base = cascade * per_cascade;

  var best = fb_in[lin];
  var best_d2 = 0x7fffffff;
  if (best.w != 0) {
    let diff = best.xyz - local_coord;
    best_d2 = diff.x * diff.x + diff.y * diff.y + diff.z * diff.z;
  }

  for (var oz = -1; oz <= 1; oz++) {
    let nz = lz + oz * step;
    if (nz < 0 || nz >= dims.z) { continue; }
    for (var oy = -1; oy <= 1; oy++) {
      let ny = ly + oy * step;
      if (ny < 0 || ny >= dims.y) { continue; }
      for (var ox = -1; ox <= 1; ox++) {
        let nx = lx + ox * step;
        if (nx < 0 || nx >= dims.x) { continue; }
        let nb_lin = base + (u32(nz) * dy + u32(ny)) * dx + u32(nx);
        let cand = fb_in[nb_lin];
        if (cand.w == 0) { continue; }
        let diff = cand.xyz - local_coord;
        let d2 = diff.x * diff.x + diff.y * diff.y + diff.z * diff.z;
        if (d2 < best_d2) {
          best_d2 = d2;
          best = cand;
        }
      }
    }
  }
  fb_out[lin] = best;
}

@compute @workgroup_size(64) fn fallback_apply(@builtin(global_invocation_id) id: vec3u) {
  let per_cascade = ddgi.grid_dims.w;
  let total = ddgi.info.x * per_cascade;
  let lin = id.x;
  if (lin >= total) { return; }

  let cascade = lin / per_cascade;
  let rem = lin - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let dx = u32(dims.x);
  let dy = u32(dims.y);
  let lx = i32(rem % dx);
  let ly = i32((rem / dx) % dy);
  let lz = i32(rem / (dx * dy));
  let local_coord = vec3i(lx, ly, lz);

  let p_idx = local_to_probe_index(cascade, local_coord);
  let p_state = probes[p_idx];
  if (ddgi_probe_is_active(p_state.w)) { return; }

  let best = fb_in[lin];
  if (best.w == 0) {
    probes[p_idx] = vec4f(0.0, 0.0, 0.0, 3.0);
    return;
  }

  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let min_grid = origin_i - dims / 2;
  let fb_slot = ddgi_toroidal_slot(min_grid + best.xyz, dims);
  let fb_col = u32(fb_slot.x + fb_slot.z * dims.x);
  let fb_row = u32(fb_slot.y);
  let fb_dist = length(vec3f(best.xyz - local_coord));
  probes[p_idx] = vec4f(f32(fb_col), f32(fb_row), fb_dist, 1.0);
}
""";

    private static readonly IReadOnlyDictionary<string, int> TraceConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ddgi_probes_group"] = 0,
            ["ddgi_probes_binding"] = 8,
            ["mesh_sdf_group"] = 0,
            ["mesh_sdf_binding"] = 12,
        };

    private static readonly GpuTextureViewDescriptor ArrayView = new() { Dimension = GpuTextureViewDimension.D2Array };

    private readonly GpuSession _session;
    private readonly IFrameInputs _frame;
    private readonly GpuTextureFormat _distanceFormat;
    private readonly IGpuBindGroupLayout _traceLayout;
    private readonly IGpuBindGroupLayout _updateLayout;
    private readonly IGpuBindGroupLayout _relocateLayout;
    private readonly IGpuBindGroupLayout _fallbackLayout;
    private readonly CachedPipeline<IGpuComputePipeline> _tracePipe;
    private readonly CachedPipeline<IGpuComputePipeline> _updateIrradPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _updateDistPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _relocatePipe;
    private readonly CachedPipeline<IGpuComputePipeline> _fallbackInitPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _fallbackStepPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _fallbackApplyPipe;
    private readonly Dictionary<int, IGpuBuffer> _jfaStepBuffers = [];
    private readonly IGpuSampler _sdfSampler;
    private readonly IGpuPipelineLayout[] _pipeLayouts;
    private readonly IGpuSampler _ddgiSampler;
    private readonly IGpuBuffer _uniformBuffer;
    private readonly GrowableBuffer _lightsBuffer;
    private byte[]? _lastLightsRef;
    private GiPreset _preset;
    private GiPresetSpec _spec;
    private float[] _cascadeRadii;
    private int _frameIndex;
    private DdgiFrameParams _params = new();
    private ProbeBuffers _res;

    public GiPreset Preset => _preset;

    private float Hysteresis => Math.Clamp(_params.Hysteresis, 0f, 0.99f);

    /// <summary>Frames after an input change until the probes keep less than 0.5% of what they held before it.</summary>
    public int FramesToConverge => Hysteresis <= 0f ? 1 : (int)Math.Ceiling(Math.Log(0.005) / Math.Log(Hysteresis));

    public GpuTextureFormat DistanceFormat => _distanceFormat;
    public IGpuBuffer UniformBuffer => _uniformBuffer;

    private static readonly ShaderLibrary CommonLibrary = new(
        "icicle_ddgi_common",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = DdgiBinding.DdgiCommonWesl });

    private static readonly ShaderLibrary SdfLibrary = new(
        "icicle_ddgi_sdf",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["./lib.wesl"] = DdgiBinding.GlobalSdfWesl });

    private static readonly ConcurrentDictionary<string, ShaderLibrary> PassesLibraries = new(StringComparer.Ordinal);

    private static ShaderLibrary GetPassesLibrary(string distFmtWgsl) =>
        PassesLibraries.GetOrAdd(distFmtWgsl, static fmt => new ShaderLibrary(
            "icicle_ddgi_passes",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["./trace.wesl"] = TraceShader,
                ["./update.wesl"] = BuildUpdateShader(fmt),
                ["./relocate.wesl"] = RelocateShader,
                ["./fallback.wesl"] = FallbackShader,
            }));

    public DdgiCascade(GpuSession session, IFrameInputs frame, GiPreset preset = GiPreset.Test, ReadOnlySpan<float> cascadeRadii = default)
    {
        _session = session;
        _frame = frame;
        var device = session.Device;
        var tier = session.Tier;
        var hasTier1 = device.Features.Contains("texture-formats-tier1");
        _distanceFormat = hasTier1 ? GpuTextureFormat.Rg16Float : GpuTextureFormat.Rgba16Float;
        var distFmtWgsl = hasTier1 ? "rg16float" : "rgba16float";

        _preset = preset;
        _spec = GiPresets.Of(preset);
        _cascadeRadii = GiPresets.ResolveRadii(preset, cascadeRadii);

        var libraries = new ShaderLibraries();
        libraries.Add(InstancePool.Library);
        libraries.Add(MeshSdfPool.Library);
        libraries.Add(InstanceSdf.Library);
        libraries.Add(CommonLibrary);
        libraries.Add(SdfLibrary);
        libraries.Add(GetPassesLibrary(distFmtWgsl));

        static GpuBindGroupLayoutEntry C(uint b, GpuBufferBindingLayout? buf = null, GpuTextureBindingLayout? tex = null, GpuSamplerBindingLayout? smp = null, GpuStorageTextureBindingLayout? st = null) =>
            new() { Binding = b, Visibility = GpuShaderStage.Compute, Buffer = buf, Texture = tex, Sampler = smp, StorageTexture = st };

        var uBuf = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform };
        var rBuf = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage };
        var wBuf = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage };
        var t3f = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D3 };
        var t3u = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Uint, ViewDimension = GpuTextureViewDimension.D3 };
        var t2af = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array };
        var filt = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering };

        _traceLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.ddgiTrace",
            Entries =
            [
                C(0, buf: uBuf), C(1, buf: uBuf), C(2, tex: t3f), C(3, tex: t3f), C(4, smp: filt),
                C(5, tex: t2af), C(6, tex: t2af), C(7, smp: filt), C(8, buf: rBuf), C(9, buf: wBuf),
                C(10, tex: t3u), C(11, buf: rBuf), C(12, buf: rBuf), C(13, buf: rBuf),
            ],
        });
        _updateLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.ddgiUpdate",
            Entries =
            [
                C(0, buf: uBuf), C(1, buf: rBuf), C(2, buf: rBuf), C(3, tex: t2af), C(4, tex: t2af),
                C(5, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba16Float, ViewDimension = GpuTextureViewDimension.D2Array }),
                C(6, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = _distanceFormat, ViewDimension = GpuTextureViewDimension.D2Array }),
            ],
        });
        _relocateLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.ddgiRelocate",
            Entries = [C(0, buf: uBuf), C(1, buf: uBuf), C(2, tex: t3f), C(3, smp: filt), C(4, buf: wBuf), C(5, buf: rBuf)],
        });
        _fallbackLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.gi.ddgiFallback",
            Entries = [C(0, buf: uBuf), C(1, buf: uBuf), C(2, buf: rBuf), C(3, buf: wBuf), C(4, buf: wBuf)],
        });

        var tracePipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_traceLayout] });
        var updatePipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_updateLayout] });
        var relocatePipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_relocateLayout] });
        var fallbackPipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_fallbackLayout] });
        _pipeLayouts = [tracePipeLayout, updatePipeLayout, relocatePipeLayout, fallbackPipeLayout];

        ShaderSource Link(string root, IReadOnlyDictionary<string, int>? constants = null) =>
            libraries.Link(root, tier, device.Features, null, constants);

        _tracePipe = session.Pipelines.Compute($"icicle.gi.ddgi_trace/{tier}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::trace", TraceConstants),
            new ComputePipelineState { Label = "icicle.gi.ddgi_trace", Layout = tracePipeLayout, Compute = new ComputeStageState { EntryPoint = "trace" } }));
        _updateIrradPipe = session.Pipelines.Compute($"icicle.gi.ddgi_update_irrad/{tier}/{distFmtWgsl}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::update"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_update_irradiance", Layout = updatePipeLayout, Compute = new ComputeStageState { EntryPoint = "update_irradiance" } }));
        _updateDistPipe = session.Pipelines.Compute($"icicle.gi.ddgi_update_dist/{tier}/{distFmtWgsl}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::update"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_update_distance", Layout = updatePipeLayout, Compute = new ComputeStageState { EntryPoint = "update_distance" } }));
        _relocatePipe = session.Pipelines.Compute($"icicle.gi.ddgi_relocate/{tier}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::relocate"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_relocate", Layout = relocatePipeLayout, Compute = new ComputeStageState { EntryPoint = "relocate" } }));
        _fallbackInitPipe = session.Pipelines.Compute($"icicle.gi.ddgi_fallback_init/{tier}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::fallback"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_fallback_init", Layout = fallbackPipeLayout, Compute = new ComputeStageState { EntryPoint = "fallback_init" } }));
        _fallbackStepPipe = session.Pipelines.Compute($"icicle.gi.ddgi_fallback_step/{tier}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::fallback"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_fallback_step", Layout = fallbackPipeLayout, Compute = new ComputeStageState { EntryPoint = "fallback_step" } }));
        _fallbackApplyPipe = session.Pipelines.Compute($"icicle.gi.ddgi_fallback_apply/{tier}", new ComputePipelineRequest(
            () => Link("icicle_ddgi_passes::fallback"),
            new ComputePipelineState { Label = "icicle.gi.ddgi_fallback_apply", Layout = fallbackPipeLayout, Compute = new ComputeStageState { EntryPoint = "fallback_apply" } }));

        foreach (var step in new[] { 1, 2, 4, 8, 16 })
        {
            var b = session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = $"icicle.ddgiJfaStep.{step}",
                Size = 16,
                Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
            });
            Span<uint> data = [(uint)step, 0u, 0u, 0u];
            device.Queue.WriteBuffer(b, 0, MemoryMarshal.AsBytes(data));
            _jfaStepBuffers[step] = b;
        }

        _sdfSampler = device.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.gi.sdfSampler",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
            AddressModeW = GpuAddressMode.ClampToEdge,
        });
        _ddgiSampler = DdgiBinding.GetResources(session).Sampler;
        _uniformBuffer = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = PublishedResources.DdgiUniforms,
            Size = DdgiBinding.UniformBytes,
            Usage = GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        _lightsBuffer = new GrowableBuffer(session, "icicle.ddgiLights", GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
        _lightsBuffer.Grow((ulong)SceneLightingResources.EmptyLightsBuffer.Length);
        device.Queue.WriteBuffer(_lightsBuffer.Buffer, 0, SceneLightingResources.EmptyLightsBuffer);
        _lastLightsRef = SceneLightingResources.EmptyLightsBuffer;
        _res = CreateProbeBuffers(_spec);
    }

    private ProbeBuffers CreateProbeBuffers(GiPresetSpec s)
    {
        var (dx, dy, dz) = s.ProbeDims;
        var cols = dx * dz;
        var rows = dy;
        var perCascade = dx * dy * dz;
        var total = perCascade * s.CascadeCount;
        var fbBytes = (ulong)Math.Max(16, total * 16);
        return new ProbeBuffers(
            _session.CreateBuffer(new GpuBufferDescriptor { Label = "icicle.ddgiFallback.0", Size = fbBytes, Usage = GpuBufferUsage.Storage }),
            _session.CreateBuffer(new GpuBufferDescriptor { Label = "icicle.ddgiFallback.1", Size = fbBytes, Usage = GpuBufferUsage.Storage }),
            _session.CreateBuffer(new GpuBufferDescriptor { Label = "icicle.ddgiRays", Size = (ulong)Math.Max(16, total * s.RaysPerProbe * 16), Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopySrc }),
            cols,
            rows,
            perCascade,
            total);
    }

    private void DestroyProbeBuffers()
    {
        _res.Fallback0.Destroy();
        _res.Fallback0.Dispose();
        _res.Fallback1.Destroy();
        _res.Fallback1.Dispose();
        _res.Rays.Destroy();
        _res.Rays.Dispose();
    }

    public DdgiStats Stats() => new(
        _preset,
        _spec.CascadeCount,
        [_spec.ProbeDims.X, _spec.ProbeDims.Y, _spec.ProbeDims.Z],
        _res.TotalProbes,
        _spec.RaysPerProbe,
        _frameIndex);

    public void Reconfigure(GiPreset nextPreset, ReadOnlySpan<float> nextRadii = default)
    {
        var resolved = GiPresets.ResolveRadii(nextPreset, nextRadii);
        var radiiChanged = resolved.Length != _cascadeRadii.Length;
        if (!radiiChanged)
        {
            for (var i = 0; i < resolved.Length; i++)
            {
                if (resolved[i] != _cascadeRadii[i]) { radiiChanged = true; break; }
            }
        }
        if (nextPreset == _preset && !radiiChanged) return;
        _cascadeRadii = resolved;
        if (nextPreset != _preset)
        {
            _preset = nextPreset;
            _spec = GiPresets.Of(nextPreset);
            DestroyProbeBuffers();
            _res = CreateProbeBuffers(_spec);
        }
    }

    public void Update(DdgiFrameParams next) => _params = next;

    private ((int X, int Y, int Z) Origin, float Spacing)[] ComputeCascadeGrids()
    {
        var (dx, _, dz) = _spec.ProbeDims;
        var fwd = _params.CameraForward;
        var pos = _params.CameraPos;
        var grids = new ((int X, int Y, int Z) Origin, float Spacing)[4];
        for (var c = 0; c < 4; c++)
        {
            var pow3 = MathF.Pow(3f, c);
            var defaultRadius = c < _spec.CascadeRadii.Length ? _spec.CascadeRadii[c] : (_spec.CascadeRadii[0] * pow3);
            var radius = c < _cascadeRadii.Length ? _cascadeRadii[c] : defaultRadius;
            var spacing = _spec.BaseSpacing * pow3 * (radius / MathF.Max(defaultRadius, 1e-4f));
            var probeHalf = 0.5f * (Math.Max(dx, dz) - 1) * spacing;
            var shift = c == 0
                ? MathF.Min(0.58f * radius, 1.35f * probeHalf)
                : MathF.Min(0.45f * radius, 0.6f * probeHalf);
            grids[c] = (
                (
                    (int)MathF.Round((pos.X + fwd.X * shift) / spacing),
                    (int)MathF.Round((pos.Y + fwd.Y * shift * 0.5f) / spacing),
                    (int)MathF.Round((pos.Z + fwd.Z * shift) / spacing)
                ),
                spacing);
        }
        return grids;
    }

    private void WriteUniforms(((int X, int Y, int Z) Origin, float Spacing)[] grids, int frameIndex, DdgiHistoryState? prev)
    {
        var bytes = new byte[DdgiBinding.UniformBytes];
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
        var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        var (dx, dy, dz) = _spec.ProbeDims;
        var flags = (_params.RelocationEnabled ? 1u : 0u) | (prev is null ? 2u : 0u);
        u32[0] = (uint)_spec.CascadeCount;
        u32[1] = (uint)_spec.RaysPerProbe;
        u32[2] = (uint)frameIndex;
        u32[3] = flags;
        u32[4] = (uint)dx;
        u32[5] = (uint)dy;
        u32[6] = (uint)dz;
        u32[7] = (uint)_res.ProbesPerCascade;

        for (var c = 0; c < 4; c++)
        {
            var (origin, spacing) = grids[c];
            var oBase = 8 + c * 4;
            f32[oBase] = origin.X; f32[oBase + 1] = origin.Y; f32[oBase + 2] = origin.Z; f32[oBase + 3] = spacing;
            var po = prev is not null ? prev.Origins[c] : origin;
            var pBase = 24 + c * 4;
            f32[pBase] = po.X; f32[pBase + 1] = po.Y; f32[pBase + 2] = po.Z; f32[pBase + 3] = prev is not null ? 0f : 1f;
        }

        f32[40] = Hysteresis;
        f32[41] = _params.NormalBias;
        f32[42] = _params.ViewBias;
        f32[43] = _params.GiIntensity;
        f32[45] = 50f;
        f32[46] = _params.BounceIntensity;
        f32[47] = 1.5f;

        var rot = DdgiBinding.DeterministicRayRotation(frameIndex);
        f32[48] = rot[0]; f32[49] = rot[1]; f32[50] = rot[2];
        f32[52] = rot[3]; f32[53] = rot[4]; f32[54] = rot[5];
        f32[56] = rot[6]; f32[57] = rot[7]; f32[58] = rot[8];

        var l = _frame.Lighting;
        f32[60] = l.SunDirection[0]; f32[61] = l.SunDirection[1]; f32[62] = l.SunDirection[2];
        f32[64] = l.SunColor[0]; f32[65] = l.SunColor[1]; f32[66] = l.SunColor[2];
        f32[68] = l.Sky[0]; f32[69] = l.Sky[1]; f32[70] = l.Sky[2];
        f32[72] = l.Ground[0]; f32[73] = l.Ground[1]; f32[74] = l.Ground[2];

        _session.Device.Queue.WriteBuffer(_uniformBuffer, 0, bytes);
    }

    public void Record(IGraphBuilder graph, in GlobalSdfGraphHandles globalSdf)
    {
        var relocateP = _relocatePipe.Pipeline;
        var fbInitP = _fallbackInitPipe.Pipeline;
        var fbStepP = _fallbackStepPipe.Pipeline;
        var fbApplyP = _fallbackApplyPipe.Pipeline;
        var traceP = _tracePipe.Pipeline;
        var updIrradP = _updateIrradPipe.Pipeline;
        var updDistP = _updateDistPipe.Pipeline;
        // Until every pipeline exists nothing writes the probes, so publish nothing and let shading use its no-GI fallback.
        if (!globalSdf.Compiled ||
            relocateP is null || fbInitP is null || fbStepP is null ||
            fbApplyP is null || traceP is null || updIrradP is null || updDistP is null)
            return;

        var grids = ComputeCascadeGrids();
        var origins = new (int X, int Y, int Z)[4];
        for (var i = 0; i < 4; i++) origins[i] = grids[i].Origin;
        var state = new DdgiHistoryState(0, origins, _cascadeRadii);

        var irrad = graph.History(
            PublishedResources.DdgiIrradiance,
            new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Rgba16Float,
                Size = [(uint)(_res.Cols * DdgiBinding.IrradianceTile), (uint)(_res.Rows * DdgiBinding.IrradianceTile), (uint)_spec.CascadeCount],
            },
            state);
        var dist = graph.History(
            PublishedResources.DdgiDistance,
            new GraphTextureDescriptor
            {
                Format = _distanceFormat,
                Size = [(uint)(_res.Cols * DdgiBinding.DistanceTile), (uint)(_res.Rows * DdgiBinding.DistanceTile), (uint)_spec.CascadeCount],
            },
            state);
        var probeHist = graph.History(
            PublishedResources.DdgiProbes,
            new GraphBufferDescriptor((ulong)Math.Max(16, _res.TotalProbes * 16)));

        var prev = irrad.HasState && dist.HasState && probeHist.HasState &&
                   ReferenceEquals(irrad.State?.CascadeRadii, _cascadeRadii)
            ? irrad.State
            : null;
        if (prev is not null) state.FrameIndex = prev.FrameIndex + 1;
        if (graph.Advances) _frameIndex = state.FrameIndex;
        WriteUniforms(grids, state.FrameIndex, prev);

        var lightsSrc = _frame.Lights is { Length: >= 80 } rawLights
            ? rawLights
            : SceneLightingResources.EmptyLightsBuffer;
        if (!ReferenceEquals(lightsSrc, _lastLightsRef))
        {
            if (_lightsBuffer.Size < (ulong)lightsSrc.Length)
                _lightsBuffer.Grow((ulong)lightsSrc.Length);
            _session.Device.Queue.WriteBuffer(_lightsBuffer.Buffer, 0, lightsSrc);
            _lastLightsRef = lightsSrc;
        }

        var uniforms = graph.ImportBuffer(PublishedResources.DdgiUniforms, _uniformBuffer);
        var rays = graph.ImportBuffer("icicle.ddgiRays", _res.Rays);
        var lightsBuf = graph.ImportBuffer("icicle.ddgiLights", _lightsBuffer.Buffer);

        var probeGroups = (uint)((_res.TotalProbes + 63) / 64);
        var totalRays = _res.TotalProbes * _spec.RaysPerProbe;
        var rayGroups = (uint)((totalRays + 63) / 64);
        var device = _session.Device;
        var sdfUniforms = globalSdf.Uniforms;
        var sdfTex = globalSdf.Sdf;
        var surfTex = globalSdf.Surface;
        var nearTex = globalSdf.Nearest;
        var instBuf = globalSdf.Instances;
        var meshSdfBuf = globalSdf.MeshSdf;
        var fb0 = _res.Fallback0;
        var fb1 = _res.Fallback1;
        var cols = (uint)_res.Cols;
        var rows = (uint)_res.Rows;
        var cascades = (uint)_spec.CascadeCount;
        var maxDim = Math.Max(_spec.ProbeDims.X, Math.Max(_spec.ProbeDims.Y, _spec.ProbeDims.Z));

        graph.ComputePass(
            "gi.ddgi_relocate",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(sdfUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(sdfTex, GraphTextureUsage.Sampled),
                    GraphAccess.Read(probeHist.Previous, GraphBufferUsage.Storage),
                ],
                Writes = [GraphAccess.Write(probeHist.Current, GraphBufferUsage.Storage)],
            },
            (pass, r) =>
            {
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.gi.ddgiRelocate",
                    Layout = _relocateLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(sdfUniforms)),
                        GpuBindGroupEntry.FromTextureView(2, r.Texture(sdfTex).CreateView()),
                        GpuBindGroupEntry.FromSampler(3, _sdfSampler),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(probeHist.Current)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(probeHist.Previous)),
                    ],
                }));
                pass.SetPipeline(relocateP!);
                pass.SetBindGroup(0, bg);
                pass.DispatchWorkgroups(probeGroups);
            });

        graph.ComputePass(
            "gi.ddgi_fallback",
            new PassDeclaration
            {
                Reads = [GraphAccess.Read(uniforms, GraphBufferUsage.Uniform)],
                Writes = [GraphAccess.Write(probeHist.Current, GraphBufferUsage.Storage)],
            },
            (pass, r) =>
            {
                var uBuf = r.Buffer(uniforms);
                var pBuf = r.Buffer(probeHist.Current);
                IGpuBindGroup MakeBg(int step, IGpuBuffer src, IGpuBuffer dst) =>
                    r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Label = $"icicle.gi.ddgiFallback.{step}",
                        Layout = _fallbackLayout,
                        Entries =
                        [
                            GpuBindGroupEntry.FromBuffer(0, uBuf),
                            GpuBindGroupEntry.FromBuffer(1, _jfaStepBuffers[step]),
                            GpuBindGroupEntry.FromBuffer(2, src),
                            GpuBindGroupEntry.FromBuffer(3, dst),
                            GpuBindGroupEntry.FromBuffer(4, pBuf),
                        ],
                    }));

                pass.SetPipeline(fbInitP!);
                pass.SetBindGroup(0, MakeBg(1, fb1, fb0));
                pass.DispatchWorkgroups(probeGroups);

                int[] steps = maxDim > 8 ? [8, 4, 2, 1] : [4, 2, 1];
                IGpuBuffer[] fb = [fb0, fb1];
                var cur = 0;
                pass.SetPipeline(fbStepP!);
                foreach (var step in steps)
                {
                    var next = 1 - cur;
                    pass.SetBindGroup(0, MakeBg(step, fb[cur], fb[next]));
                    pass.DispatchWorkgroups(probeGroups);
                    cur = next;
                }

                pass.SetPipeline(fbApplyP!);
                pass.SetBindGroup(0, MakeBg(1, fb[cur], fb[1 - cur]));
                pass.DispatchWorkgroups(probeGroups);
            });

        graph.ComputePass(
            "gi.ddgi_trace",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(sdfUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(sdfTex, GraphTextureUsage.Sampled),
                    GraphAccess.Read(surfTex, GraphTextureUsage.Sampled),
                    GraphAccess.Read(nearTex, GraphTextureUsage.Sampled),
                    GraphAccess.Read(instBuf, GraphBufferUsage.Storage),
                    GraphAccess.Read(meshSdfBuf, GraphBufferUsage.Storage),
                    GraphAccess.Read(irrad.Previous, GraphTextureUsage.Sampled),
                    GraphAccess.Read(dist.Previous, GraphTextureUsage.Sampled),
                    GraphAccess.Read(probeHist.Current, GraphBufferUsage.Storage),
                    GraphAccess.Read(lightsBuf, GraphBufferUsage.Storage),
                ],
                Writes = [GraphAccess.Write(rays, GraphBufferUsage.Storage)],
            },
            (pass, r) =>
            {
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.gi.ddgiTrace",
                    Layout = _traceLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(sdfUniforms)),
                        GpuBindGroupEntry.FromTextureView(2, r.Texture(sdfTex).CreateView()),
                        GpuBindGroupEntry.FromTextureView(3, r.Texture(surfTex).CreateView()),
                        GpuBindGroupEntry.FromSampler(4, _sdfSampler),
                        GpuBindGroupEntry.FromTextureView(5, r.TrackTransient(r.Texture(irrad.Previous).CreateView(ArrayView))),
                        GpuBindGroupEntry.FromTextureView(6, r.TrackTransient(r.Texture(dist.Previous).CreateView(ArrayView))),
                        GpuBindGroupEntry.FromSampler(7, _ddgiSampler),
                        GpuBindGroupEntry.FromBuffer(8, r.Buffer(probeHist.Current)),
                        GpuBindGroupEntry.FromBuffer(9, r.Buffer(rays)),
                        GpuBindGroupEntry.FromTextureView(10, r.Texture(nearTex).CreateView()),
                        GpuBindGroupEntry.FromBuffer(11, r.Buffer(instBuf)),
                        GpuBindGroupEntry.FromBuffer(12, r.Buffer(meshSdfBuf)),
                        GpuBindGroupEntry.FromBuffer(13, r.Buffer(lightsBuf)),
                    ],
                }));
                pass.SetPipeline(traceP!);
                pass.SetBindGroup(0, bg);
                pass.DispatchWorkgroups(rayGroups);
            });

        graph.ComputePass(
            "gi.ddgi_update",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(uniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(rays, GraphBufferUsage.Storage),
                    GraphAccess.Read(probeHist.Current, GraphBufferUsage.Storage),
                    GraphAccess.Read(irrad.Previous, GraphTextureUsage.Sampled),
                    GraphAccess.Read(dist.Previous, GraphTextureUsage.Sampled),
                ],
                Writes =
                [
                    GraphAccess.Write(irrad.Current, GraphTextureUsage.Storage),
                    GraphAccess.Write(dist.Current, GraphTextureUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                var bg = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Label = "icicle.gi.ddgiUpdate",
                    Layout = _updateLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(uniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(rays)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(probeHist.Current)),
                        GpuBindGroupEntry.FromTextureView(3, r.TrackTransient(r.Texture(irrad.Previous).CreateView(ArrayView))),
                        GpuBindGroupEntry.FromTextureView(4, r.TrackTransient(r.Texture(dist.Previous).CreateView(ArrayView))),
                        GpuBindGroupEntry.FromTextureView(5, r.TrackTransient(r.Texture(irrad.Current).CreateView(ArrayView))),
                        GpuBindGroupEntry.FromTextureView(6, r.TrackTransient(r.Texture(dist.Current).CreateView(ArrayView))),
                    ],
                }));
                pass.SetBindGroup(0, bg);
                pass.SetPipeline(updIrradP!);
                pass.DispatchWorkgroups(cols, rows, cascades);
                pass.SetPipeline(updDistP!);
                pass.DispatchWorkgroups(cols, rows, cascades);
            });

        graph.Publish(PublishedResources.DdgiUniforms, uniforms);
        graph.Publish(PublishedResources.DdgiIrradiance, irrad.Current);
        graph.Publish(PublishedResources.DdgiDistance, dist.Current);
        graph.Publish(PublishedResources.DdgiProbes, probeHist.Current);
    }

    public Task ReadyAsync() => _session.Pipelines.ReadyAsync();

    public void Dispose()
    {
        DestroyProbeBuffers();
        foreach (var b in _jfaStepBuffers.Values)
        {
            b.Destroy();
            b.Dispose();
        }
        _jfaStepBuffers.Clear();
        _uniformBuffer.Destroy();
        _uniformBuffer.Dispose();
        _lightsBuffer.Dispose();
        _sdfSampler.Dispose();
        foreach (var layout in _pipeLayouts) layout.Dispose();
        _traceLayout.Dispose();
        _updateLayout.Dispose();
        _relocateLayout.Dispose();
        _fallbackLayout.Dispose();
    }
}
