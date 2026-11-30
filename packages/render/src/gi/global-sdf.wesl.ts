/**
 * Shared `icicle::global_sdf` WESL module for sampling and sphere-tracing the multi-cascade
 * Global SDF (`rgba16float`: `.r = signed_dist_m`, `.gba = HDR emissive`) and co-located
 * Surface Voxel Cache (`rgba8unorm`: `.rgb = sqrt(albedo)`, `.a = roughness`).
 */
export const globalSdfWesl = /* wgsl */ `
struct GlobalSdfUniforms {
  /** x: cascade_count (0..4), y: resolution (N), z: instance_count. */
  info: vec4u,
  /** Per cascade: xyz = world center, w = voxel_size in meters. */
  cascades: array<vec4f, 4>,
  /** Per cascade: minimum world bounding radius to include in that cascade. */
  min_radii: vec4f,
}

struct SdfHit {
  hit: bool,
  backface: bool,
  t: f32,
  position: vec3f,
  cascade: u32,
}

struct GlobalSurfaceSample {
  albedo: vec3f,
  roughness: f32,
  emissive: vec3f,
}

fn global_sdf_uvw(cfg: GlobalSdfUniforms, cascade: u32, world_pos: vec3f) -> vec3f {
  let c = cfg.cascades[cascade];
  let n = f32(cfg.info.y);
  let count = f32(max(cfg.info.x, 1u));
  let half_texel = 0.5 / n;
  let local_u = (world_pos - c.xyz) / (n * c.w) + 0.5;
  let clamped = clamp(local_u, vec3f(half_texel), vec3f(1.0 - half_texel));
  return vec3f((f32(cascade) + clamped.x) / count, clamped.y, clamped.z);
}

/** Returns the finest cascade index containing \`world_pos\` with \`margin_voxels\` clearance, or \`cascade_count\` if outside all. */
fn global_sdf_select_cascade(cfg: GlobalSdfUniforms, world_pos: vec3f, margin_voxels: f32) -> u32 {
  let count = cfg.info.x;
  let half_n = 0.5 * f32(cfg.info.y);
  for (var i = 0u; i < count; i++) {
    let c = cfg.cascades[i];
    let limit = max((half_n - margin_voxels) * c.w, 0.0);
    let d = abs(world_pos - c.xyz);
    if (d.x <= limit && d.y <= limit && d.z <= limit) {
      return i;
    }
  }
  return count;
}

/** Samples signed distance (meters) from a specific cascade. */
fn sample_global_sdf_cascade(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  cascade: u32,
  world_pos: vec3f,
) -> f32 {
  let uvw = global_sdf_uvw(cfg, cascade, world_pos);
  return textureSampleLevel(sdf_tex, sdf_sampler, uvw, 0.0).r;
}

/**
 * Samples the Global SDF signed distance (meters) at \`world_pos\`, choosing the finest cascade
 * and blending smoothly across the outer 10% border into the next coarser cascade.
 */
fn sample_global_sdf(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
) -> f32 {
  let count = cfg.info.x;
  if (count == 0u) { return 1e4; }
  let ci = global_sdf_select_cascade(cfg, world_pos, 1.0);
  if (ci >= count) {
    let last = count - 1u;
    let c = cfg.cascades[last];
    let half_ext = 0.5 * f32(cfg.info.y) * c.w;
    let clamped = clamp(world_pos, c.xyz - half_ext, c.xyz + half_ext);
    return sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, last, clamped) + length(world_pos - clamped);
  }
  let d0 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, world_pos);
  if (ci + 1u < count) {
    let c = cfg.cascades[ci];
    let half_ext = 0.5 * f32(cfg.info.y) * c.w;
    let rel = abs(world_pos - c.xyz) / half_ext;
    let edge = max(rel.x, max(rel.y, rel.z));
    if (edge > 0.85) {
      let blend = saturate((edge - 0.85) / 0.15);
      let d1 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci + 1u, world_pos);
      return mix(d0, d1, blend);
    }
  }
  return d0;
}

/** 4-tap tetrahedron finite-difference unit gradient (surface outward normal). */
fn sample_global_sdf_gradient(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
  eps: f32,
) -> vec3f {
  let k0 = vec3f( 1.0, -1.0, -1.0);
  let k1 = vec3f(-1.0, -1.0,  1.0);
  let k2 = vec3f(-1.0,  1.0, -1.0);
  let k3 = vec3f( 1.0,  1.0,  1.0);
  let g =
    k0 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k0 * eps) +
    k1 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k1 * eps) +
    k2 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k2 * eps) +
    k3 * sample_global_sdf(sdf_tex, sdf_sampler, cfg, world_pos + k3 * eps);
  let len = length(g);
  return select(vec3f(0.0, 1.0, 0.0), g / len, len > 1e-6);
}

/** Reads co-located albedo, roughness and HDR emissive at \`world_pos\`. */
fn sample_global_surface(
  surface_tex: texture_3d<f32>,
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  world_pos: vec3f,
) -> GlobalSurfaceSample {
  let count = cfg.info.x;
  if (count == 0u) { return GlobalSurfaceSample(vec3f(0.0), 1.0, vec3f(0.0)); }
  let ci = min(global_sdf_select_cascade(cfg, world_pos, 0.5), count - 1u);
  let uvw = global_sdf_uvw(cfg, ci, world_pos);
  let surf = textureSampleLevel(surface_tex, sdf_sampler, uvw, 0.0);
  let sdf = textureSampleLevel(sdf_tex, sdf_sampler, uvw, 0.0);
  return GlobalSurfaceSample(surf.rgb * surf.rgb, surf.a, max(sdf.gba, vec3f(0.0)));
}

/**
 * Multi-cascade sphere trace through the Global SDF.
 * Returns \`backface = true\` when starting inside geometry (signed distance < 0).
 */
fn trace_global_sdf(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  origin: vec3f,
  dir: vec3f,
  t_min: f32,
  t_max: f32,
  max_steps: u32,
) -> SdfHit {
  let count = cfg.info.x;
  if (count == 0u) {
    return SdfHit(false, false, t_max, origin + dir * t_max, 0u);
  }
  var t = t_min;
  let start_p = origin + dir * t;
  let start_ci = global_sdf_select_cascade(cfg, start_p, 0.5);
  if (start_ci < count) {
    let d0 = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, start_ci, start_p);
    if (d0 < -0.05 * cfg.cascades[start_ci].w) {
      return SdfHit(true, true, t, start_p, start_ci);
    }
  }
  for (var step = 0u; step < max_steps; step++) {
    if (t >= t_max) { break; }
    let p = origin + dir * t;
    let ci = global_sdf_select_cascade(cfg, p, 0.5);
    if (ci >= count) { break; }
    let voxel = cfg.cascades[ci].w;
    let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, p);
    let min_thick = 0.25 * voxel * saturate(t / voxel);
    if (d < min_thick) {
      let hit_t = max(t + d - min_thick, t_min);
      return SdfHit(true, false, hit_t, origin + dir * hit_t, ci);
    }
    t += max(d, 0.25 * voxel);
  }
  return SdfHit(false, false, t_max, origin + dir * t_max, count - 1u);
}

/** Soft directional shadow visibility in [0, 1] traced through the Global SDF. */
fn trace_global_sdf_shadow(
  sdf_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  origin: vec3f,
  light_dir: vec3f,
  t_max: f32,
  max_steps: u32,
) -> f32 {
  let count = cfg.info.x;
  if (count == 0u) { return 1.0; }
  var vis = 1.0;
  var t = 0.0;
  let first_ci = global_sdf_select_cascade(cfg, origin, 0.5);
  if (first_ci >= count) { return 1.0; }
  t = 1.25 * cfg.cascades[first_ci].w;
  for (var step = 0u; step < max_steps; step++) {
    if (t >= t_max) { break; }
    let p = origin + light_dir * t;
    let ci = global_sdf_select_cascade(cfg, p, 0.5);
    if (ci >= count) { break; }
    let voxel = cfg.cascades[ci].w;
    let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, p);
    if (d <= 0.1 * voxel) { return 0.0; }
    vis = min(vis, saturate(32.0 * d / max(t, 1e-4)));
    t += max(d, 0.5 * voxel);
  }
  return vis;
}

struct NearField {
  /** Fraction of the cosine-weighted hemisphere that surfaces within reach block. */
  blocked: f32,
  /** Albedo of what blocks it, times the fraction it blocks. */
  albedo: vec3f,
}

const near_cones = array<vec4f, 6>(
  vec4f(0.0, 0.0, 1.0, 0.25),
  vec4f(0.866025, 0.0, 0.5, 0.15),
  vec4f(0.267617, 0.823639, 0.5, 0.15),
  vec4f(-0.700629, 0.509037, 0.5, 0.15),
  vec4f(-0.700629, -0.509037, 0.5, 0.15),
  vec4f(0.267617, -0.823639, 0.5, 0.15),
);

/** Cone-traces the Global SDF for what lies closer than the probes can tell apart. */
fn near_field(
  sdf_tex: texture_3d<f32>,
  surface_tex: texture_3d<f32>,
  sdf_sampler: sampler,
  cfg: GlobalSdfUniforms,
  p: vec3f,
  n: vec3f,
  reach: f32,
) -> NearField {
  var out = NearField(0.0, vec3f(0.0));
  let ci = global_sdf_select_cascade(cfg, p, 2.0);
  if (ci >= cfg.info.x) { return out; }
  let voxel = cfg.cascades[ci].w;
  let s = select(-1.0, 1.0, n.z >= 0.0);
  let a = -1.0 / (s + n.z);
  let b = n.x * n.y * a;
  let tx = vec3f(1.0 + s * n.x * n.x * a, s * b, -s * n.x);
  let ty = vec3f(b, s + n.y * n.y * a, -n.y);
  let origin = p + n * (0.5 * voxel);
  let stride = pow(reach / (0.5 * voxel), 1.0 / 6.0);
  for (var i = 0u; i < 6u; i++) {
    let c = near_cones[i];
    let dir = tx * c.x + ty * c.y + n * c.z;
    var vis = 1.0;
    var at = origin;
    var t = 0.5 * voxel;
    for (var k = 0u; k < 6u; k++) {
      let q = origin + dir * t;
      let d = sample_global_sdf_cascade(sdf_tex, sdf_sampler, cfg, ci, q);
      let v = mix(0.1 + 0.9 * saturate(d / (0.45 * t)), 1.0, smoothstep(0.1, 1.0, t / reach));
      if (v < vis) {
        vis = v;
        at = q;
      }
      t *= stride;
    }
    let blocked = (1.0 - vis) * c.w;
    if (blocked <= 0.0) { continue; }
    let surf = sample_global_surface(surface_tex, sdf_tex, sdf_sampler, cfg, at);
    out.blocked += blocked;
    out.albedo += min(surf.albedo, vec3f(0.9)) * blocked;
  }
  return out;
}
`;
