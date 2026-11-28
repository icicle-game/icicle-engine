import type {
  Access,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
} from "@icicle-engine/gpu";

/** Size in bytes of the WGSL `DdgiUniforms` struct (19 vec4 slots). */
export const DDGI_UNIFORM_BYTES = 304;
export const DDGI_IRRADIANCE_TILE = 8;
export const DDGI_DISTANCE_TILE = 16;

const fragmentStage = 2;
const computeStage = 4;

/** Resolves published DDGI graph handles into render-pass reads + bind group, falling back to the dummy group when GI is disabled. */
export function ddgiGraphBinding(
  graph: GraphBuilder,
  device: GPUDevice,
  giRes: DdgiBindResources,
  label: string,
): { readonly reads: Access[]; readonly bindGroup: (r: PassResources) => GPUBindGroup } {
  try {
    const uniforms = graph.published("icicle.ddgiUniforms") as GraphBuffer;
    const irrad = graph.published("icicle.ddgiIrradiance") as GraphTexture;
    const dist = graph.published("icicle.ddgiDistance") as GraphTexture;
    const probes = graph.published("icicle.ddgiProbes") as GraphBuffer;
    const reads: Access[] = [
      [uniforms, "uniform"],
      [irrad, "sampled"],
      [dist, "sampled"],
      [probes, "storage"],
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
        ],
      });
    return { reads, bindGroup };
  } catch {
    return { reads: [], bindGroup: () => giRes.dummyGroup };
  }
}

/** Encodes a unit 3D direction to octahedral coordinates in [-1, 1]^2. */
export function octEncode(nx: number, ny: number, nz: number): [number, number] {
  const l1 = Math.abs(nx) + Math.abs(ny) + Math.abs(nz);
  const inv = l1 > 1e-6 ? 1 / l1 : 0;
  let px = nx * inv;
  let py = ny * inv;
  if (nz < 0) {
    const sx = px >= 0 ? 1 : -1;
    const sy = py >= 0 ? 1 : -1;
    const ox = (1 - Math.abs(py)) * sx;
    const oy = (1 - Math.abs(px)) * sy;
    px = ox;
    py = oy;
  }
  return [px, py];
}

/** Decodes octahedral coordinates in [-1, 1]^2 to a unit 3D direction. */
export function octDecode(ex: number, ey: number): [number, number, number] {
  let x = ex;
  let y = ey;
  const z = 1 - Math.abs(x) - Math.abs(y);
  if (z < 0) {
    const sx = x >= 0 ? 1 : -1;
    const sy = y >= 0 ? 1 : -1;
    const ox = (1 - Math.abs(y)) * sx;
    const oy = (1 - Math.abs(x)) * sy;
    x = ox;
    y = oy;
  }
  const len = Math.hypot(x, y, z) || 1;
  return [x / len, y / len, z / len];
}

/** Maps a 1px octahedral border texel `(tx, ty)` in `[0, size-1]^2` to its inner source texel. */
export function octBorderSource(tx: number, ty: number, size: number): [number, number] {
  const maxI = size - 1;
  const innerMax = size - 2;
  const onX = tx === 0 || tx === maxI;
  const onY = ty === 0 || ty === maxI;
  if (onX && onY) {
    return [tx === 0 ? innerMax : 1, ty === 0 ? innerMax : 1];
  }
  if (onY) {
    return [maxI - tx, ty === 0 ? 1 : innerMax];
  }
  return [tx === 0 ? 1 : innerMax, maxI - ty];
}

/** Maps a world probe grid coordinate into its toroidal physical slot `[0, dims)`. */
export function toroidalSlot(
  gx: number,
  gy: number,
  gz: number,
  dims: readonly [number, number, number],
): [number, number, number] {
  const mod = (v: number, d: number) => ((v % d) + d) % d;
  return [mod(gx, dims[0]), mod(gy, dims[1]), mod(gz, dims[2])];
}

/** Recovers the unique world grid coordinate in `[minGrid, minGrid + dims)` occupying `slot`. */
export function slotToGrid(
  slot: readonly [number, number, number],
  minGrid: readonly [number, number, number],
  dims: readonly [number, number, number],
): [number, number, number] {
  const mod = (v: number, d: number) => ((v % d) + d) % d;
  return [
    minGrid[0] + mod(slot[0] - mod(minGrid[0], dims[0]), dims[0]),
    minGrid[1] + mod(slot[1] - mod(minGrid[1], dims[1]), dims[1]),
    minGrid[2] + mod(slot[2] - mod(minGrid[2], dims[2]), dims[2]),
  ];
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
  const u1 = fract(k * 0.7548776662466927);
  const u2 = fract(k * 0.5698402909980532);
  const u3 = fract(k * 0.4301597090019468);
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
export function createDdgiBindGroupLayout(device: GPUDevice): GPUBindGroupLayout {
  const visibility = fragmentStage | computeStage;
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
    ],
  });
}

export interface DdgiBindResources {
  readonly layout: GPUBindGroupLayout;
  readonly sampler: GPUSampler;
  readonly dummyGroup: GPUBindGroup;
}

const dummyCache = new WeakMap<GPUDevice, DdgiBindResources>();

/**
 * Returns the cached `@group(3)` layout, linear sampler, and a 1x1 dummy bind group with
 * `cascade_count = 0` so shading passes stay pipeline-unified when GI is disabled.
 */
export function ddgiBindResources(session: GpuSession): DdgiBindResources {
  const existing = dummyCache.get(session.device);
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
  const dummyGroup = device.createBindGroup({
    label: "icicle.gi.dummyGroup",
    layout,
    entries: [
      { binding: 0, resource: { buffer: uniformBuf } },
      { binding: 1, resource: dummyIrrad.createView({ dimension: "2d-array" }) },
      { binding: 2, resource: dummyDist.createView({ dimension: "2d-array" }) },
      { binding: 3, resource: sampler },
      { binding: 4, resource: { buffer: probeBuf } },
    ],
  });
  const res: DdgiBindResources = { layout, sampler, dummyGroup };
  dummyCache.set(device, res);
  return res;
}

/** Shared WGSL octahedral, toroidal and Chebyshev DDGI helpers (no fixed `@group` bindings). */
export const ddgiCommonWesl: string = /* wgsl */ `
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
  /** x: irradiance_gamma, y: depth_sharpness, z: bounce_intensity, w: max_ray_dist_mult. */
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
  let margin = min(0.5 * spacing, min(half_ext.x, min(half_ext.y, half_ext.z)) * 0.25);
  let inner_ext = max(half_ext - vec3f(margin), vec3f(0.0));
  let d = ddgi_sd_round_box(world_pos - center, inner_ext, 0.0);
  return saturate(d / max(margin, 1e-4));
}

/**
 * Direct single-cascade Chebyshev-weighted DDGI evaluation returning unscaled physical irradiance
 * (without \`giIntensity\`) so multi-bounce trace remains energy-conserving.
 */
fn ddgi_sample_cascade_ex(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  probes: ptr<storage, array<vec4f>, read>,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
  use_prev: bool,
) -> vec4f {
  let dims = vec3i(cfg.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let rows = u32(dims.y);
  let half_dims = dims / 2;
  let origin_i = ddgi_cascade_origin(cfg, cascade, use_prev);
  let spacing = cfg.cascade_origins[cascade].w;
  let min_grid = origin_i - half_dims;

  let p_bias = world_pos + (normal * cfg.params.y + view_dir * cfg.params.z) * spacing;
  let max_local = vec3f(dims - vec3i(1)) - vec3f(1e-4);
  let grid_f = clamp(p_bias / spacing - vec3f(min_grid), vec3f(0.0), max_local);
  let base_local = vec3i(floor(grid_f));
  let alpha = grid_f - vec3f(base_local);

  var sum_irrad = vec3f(0.0);
  var sum_w = 0.0;
  var non_dir_irrad = vec3f(0.0);
  var non_dir_w_sum = 0.0;
  var fallback_count = 0u;

  for (var k = 0u; k < 8u; k++) {
    let off = vec3i(i32(k & 1u), i32((k >> 1u) & 1u), i32((k >> 2u) & 1u));
    let g_coord = min_grid + base_local + off;
    let slot = ddgi_toroidal_slot(g_coord, dims);
    let col = u32(slot.x + slot.z * dims.x);
    let row = u32(slot.y);
    let p_idx = cascade * cfg.grid_dims.w + row * cols + col;
    let p_state = (*probes)[p_idx];

    var sample_col = col;
    var sample_row = row;
    var use_cheb = true;
    var probe_pos = vec3f(g_coord) * spacing + p_state.xyz;
    if (!ddgi_probe_is_active(p_state.w)) {
      if (p_state.w >= 2.5) { continue; }
      fallback_count += 1u;
      sample_col = u32(round(p_state.x));
      sample_row = u32(round(p_state.y));
      use_cheb = p_state.z <= 1.01;
      let fb_slot = vec3i(i32(sample_col % u32(dims.x)), i32(sample_row), i32(sample_col / u32(dims.x)));
      let fb_grid = ddgi_slot_to_grid(fb_slot, min_grid, dims);
      let fb_idx = cascade * cfg.grid_dims.w + sample_row * cols + sample_col;
      let fb_state = (*probes)[fb_idx];
      probe_pos = vec3f(fb_grid) * spacing + fb_state.xyz;
    }

    let to_unbiased = probe_pos - world_pos;
    let to_biased = probe_pos - p_bias;
    let dist_biased = length(to_biased) * 0.95;
    let dir_unbiased = to_unbiased / max(length(to_unbiased), 1e-5);
    let dir_biased = to_biased / max(length(to_biased), 1e-5);

    let wrap = (dot(normal, dir_unbiased) + 1.0) * 0.5;
    let base_w = wrap * wrap + 0.2;
    var w = base_w;

    if (use_cheb) {
      let dist_uv = ddgi_atlas_uv(sample_col, sample_row, cols, rows, ${DDGI_DISTANCE_TILE}u, -dir_biased);
      let moments = textureSampleLevel(dist_tex, samp, dist_uv, cascade, 0.0).rg;
      let mean = moments.x;
      let mean_sq = moments.y;
      var cheb = 1.0;
      if (dist_biased > mean) {
        let variance = abs(mean_sq - mean * mean);
        let diff = dist_biased - mean;
        let v = variance / max(variance + diff * diff, 1e-5);
        cheb = max(v * v, 0.0);
      }
      w *= cheb;
    }

    w = max(w, 0.001);
    if (w < 0.2) {
      w *= w / 0.2;
    }
    w = max(w, 1e-5);

    let trilin = mix(vec3f(1.0) - alpha, alpha, vec3f(off));
    let tri_w = saturate(trilin.x * trilin.y * trilin.z * 2.0);
    w *= tri_w;
    let nd_w = base_w * tri_w;

    let irrad_uv = ddgi_atlas_uv(sample_col, sample_row, cols, rows, ${DDGI_IRRADIANCE_TILE}u, sample_dir);
    let lin = max(textureSampleLevel(irrad_tex, samp, irrad_uv, cascade, 0.0).rgb, vec3f(0.0));
    let perceptual = sqrt(lin);
    sum_irrad += w * perceptual;
    sum_w += w;
    non_dir_irrad += nd_w * perceptual;
    non_dir_w_sum += nd_w;
  }

  if (non_dir_w_sum <= 1e-5) { return vec4f(0.0); }
  let dir_avg = sum_irrad / max(sum_w, 1e-6);
  let non_dir_avg = non_dir_irrad / non_dir_w_sum;
  let blend_dir = select(smoothstep(0.0002, 0.008, sum_w), 0.0, fallback_count >= 5u);
  let avg = mix(non_dir_avg, dir_avg, blend_dir);
  let decoded = avg * avg;
  return vec4f(decoded, max(sum_w, non_dir_w_sum));
}

fn ddgi_sample_cascade(
  cfg: DdgiUniforms,
  irrad_tex: texture_2d_array<f32>,
  dist_tex: texture_2d_array<f32>,
  samp: sampler,
  probes: ptr<storage, array<vec4f>, read>,
  cascade: u32,
  world_pos: vec3f,
  normal: vec3f,
  view_dir: vec3f,
  sample_dir: vec3f,
) -> vec4f {
  return ddgi_sample_cascade_ex(
    cfg, irrad_tex, dist_tex, samp, probes, cascade, world_pos, normal, view_dir, sample_dir, false,
  );
}
`;

/**
 * The upgraded `icicle::gi` WESL module bound at `@group(3)`.
 * Preserves `irradiance(dir)` and `set_hemisphere(sky, ground)` while adding `set_gi_context(...)`
 * with lazy per-pixel 2x2x2 Chebyshev probe-cage caching and smooth hemisphere fallback.
 */
export const giModuleWesl: string = /* wgsl */ `
${ddgiCommonWesl}

@group(3) @binding(0) var<uniform> ddgi: DdgiUniforms;
@group(3) @binding(1) var ddgi_irradiance: texture_2d_array<f32>;
@group(3) @binding(2) var ddgi_distance: texture_2d_array<f32>;
@group(3) @binding(3) var ddgi_sampler: sampler;
@group(3) @binding(4) var<storage, read> ddgi_probes: array<vec4f>;

var<private> gi_sky: vec3f;
var<private> gi_ground: vec3f;
var<private> gi_world_pos: vec3f;
var<private> gi_normal: vec3f;
var<private> gi_view: vec3f;
var<private> gi_force_hemisphere: bool;

// Per-pixel lazily cached 8-probe Chebyshev cage so multi-direction callers (e.g. Toon) evaluate visibility once.
var<private> gi_cage_ready: bool;
var<private> gi_cage_cascade: u32;
var<private> gi_cage_cols: u32;
var<private> gi_cage_rows: u32;
var<private> gi_cage_slots: array<vec2u, 8>;
var<private> gi_cage_valid: array<bool, 8>;
var<private> gi_cage_weights: array<f32, 8>;
var<private> gi_cage_nondir_weights: array<f32, 8>;
var<private> gi_cage_weight_sum: f32;
var<private> gi_cage_nondir_sum: f32;
var<private> gi_cage_fallback_count: u32;
var<private> gi_cage_blend: f32;

/** Sets hemisphere-only GI (used by unlit mode or passes without world position context). */
fn set_hemisphere(sky_color: vec3f, ground_color: vec3f) {
  gi_sky = sky_color;
  gi_ground = ground_color;
  gi_force_hemisphere = true;
  gi_cage_ready = false;
}

/** Sets world-space GI shading context for the current pixel; falls back to hemisphere when DDGI is disabled. */
fn set_gi_context(world_pos: vec3f, normal: vec3f, view_dir: vec3f) {
  gi_world_pos = world_pos;
  gi_normal = normal;
  gi_view = view_dir;
  gi_force_hemisphere = (ddgi.info.x == 0u);
  gi_cage_ready = false;
}

fn prepare_probe_cage() {
  gi_cage_weight_sum = 0.0;
  gi_cage_nondir_sum = 0.0;
  gi_cage_fallback_count = 0u;
  gi_cage_blend = 1.0;
  let ci = ddgi_select_cascade(ddgi, gi_world_pos);
  gi_cage_cascade = ci;
  if (ci >= ddgi.info.x) { return; }

  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let rows = u32(dims.y);
  gi_cage_cols = cols;
  gi_cage_rows = rows;

  let half_dims = dims / 2;
  let origin_i = vec3i(round(ddgi.cascade_origins[ci].xyz));
  let spacing = ddgi.cascade_origins[ci].w;
  let min_grid = origin_i - half_dims;

  let p_bias = gi_world_pos + (gi_normal * ddgi.params.y + gi_view * ddgi.params.z) * spacing;
  let max_local = vec3f(dims - vec3i(1)) - vec3f(1e-4);
  let grid_f = clamp(p_bias / spacing - vec3f(min_grid), vec3f(0.0), max_local);
  let base_local = vec3i(floor(grid_f));
  let alpha = grid_f - vec3f(base_local);

  var sum_w = 0.0;
  var non_dir_sum = 0.0;
  var fb_count = 0u;
  for (var k = 0u; k < 8u; k++) {
    let off = vec3i(i32(k & 1u), i32((k >> 1u) & 1u), i32((k >> 2u) & 1u));
    let g_coord = min_grid + base_local + off;
    let slot = ddgi_toroidal_slot(g_coord, dims);
    let col = u32(slot.x + slot.z * dims.x);
    let row = u32(slot.y);
    gi_cage_slots[k] = vec2u(col, row);
    gi_cage_valid[k] = false;
    gi_cage_weights[k] = 0.0;
    gi_cage_nondir_weights[k] = 0.0;

    let p_idx = ci * ddgi.grid_dims.w + row * cols + col;
    let p_state = ddgi_probes[p_idx];

    var sample_col = col;
    var sample_row = row;
    var use_cheb = true;
    var probe_pos = vec3f(g_coord) * spacing + p_state.xyz;
    if (!ddgi_probe_is_active(p_state.w)) {
      if (p_state.w >= 2.5) { continue; }
      fb_count += 1u;
      sample_col = u32(round(p_state.x));
      sample_row = u32(round(p_state.y));
      use_cheb = p_state.z <= 1.01;
      let fb_slot = vec3i(i32(sample_col % u32(dims.x)), i32(sample_row), i32(sample_col / u32(dims.x)));
      let fb_grid = ddgi_slot_to_grid(fb_slot, min_grid, dims);
      let fb_idx = ci * ddgi.grid_dims.w + sample_row * cols + sample_col;
      let fb_state = ddgi_probes[fb_idx];
      probe_pos = vec3f(fb_grid) * spacing + fb_state.xyz;
    }
    gi_cage_slots[k] = vec2u(sample_col, sample_row);
    gi_cage_valid[k] = true;

    let to_unbiased = probe_pos - gi_world_pos;
    let to_biased = probe_pos - p_bias;
    let dist_biased = length(to_biased) * 0.95;
    let dir_unbiased = to_unbiased / max(length(to_unbiased), 1e-5);
    let dir_biased = to_biased / max(length(to_biased), 1e-5);

    let wrap = (dot(gi_normal, dir_unbiased) + 1.0) * 0.5;
    let base_w = wrap * wrap + 0.2;
    var w = base_w;

    if (use_cheb) {
      let dist_uv = ddgi_atlas_uv(sample_col, sample_row, cols, rows, ${DDGI_DISTANCE_TILE}u, -dir_biased);
      let moments = textureSampleLevel(ddgi_distance, ddgi_sampler, dist_uv, ci, 0.0).rg;
      let mean = moments.x;
      let mean_sq = moments.y;
      var cheb = 1.0;
      if (dist_biased > mean) {
        let variance = abs(mean_sq - mean * mean);
        let diff = dist_biased - mean;
        let v = variance / max(variance + diff * diff, 1e-5);
        cheb = max(v * v, 0.0);
      }
      w *= cheb;
    }

    w = max(w, 0.001);
    if (w < 0.2) {
      w *= w / 0.2;
    }
    w = max(w, 1e-5);

    let trilin = mix(vec3f(1.0) - alpha, alpha, vec3f(off));
    let tri_w = saturate(trilin.x * trilin.y * trilin.z * 2.0);
    w *= tri_w;
    let nd_w = base_w * tri_w;

    gi_cage_weights[k] = w;
    gi_cage_nondir_weights[k] = nd_w;
    sum_w += w;
    non_dir_sum += nd_w;
  }

  gi_cage_weight_sum = sum_w;
  gi_cage_nondir_sum = non_dir_sum;
  gi_cage_fallback_count = fb_count;
  gi_cage_blend = ddgi_cascade_edge_blend(ddgi, ci, gi_world_pos);
}

/** Light arriving from direction \`dir\` (in units of E / pi): DDGI cascades when active, hemisphere otherwise. */
fn irradiance(dir: vec3f) -> vec3f {
  let hemi = mix(gi_ground, gi_sky, saturate(dir.y * 0.5 + 0.5));
  if (gi_force_hemisphere) { return hemi; }
  if (!gi_cage_ready) {
    prepare_probe_cage();
    gi_cage_ready = true;
  }
  if (gi_cage_nondir_sum <= 1e-5) { return hemi; }

  var sum_irrad = vec3f(0.0);
  var non_dir_irrad = vec3f(0.0);
  for (var k = 0u; k < 8u; k++) {
    if (!gi_cage_valid[k]) { continue; }
    let s = gi_cage_slots[k];
    let uv = ddgi_atlas_uv(s.x, s.y, gi_cage_cols, gi_cage_rows, ${DDGI_IRRADIANCE_TILE}u, dir);
    let lin = max(textureSampleLevel(ddgi_irradiance, ddgi_sampler, uv, gi_cage_cascade, 0.0).rgb, vec3f(0.0));
    let perceptual = sqrt(lin);
    sum_irrad += gi_cage_weights[k] * perceptual;
    non_dir_irrad += gi_cage_nondir_weights[k] * perceptual;
  }
  let dir_avg = sum_irrad / max(gi_cage_weight_sum, 1e-6);
  let non_dir_avg = non_dir_irrad / gi_cage_nondir_sum;
  let blend_dir = select(smoothstep(0.0002, 0.008, gi_cage_weight_sum), 0.0, gi_cage_fallback_count >= 5u);
  let avg = mix(non_dir_avg, dir_avg, blend_dir);
  let ddgi_primary = (avg * avg) * ddgi.params.w;
  let primary = mix(hemi, ddgi_primary, smoothstep(1e-5, 0.01, gi_cage_nondir_sum));

  if (gi_cage_blend > 0.0) {
    if (gi_cage_cascade + 1u < ddgi.info.x) {
      let outer = ddgi_sample_cascade(
        ddgi,
        ddgi_irradiance,
        ddgi_distance,
        ddgi_sampler,
        &ddgi_probes,
        gi_cage_cascade + 1u,
        gi_world_pos,
        gi_normal,
        gi_view,
        dir,
      );
      let outer_scaled = outer.rgb * ddgi.params.w;
      let fallback = mix(hemi, outer_scaled, smoothstep(1e-5, 0.01, outer.w));
      return mix(primary, fallback, gi_cage_blend);
    }
    return mix(primary, hemi, gi_cage_blend);
  }
  return primary;
}

/** Rough-specular indirect light: exact hemisphere parity when DDGI is disabled, roughness-attenuated when active. */
fn specular_indirect(reflect_dir: vec3f, roughness: f32) -> vec3f {
  let base = irradiance(reflect_dir);
  if (gi_force_hemisphere) { return base; }
  return base * mix(1.0, 0.85, roughness);
}
`;
