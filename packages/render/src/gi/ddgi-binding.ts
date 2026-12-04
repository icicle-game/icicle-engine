import type { Access, GpuSession, GraphBuilder, PassResources } from "@icicle-engine/gpu";

/** Size in bytes of the WGSL `DdgiUniforms` struct (19 vec4 slots). */
export const DDGI_UNIFORM_BYTES = 304;
export const DDGI_IRRADIANCE_TILE = 8;
export const DDGI_DISTANCE_TILE = 16;

/** Resolves published DDGI graph handles into render-pass reads + bind group, falling back to the dummy group when GI is disabled. */
export function ddgiGraphBinding(
  graph: GraphBuilder,
  device: GPUDevice,
  giRes: DdgiBindResources,
  label: string,
): { readonly reads: Access[]; readonly bindGroup: (r: PassResources) => GPUBindGroup } {
  const uniforms = graph.tryPublished("icicle.ddgiUniforms");
  const irrad = graph.tryPublished("icicle.ddgiIrradiance");
  const dist = graph.tryPublished("icicle.ddgiDistance");
  const probes = graph.tryPublished("icicle.ddgiProbes");
  const sdfUniforms = graph.tryPublished("icicle.globalSdfUniforms");
  const sdf = graph.tryPublished("icicle.globalSdf");
  const surface = graph.tryPublished("icicle.globalSurface");
  if (!(uniforms && irrad && dist && probes && sdfUniforms && sdf && surface)) {
    return { reads: [], bindGroup: () => giRes.dummyGroup };
  }
  const reads: Access[] = [
    [uniforms, "uniform"],
    [irrad, "sampled"],
    [dist, "sampled"],
    [probes, "storage"],
    [sdfUniforms, "uniform"],
    [sdf, "sampled"],
    [surface, "sampled"],
  ];
  const bindGroup = (r: PassResources) =>
    device.createBindGroup({
      label,
      layout: giRes.layout,
      entries: [
        { binding: 0, resource: { buffer: r.buffer(uniforms) } },
        { binding: 1, resource: r.texture(irrad).createView({ dimension: "2d-array" }) },
        { binding: 2, resource: r.texture(dist).createView({ dimension: "2d-array" }) },
        { binding: 3, resource: giRes.sampler },
        { binding: 4, resource: { buffer: r.buffer(probes) } },
        { binding: 5, resource: { buffer: r.buffer(sdfUniforms) } },
        { binding: 6, resource: r.texture(sdf).createView() },
        { binding: 7, resource: r.texture(surface).createView() },
      ],
    });
  return { reads, bindGroup };
}

/**
 * Deterministic per-frame 3x3 ray rotation matrix keyed solely by `frameIndex` (row-major 9 floats).
 * Frame 0 returns identity; subsequent frames use a 3D low-discrepancy plastic sequence mapped via
 * Shoemake's uniform unit quaternion transform.
 */
export function deterministicRayRotation(
  frameIndex: number,
): readonly [number, number, number, number, number, number, number, number, number] {
  const k = Math.max(0, Math.floor(frameIndex));
  if (k === 0) return [1, 0, 0, 0, 1, 0, 0, 0, 1];
  const fract = (v: number) => v - Math.floor(v);
  // 3D generalized golden-ratio (plastic constant) quasi-random sequence.
  const u1 = fract(k * 0.8191725133961645);
  const u2 = fract(k * 0.6710436067037893);
  const u3 = fract(k * 0.5497004779019703);
  const a = Math.sqrt(Math.max(0, 1 - u1));
  const b = Math.sqrt(Math.max(0, u1));
  const t2 = 2 * Math.PI * u2;
  const t3 = 2 * Math.PI * u3;
  const qx = a * Math.sin(t2);
  const qy = a * Math.cos(t2);
  const qz = b * Math.sin(t3);
  const qw = b * Math.cos(t3);
  const xx = qx * qx;
  const yy = qy * qy;
  const zz = qz * qz;
  const xy = qx * qy;
  const xz = qx * qz;
  const yz = qy * qz;
  const wx = qw * qx;
  const wy = qw * qy;
  const wz = qw * qz;
  return [
    1 - 2 * (yy + zz),
    2 * (xy - wz),
    2 * (xz + wy),
    2 * (xy + wz),
    1 - 2 * (xx + zz),
    2 * (yz - wx),
    2 * (xz - wy),
    2 * (yz + wx),
    1 - 2 * (xx + yy),
  ];
}

/** Shared `@group(3)` bind group layout for reading DDGI in fragment and compute shading passes. */
function createDdgiBindGroupLayout(device: GPUDevice): GPUBindGroupLayout {
  const visibility = GPUShaderStage.FRAGMENT | GPUShaderStage.COMPUTE;
  return device.createBindGroupLayout({
    label: "icicle.gi.ddgi",
    entries: [
      { binding: 0, visibility, buffer: { type: "uniform" } },
      {
        binding: 1,
        visibility,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      {
        binding: 2,
        visibility,
        texture: { sampleType: "float", viewDimension: "2d-array" },
      },
      { binding: 3, visibility, sampler: { type: "filtering" } },
      { binding: 4, visibility, buffer: { type: "read-only-storage" } },
      { binding: 5, visibility, buffer: { type: "uniform" } },
      { binding: 6, visibility, texture: { sampleType: "float", viewDimension: "3d" } },
      { binding: 7, visibility, texture: { sampleType: "float", viewDimension: "3d" } },
    ],
  });
}

export interface DdgiBindResources {
  readonly layout: GPUBindGroupLayout;
  readonly sampler: GPUSampler;
  readonly dummyGroup: GPUBindGroup;
}

const dummyCache = new WeakMap<GpuSession, DdgiBindResources>();

/**
 * Returns the session's cached `@group(3)` layout, linear sampler, and a 1x1 dummy bind group with
 * `cascade_count = 0` so shading passes stay pipeline-unified when GI is disabled.
 */
export function ddgiBindResources(session: GpuSession): DdgiBindResources {
  const existing = dummyCache.get(session);
  if (existing) return existing;
  const { device } = session;
  const layout = createDdgiBindGroupLayout(device);
  const sampler = device.createSampler({
    label: "icicle.gi.ddgiSampler",
    magFilter: "linear",
    minFilter: "linear",
    addressModeU: "clamp-to-edge",
    addressModeV: "clamp-to-edge",
  });
  const uniformBuf = session.createBuffer({
    label: "icicle.gi.dummyUniforms",
    size: DDGI_UNIFORM_BYTES,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const probeBuf = session.createBuffer({
    label: "icicle.gi.dummyProbes",
    size: 16,
    usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  });
  const dummyIrrad = session.createTexture({
    label: "icicle.gi.dummyIrradiance",
    format: "rgba16float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING,
  });
  const dummyDist = session.createTexture({
    label: "icicle.gi.dummyDistance",
    format: "rgba16float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING,
  });
  const sdfUniformBuf = session.createBuffer({
    label: "icicle.gi.dummySdfUniforms",
    size: 96,
    usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
  });
  const dummyVolume = session.createTexture({
    label: "icicle.gi.dummyVolume",
    dimension: "3d",
    format: "rgba16float",
    size: [1, 1, 1],
    usage: GPUTextureUsage.TEXTURE_BINDING,
  });
  const dummyGroup = device.createBindGroup({
    label: "icicle.gi.dummyGroup",
    layout,
    entries: [
      { binding: 0, resource: { buffer: uniformBuf } },
      { binding: 1, resource: dummyIrrad.createView({ dimension: "2d-array" }) },
      { binding: 2, resource: dummyDist.createView({ dimension: "2d-array" }) },
      { binding: 3, resource: sampler },
      { binding: 4, resource: { buffer: probeBuf } },
      { binding: 5, resource: { buffer: sdfUniformBuf } },
      { binding: 6, resource: dummyVolume.createView() },
      { binding: 7, resource: dummyVolume.createView() },
    ],
  });
  const res: DdgiBindResources = { layout, sampler, dummyGroup };
  dummyCache.set(session, res);
  return res;
}

// Reads `ddgi_probes`, which the module that holds this declares.
const ddgiHelpers = /* wgsl */ `
struct DdgiUniforms {
  /** x: cascade_count (0..4), y: rays_per_probe, z: frame_index, w: flags (bit 0 relocation, bit 1 reset). */
  info: vec4u,
  /** xyz: probe grid dims (dx, dy, dz), w: probes per cascade (dx * dy * dz). */
  grid_dims: vec4u,
  /** Per cascade: xyz = snapped origin in probe-index space, w = probe spacing (meters). */
  cascade_origins: array<vec4f, 4>,
  /** Per cascade: xyz = previous origin in probe-index space, w = 1.0 when cascade reset. */
  prev_origins: array<vec4f, 4>,
  /** x: hysteresis, y: normal_bias, z: view_bias, w: gi_intensity. */
  params: vec4f,
  /** y: depth_sharpness, z: bounce_intensity, w: max_ray_dist_mult. */
  tuning: vec4f,
  /** Deterministic per-frame 3x3 ray rotation matrix rows. */
  ray_rot0: vec4f,
  ray_rot1: vec4f,
  ray_rot2: vec4f,
  /** Direct sun and hemisphere lighting synced from the scene. */
  sun_direction: vec4f,
  sun_color: vec4f,
  sky: vec4f,
  ground: vec4f,
}

fn ddgi_sign_not_zero(v: vec2f) -> vec2f {
  return select(vec2f(-1.0), vec2f(1.0), v >= vec2f(0.0));
}

fn ddgi_oct_encode(n: vec3f) -> vec2f {
  let l1 = abs(n.x) + abs(n.y) + abs(n.z);
  var p = n.xy / max(l1, 1e-6);
  if (n.z < 0.0) {
    p = (1.0 - abs(p.yx)) * ddgi_sign_not_zero(p);
  }
  return p;
}

fn ddgi_oct_decode(e: vec2f) -> vec3f {
  var v = vec3f(e.xy, 1.0 - abs(e.x) - abs(e.y));
  if (v.z < 0.0) {
    let folded = (1.0 - abs(v.yx)) * ddgi_sign_not_zero(v.xy);
    v.x = folded.x;
    v.y = folded.y;
  }
  return normalize(v);
}

fn ddgi_oct_border_source(t: vec2u, tile_size: u32) -> vec2u {
  let max_i = tile_size - 1u;
  let inner_max = tile_size - 2u;
  let on_x = t.x == 0u || t.x == max_i;
  let on_y = t.y == 0u || t.y == max_i;
  if (on_x && on_y) {
    return vec2u(select(1u, inner_max, t.x == 0u), select(1u, inner_max, t.y == 0u));
  }
  if (on_y) {
    return vec2u(max_i - t.x, select(inner_max, 1u, t.y == 0u));
  }
  return vec2u(select(inner_max, 1u, t.x == 0u), max_i - t.y);
}

fn ddgi_toroidal_slot(grid_coord: vec3i, dims: vec3i) -> vec3i {
  return ((grid_coord % dims) + dims) % dims;
}

fn ddgi_slot_to_grid(slot: vec3i, min_grid: vec3i, dims: vec3i) -> vec3i {
  let min_mod = ((min_grid % dims) + dims) % dims;
  let delta = ((slot - min_mod) % dims + dims) % dims;
  return min_grid + delta;
}

fn ddgi_atlas_uv(
  col: u32,
  row: u32,
  cols: u32,
  rows: u32,
  tile_size: u32,
  dir: vec3f,
) -> vec2f {
  let inner = f32(tile_size - 2u);
  let oct = ddgi_oct_encode(normalize(dir)) * 0.5 + 0.5;
  let px = vec2f(f32(col * tile_size), f32(row * tile_size)) + vec2f(1.0) + oct * inner;
  return px / vec2f(f32(cols * tile_size), f32(rows * tile_size));
}

fn ddgi_cascade_origin(cfg: DdgiUniforms, cascade: u32, use_prev: bool) -> vec3i {
  let raw = select(cfg.cascade_origins[cascade].xyz, cfg.prev_origins[cascade].xyz, use_prev);
  return vec3i(round(raw));
}

fn ddgi_select_cascade_ex(cfg: DdgiUniforms, world_pos: vec3f, use_prev: bool) -> u32 {
  let count = cfg.info.x;
  let dims = vec3i(cfg.grid_dims.xyz);
  let half_dims = dims / 2;
  for (var c = 0u; c < count; c++) {
    let origin_i = ddgi_cascade_origin(cfg, c, use_prev);
    let spacing = cfg.cascade_origins[c].w;
    let min_w = vec3f(origin_i - half_dims) * spacing;
    let max_w = vec3f(origin_i - half_dims + dims - vec3i(1)) * spacing;
    if (all(world_pos >= min_w) && all(world_pos <= max_w)) {
      return c;
    }
  }
  return count;
}

fn ddgi_select_cascade(cfg: DdgiUniforms, world_pos: vec3f) -> u32 {
  return ddgi_select_cascade_ex(cfg, world_pos, false);
}

fn ddgi_probe_is_active(w: f32) -> bool {
  return w < 0.5 || (w > 1.5 && w < 2.5);
}

fn ddgi_sd_round_box(p: vec3f, b: vec3f, r: f32) -> f32 {
  let q = abs(p) - b;
  return length(max(q, vec3f(0.0))) + min(max(q.x, max(q.y, q.z)), 0.0) - r;
}

fn ddgi_cascade_edge_blend(cfg: DdgiUniforms, cascade: u32, world_pos: vec3f) -> f32 {
  let dims = vec3i(cfg.grid_dims.xyz);
  let half_dims = dims / 2;
  let origin_i = vec3i(round(cfg.cascade_origins[cascade].xyz));
  let spacing = cfg.cascade_origins[cascade].w;
  let min_w = vec3f(origin_i - half_dims) * spacing;
  let max_w = vec3f(origin_i - half_dims + dims - vec3i(1)) * spacing;
  let center = 0.5 * (min_w + max_w);
  let half_ext = max(0.5 * (max_w - min_w), vec3f(spacing));
  let margin = min(1.5 * spacing, min(half_ext.x, min(half_ext.y, half_ext.z)) * 0.25);
  let inner_ext = max(half_ext - vec3f(margin), vec3f(0.0));
  let d = ddgi_sd_round_box(world_pos - center, inner_ext, 0.0);
  return saturate(d / max(margin, 1e-4));
}

/** The 8 probes around a point, and how much each says about the surface there. */
struct DdgiCage {
  slots: array<vec2u, 8>,
  weights: array<f32, 8>,
  /** 0 where none of the 8 has gathered any light. */
  weight_sum: f32,
}

fn ddgi_cage(
  cfg: DdgiUniforms,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  use_prev: bool,
) -> DdgiCage {
  let dims = vec3i(cfg.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let rows = u32(dims.y);
  let spacing = cfg.cascade_origins[cascade].w;
  let min_grid = ddgi_cascade_origin(cfg, cascade, use_prev) - dims / 2;

  let p_bias = world_pos + (normal * cfg.params.y + view_dir * cfg.params.z) * spacing;
  let max_local = vec3f(dims - vec3i(1)) - vec3f(1e-4);
  let grid_f = clamp(p_bias / spacing - vec3f(min_grid), vec3f(0.0), max_local);
  let base_local = vec3i(floor(grid_f));
  let alpha = grid_f - vec3f(base_local);

  var cage: DdgiCage;
  for (var k = 0u; k < 8u; k++) {
    let off = vec3i(i32(k & 1u), i32((k >> 1u) & 1u), i32((k >> 2u) & 1u));
    let g_coord = min_grid + base_local + off;
    let slot = ddgi_toroidal_slot(g_coord, dims);
    let col = u32(slot.x + slot.z * dims.x);
    let row = u32(slot.y);
    let p_state = ddgi_probes[cascade * cfg.grid_dims.w + row * cols + col];

    var sample_col = col;
    var sample_row = row;
    var use_cheb = true;
    var probe_pos = vec3f(g_coord) * spacing + p_state.xyz;
    if (!ddgi_probe_is_active(p_state.w)) {
      if (p_state.w >= 2.5) { continue; }
      sample_col = u32(round(p_state.x));
      sample_row = u32(round(p_state.y));
      use_cheb = p_state.z <= 1.01;
      let fb_slot = vec3i(i32(sample_col % u32(dims.x)), i32(sample_row), i32(sample_col / u32(dims.x)));
      let fb_grid = ddgi_slot_to_grid(fb_slot, min_grid, dims);
      let fb_state = ddgi_probes[cascade * cfg.grid_dims.w + sample_row * cols + sample_col];
      probe_pos = vec3f(fb_grid) * spacing + fb_state.xyz;
    }
    cage.slots[k] = vec2u(sample_col, sample_row);

    let to_unbiased = probe_pos - world_pos;
    let to_biased = probe_pos - p_bias;
    let dist_biased = length(to_biased);
    let dir_unbiased = to_unbiased / max(length(to_unbiased), 1e-5);
    let dir_biased = to_biased / max(dist_biased, 1e-5);

    let wrap = (dot(normal, dir_unbiased) + 1.0) * 0.5;
    var w = wrap * wrap + 0.2;

    if (use_cheb) {
      let dist_uv = ddgi_atlas_uv(sample_col, sample_row, cols, rows, ${DDGI_DISTANCE_TILE}u, -dir_biased);
      let moments = textureSampleLevel(dist_tex, samp, dist_uv, cascade, 0.0).rg;
      if (dist_biased > moments.x) {
        let variance = abs(moments.y - moments.x * moments.x);
        let diff = dist_biased - moments.x;
        let v = variance / max(variance + diff * diff, 1e-5);
        w *= max(v * v * v, 0.05);
      }
    }

    if (w < 0.2) {
      w *= (w * w) / 0.04;
    }

    let trilin = mix(vec3f(1.0) - alpha, alpha, vec3f(off));
    let tri_w = trilin.x * trilin.y * trilin.z + 1e-4;
    cage.weights[k] = w * tri_w;
    cage.weight_sum += cage.weights[k];
  }
  return cage;
}

/** Irradiance (E / pi, without \`giIntensity\`) the cage's probes hold for \`dir\`; only where \`weight_sum\` is positive. */
fn ddgi_cage_irradiance(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  samp: sampler,
  cage: DdgiCage,
  cascade: u32,
  dir: vec3f,
) -> vec3f {
  let cols = cfg.grid_dims.x * cfg.grid_dims.z;
  var sum = vec3f(0.0);
  for (var k = 0u; k < 8u; k++) {
    if (cage.weights[k] <= 0.0) { continue; }
    let uv = ddgi_atlas_uv(cage.slots[k].x, cage.slots[k].y, cols, cfg.grid_dims.y, ${DDGI_IRRADIANCE_TILE}u, dir);
    sum += cage.weights[k] * max(textureSampleLevel(irrad_tex, samp, uv, cascade, 0.0).rgb, vec3f(0.0));
  }
  return sum / max(cage.weight_sum, 1e-9);
}

/** \`xyz\`: irradiance (E / pi) from one cascade, without \`giIntensity\`; \`w\`: 0 where it has no probes to ask. */
fn ddgi_sample_cascade_ex(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
  use_prev: bool,
) -> vec4f {
  let cage = ddgi_cage(cfg, dist_tex, samp, cascade, world_pos, normal, view_dir, use_prev);
  if (cage.weight_sum <= 0.0) { return vec4f(0.0); }
  return vec4f(ddgi_cage_irradiance(cfg, irrad_tex, samp, cage, cascade, sample_dir), 1.0);
}

fn ddgi_sample_cascade(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
) -> vec4f {
  return ddgi_sample_cascade_ex(
    cfg, irrad_tex, dist_tex, samp, cascade, world_pos, normal, view_dir, sample_dir, false,
  );
}
`;

/**
 * Shared WGSL octahedral, toroidal and Chebyshev DDGI helpers; `ddgi_probes` is at the group and
 * binding of link constants `ddgi_probes_group` and `ddgi_probes_binding`.
 */
export const ddgiCommonWesl: string = /* wgsl */ `${ddgiHelpers}
@group(constants::ddgi_probes_group) @binding(constants::ddgi_probes_binding)
var<storage, read> ddgi_probes: array<vec4f>;
`;

/**
 * The upgraded `icicle::gi` WESL module bound at `@group(3)`.
 * Preserves `irradiance(dir)` and `set_hemisphere(sky, ground)` while adding `set_gi_context(...)`
 * with lazy per-pixel 2x2x2 Chebyshev probe-cage caching and smooth hemisphere fallback.
 */
export const giModuleWesl: string = /* wgsl */ `
import package::global_sdf::{
  GlobalSdfUniforms,
  NearField,
  near_field,
};
${ddgiHelpers}

@group(3) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(3) @binding(1) var ddgi_irradiance: texture_2d_array<f32>;
@group(3) @binding(2) var ddgi_distance: texture_2d_array<f32>;
@group(3) @binding(3) var ddgi_sampler: sampler;
@group(3) @binding(4) var<storage, read> ddgi_probes: array<vec4f>;
@group(3) @binding(5) var<uniform> gi_sdf_cfg: GlobalSdfUniforms;
@group(3) @binding(6) var gi_sdf: texture_3d<f32>;
@group(3) @binding(7) var gi_surface: texture_3d<f32>;

var<private> gi_sky: vec3f;
var<private> gi_ground: vec3f;
var<private> gi_world_pos: vec3f;
var<private> gi_normal: vec3f;
var<private> gi_view: vec3f;
var<private> gi_force_hemisphere: bool;
var<private> gi_has_lightmap: bool;
var<private> gi_lightmap_rgb: vec3f;
var<private> gi_lightmap_hybrid: bool;
var<private> gi_lightmap_direct: bool;

// Per-pixel lazily cached probe cage and near field so multi-direction callers (e.g. Toon) evaluate them once.
var<private> gi_ready: bool;
var<private> gi_cascade: u32;
var<private> gi_cage: DdgiCage;
var<private> gi_cage_outer: DdgiCage;
var<private> gi_blend: f32;
var<private> gi_near_wanted: bool;
var<private> gi_near: NearField;

/** Sets hemisphere-only GI (used by unlit mode or passes without world position context). */
fn set_hemisphere(sky_color: vec3f, ground_color: vec3f) {
  gi_sky = sky_color;
  gi_ground = ground_color;
  gi_force_hemisphere = true;
  gi_has_lightmap = false;
  gi_lightmap_hybrid = false;
  gi_lightmap_direct = false;
  gi_ready = false;
}

/** Sets baked lightmap or volumetric probe diffuse irradiance (E / pi) for the current pixel. */
fn set_lightmap_irradiance(rgb: vec3f, hybrid: bool, baked_direct: bool) {
  gi_lightmap_rgb = max(rgb, vec3f(0.0));
  gi_has_lightmap = true;
  gi_lightmap_hybrid = hybrid;
  gi_lightmap_direct = baked_direct;
}

/** True when the active baked lightmap already includes direct light contribution. */
fn lightmap_has_direct() -> bool {
  return gi_has_lightmap && gi_lightmap_direct;
}

/** Sets world-space GI shading context for the current pixel; falls back to hemisphere when DDGI is disabled. */
fn set_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f) {
  set_volume_gi_context(world_pos, normal, view_dir);
  gi_near_wanted = !gi_force_hemisphere;
}

/** \`set_gi_context\` without what nearby surfaces block, for pixels of no surface (e.g. Particles). */
fn set_volume_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f) {
  gi_world_pos = world_pos;
  gi_normal = normal;
  gi_view = view_dir;
  gi_force_hemisphere = (ddgi.info.x == 0u);
  gi_has_lightmap = false;
  gi_lightmap_hybrid = false;
  gi_lightmap_direct = false;
  gi_near_wanted = false;
  gi_ready = false;
}

fn prepare_gi() {
  gi_ready = true;
  gi_cage_outer.weight_sum = 0.0;
  gi_near = NearField(0.0, vec3f(0.0));
  gi_cascade = ddgi_select_cascade(ddgi, gi_world_pos);
  gi_cage.weight_sum = 0.0;
  gi_blend = 1.0;
  if (gi_cascade >= ddgi.info.x) { return; }
  gi_cage = ddgi_cage(
    ddgi, ddgi_distance, ddgi_sampler, gi_cascade, gi_world_pos, gi_normal, gi_view, false,
  );
  gi_blend = ddgi_cascade_edge_blend(ddgi, gi_cascade, gi_world_pos);
  if (gi_blend > 0.0 && gi_cascade + 1u < ddgi.info.x) {
    gi_cage_outer = ddgi_cage(
      ddgi, ddgi_distance, ddgi_sampler, gi_cascade + 1u, gi_world_pos, gi_normal, gi_view, false,
    );
  }
  if (!gi_near_wanted) { return; }
  gi_near = near_field(gi_sdf, gi_surface, ddgi_sampler, gi_sdf_cfg, gi_world_pos, gi_normal, 1.5 * ddgi.cascade_origins[gi_cascade].w);
}

/** Light the probes hold for direction \`dir\` (in units of E / pi), hemisphere where none can tell. */
fn probe_irradiance(dir: vec3f) -> vec3f {
  let hemi = mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5));
  if (gi_cage.weight_sum <= 0.0) { return hemi; }
  let inner = ddgi_cage_irradiance(ddgi, ddgi_irradiance, ddgi_sampler, gi_cage, gi_cascade, dir) * ddgi.params.w;
  if (gi_blend <= 0.0) { return inner; }
  var outer = hemi;
  if (gi_cage_outer.weight_sum > 0.0) {
    outer = ddgi.params.w
      * ddgi_cage_irradiance(ddgi, ddgi_irradiance, ddgi_sampler, gi_cage_outer, gi_cascade + 1u, dir);
  }
  return mix(inner, outer, gi_blend);
}

fn dynamic_irradiance(dir: vec3f) -> vec3f {
  if (gi_force_hemisphere) { return mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5)); }
  if (!gi_ready) { prepare_gi(); }
  let far = probe_irradiance(dir);
  return far * (1.0 - gi_near.blocked) / (1.0 - gi_near.albedo);
}

/** Light arriving from direction \`dir\` (in units of E / pi): baked lightmap/probe when bound, else DDGI or hemisphere. */
fn irradiance(dir: vec3f) -> vec3f {
  if (gi_has_lightmap) {
    if (gi_lightmap_hybrid && !gi_force_hemisphere) {
      return mix(dynamic_irradiance(dir), gi_lightmap_rgb, 0.5);
    }
    return gi_lightmap_rgb;
  }
  return dynamic_irradiance(dir);
}

/** Rough-specular indirect light: exact hemisphere parity when DDGI is disabled, roughness-attenuated when active. */
fn specular_indirect(reflect_dir: vec3f, roughness: f32) -> vec3f {
  let base = dynamic_irradiance(reflect_dir);
  if (gi_force_hemisphere) { return base; }
  return base * mix(1.0, 0.85, roughness);
}
`;
