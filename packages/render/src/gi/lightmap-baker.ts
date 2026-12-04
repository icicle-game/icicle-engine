import type { Optional } from "@icicle-engine/core";
import type { MeshData } from "../pools/geometry-pool.ts";
import type { BakedTexture } from "../textures/baked-texture.ts";
import {
  buildRgbmBakedTexture,
  encodeLinearAtlasToRgbm,
  generateBoxChartUv1,
  LIGHTMAP_RGBM_MAX,
} from "./lightmap-uv.ts";

type Rgb = readonly [number, number, number];

/** Static mesh instance fed into `bakeLightmaps`. */
export interface LightmapBakeInstance {
  readonly id: number;
  readonly mesh: Pick<
    MeshData,
    "positions" | "normals" | "clusters" | "clusterVertices" | "clusterTriangles" | "uv1"
  >;
  /** Row-major 3x4 affine world matrix. */
  readonly world: readonly number[];
  readonly albedo: Rgb;
  readonly emissive: Rgb;
  readonly castShadow: boolean;
  readonly receiveLightmap: boolean;
  readonly scale: number;
}

/** Directional light descriptor (`direction` points toward the light). */
export interface LightmapDirectionalLight {
  readonly direction: Rgb;
  /** Linear radiance (already multiplied by intensity). */
  readonly color: Rgb;
  readonly castShadows: boolean;
}

/** Point light descriptor. */
export interface LightmapPointLight {
  readonly position: Rgb;
  readonly color: Rgb;
  readonly range: number;
}

/** Spot light descriptor (`direction` is unit emission direction). */
export interface LightmapSpotLight {
  readonly position: Rgb;
  readonly direction: Rgb;
  readonly color: Rgb;
  readonly range: number;
  readonly cosInner: number;
  readonly cosOuter: number;
}

/** Importance volume AABB prioritizing lightmap texel density and volumetric probe placement. */
export interface LightmapImportanceRegion {
  readonly bounds: readonly [number, number, number, number, number, number];
  readonly texelScale: number;
  readonly probeSpacing: number;
}

/** Tunable parameters for CPU lightmap and volumetric light probe baking. */
export interface LightmapBakeSettings {
  readonly atlasSize: number;
  readonly texelsPerUnit: number;
  readonly samples: number;
  readonly bounces: number;
  readonly bakeDirect: boolean;
  readonly probeSpacing: number;
  readonly maxRange: number;
  readonly denoise?: Optional<boolean>;
}

/** Complete input bundle for deterministic CPU lightmap baking. */
export interface LightmapBakeInput {
  readonly instances: readonly LightmapBakeInstance[];
  readonly directionalLights: readonly LightmapDirectionalLight[];
  readonly pointLights: readonly LightmapPointLight[];
  readonly spotLights: readonly LightmapSpotLight[];
  readonly skyColor: Rgb;
  readonly groundColor: Rgb;
  readonly importanceVolumes: readonly LightmapImportanceRegion[];
  readonly settings: LightmapBakeSettings;
}

/** Per-instance chart placement inside a baked lightmap atlas. */
export interface LightmapAllocation {
  readonly atlas: number;
  /** `[scaleU, scaleV, offsetU, offsetV]` mapping normalized `uv1` to atlas UV. */
  readonly st: readonly [number, number, number, number];
  readonly widthPx: number;
  readonly heightPx: number;
}

/** One baked square RGBM atlas produced by `bakeLightmaps`. */
export interface BakedLightmapAtlas {
  readonly size: number;
  /** Linear irradiance `E / pi` (`size * size * 3`). */
  readonly linear: Float32Array;
  /** Raw `size * size * 4` RGBA8 RGBM bytes at native baked size. */
  readonly rgbm: Uint8Array;
  /** Full-mip `TexturePages`-compatible wrap texture (`256 | 512 | 1024 | 2048`). */
  readonly texture: BakedTexture;
}

/** Uniform 3D volumetric irradiance probe grid (`E / pi` linear RGB per probe). */
export interface LightmapProbeGrid {
  readonly origin: readonly [number, number, number];
  readonly spacing: readonly [number, number, number];
  readonly dims: readonly [number, number, number];
  /** Packed linear RGB (`dims[0] * dims[1] * dims[2] * 3`). */
  readonly irradiance: Float32Array;
}

/** Summary metrics returned by `bakeLightmaps` and `lightmap.bake` / `lightmap.stats`. */
export interface LightmapBakeStats {
  readonly atlasCount: number;
  readonly atlasSize: number;
  readonly bakedEntities: number;
  readonly probeCount: number;
  readonly totalTriangles: number;
  readonly bakedTexels: number;
  readonly averageIrradiance: number;
  readonly bakeDirect: boolean;
}

/** Output of `bakeLightmaps`. */
export interface LightmapBakeResult {
  readonly atlases: readonly BakedLightmapAtlas[];
  readonly allocations: ReadonlyMap<number, LightmapAllocation>;
  readonly probes: Optional<LightmapProbeGrid>;
  readonly stats: LightmapBakeStats;
}

interface WorldTriangle {
  readonly instanceId: number;
  readonly p0x: number;
  readonly p0y: number;
  readonly p0z: number;
  readonly e1x: number;
  readonly e1y: number;
  readonly e1z: number;
  readonly e2x: number;
  readonly e2y: number;
  readonly e2z: number;
  readonly n0x: number;
  readonly n0y: number;
  readonly n0z: number;
  readonly n1x: number;
  readonly n1y: number;
  readonly n1z: number;
  readonly n2x: number;
  readonly n2y: number;
  readonly n2z: number;
  readonly fnx: number;
  readonly fny: number;
  readonly fnz: number;
  readonly u0: number;
  readonly v0: number;
  readonly u1: number;
  readonly v1: number;
  readonly u2: number;
  readonly v2: number;
  readonly ar: number;
  readonly ag: number;
  readonly ab: number;
  readonly er: number;
  readonly eg: number;
  readonly eb: number;
  readonly castShadow: boolean;
  readonly receiveLightmap: boolean;
  readonly area: number;
  readonly minX: number;
  readonly minY: number;
  readonly minZ: number;
  readonly maxX: number;
  readonly maxY: number;
  readonly maxZ: number;
  readonly cx: number;
  readonly cy: number;
  readonly cz: number;
}

interface BvhNode {
  readonly minX: number;
  readonly minY: number;
  readonly minZ: number;
  readonly maxX: number;
  readonly maxY: number;
  readonly maxZ: number;
  readonly left: number;
  readonly right: number;
  readonly first: number;
  readonly count: number;
}

const INV_PI = 1 / Math.PI;
const TWO_PI = Math.PI * 2;
const RAY_EPS = 1e-4;
const MAX_PROBES = 1024;

function pcgHash(x: number): number {
  let state = (Math.imul(x >>> 0, 747796405) + 2891336453) >>> 0;
  const word = Math.imul(((state >>> ((state >>> 28) + 4)) ^ state) >>> 0, 277803737) >>> 0;
  state = ((word >>> 22) ^ word) >>> 0;
  return state / 4294967296;
}

function hashSeed(a: number, b: number, c: number, d: number): number {
  let h = (a * 374761393) | 0;
  h = (h ^ Math.imul(b | 0, 668265263)) | 0;
  h = (h ^ Math.imul(c | 0, 2147483647)) | 0;
  h = (h ^ Math.imul(d | 0, 1274126177)) | 0;
  return h >>> 0;
}

function buildBvh(allTris: readonly WorldTriangle[]): {
  readonly nodes: readonly BvhNode[];
  readonly order: Uint32Array;
} {
  const shadowIndices: number[] = [];
  for (let i = 0; i < allTris.length; i++) {
    if ((allTris[i] as WorldTriangle).castShadow) shadowIndices.push(i);
  }
  const order = Uint32Array.from(shadowIndices);
  const nodes: BvhNode[] = [];
  if (order.length === 0) return { nodes, order };

  const build = (first: number, count: number): number => {
    let minX = Number.POSITIVE_INFINITY;
    let minY = Number.POSITIVE_INFINITY;
    let minZ = Number.POSITIVE_INFINITY;
    let maxX = Number.NEGATIVE_INFINITY;
    let maxY = Number.NEGATIVE_INFINITY;
    let maxZ = Number.NEGATIVE_INFINITY;
    let cMinX = Number.POSITIVE_INFINITY;
    let cMinY = Number.POSITIVE_INFINITY;
    let cMinZ = Number.POSITIVE_INFINITY;
    let cMaxX = Number.NEGATIVE_INFINITY;
    let cMaxY = Number.NEGATIVE_INFINITY;
    let cMaxZ = Number.NEGATIVE_INFINITY;
    for (let i = first; i < first + count; i++) {
      const t = allTris[order[i] as number] as WorldTriangle;
      if (t.minX < minX) minX = t.minX;
      if (t.minY < minY) minY = t.minY;
      if (t.minZ < minZ) minZ = t.minZ;
      if (t.maxX > maxX) maxX = t.maxX;
      if (t.maxY > maxY) maxY = t.maxY;
      if (t.maxZ > maxZ) maxZ = t.maxZ;
      if (t.cx < cMinX) cMinX = t.cx;
      if (t.cy < cMinY) cMinY = t.cy;
      if (t.cz < cMinZ) cMinZ = t.cz;
      if (t.cx > cMaxX) cMaxX = t.cx;
      if (t.cy > cMaxY) cMaxY = t.cy;
      if (t.cz > cMaxZ) cMaxZ = t.cz;
    }
    const idx = nodes.length;
    if (count <= 4) {
      nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, first, count });
      return idx;
    }
    const ex = cMaxX - cMinX;
    const ey = cMaxY - cMinY;
    const ez = cMaxZ - cMinZ;
    const axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
    const span = axis === 0 ? ex : axis === 1 ? ey : ez;
    if (span <= 1e-6) {
      nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, first, count });
      return idx;
    }
    const split = (axis === 0 ? cMinX : axis === 1 ? cMinY : cMinZ) + 0.5 * span;
    let lo = first;
    let hi = first + count - 1;
    while (lo <= hi) {
      const t = allTris[order[lo] as number] as WorldTriangle;
      const c = axis === 0 ? t.cx : axis === 1 ? t.cy : t.cz;
      if (c < split) {
        lo++;
      } else {
        const tmp = order[lo] as number;
        order[lo] = order[hi] as number;
        order[hi] = tmp;
        hi--;
      }
    }
    const leftCount = lo - first;
    if (leftCount === 0 || leftCount === count) {
      const mid = count >>> 1;
      nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, first: 0, count: 0 });
      const left = build(first, mid);
      const right = build(first + mid, count - mid);
      nodes[idx] = { minX, minY, minZ, maxX, maxY, maxZ, left, right, first: 0, count: 0 };
      return idx;
    }
    nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, first: 0, count: 0 });
    const left = build(first, leftCount);
    const right = build(lo, count - leftCount);
    nodes[idx] = { minX, minY, minZ, maxX, maxY, maxZ, left, right, first: 0, count: 0 };
    return idx;
  };

  build(0, order.length);
  return { nodes, order };
}

function hitAabb(
  node: BvhNode,
  ox: number,
  oy: number,
  oz: number,
  ix: number,
  iy: number,
  iz: number,
  tMax: number,
): boolean {
  const tx1 = (node.minX - ox) * ix;
  const tx2 = (node.maxX - ox) * ix;
  let tmin = Math.min(tx1, tx2);
  let tmax = Math.max(tx1, tx2);
  const ty1 = (node.minY - oy) * iy;
  const ty2 = (node.maxY - oy) * iy;
  tmin = Math.max(tmin, Math.min(ty1, ty2));
  tmax = Math.min(tmax, Math.max(ty1, ty2));
  const tz1 = (node.minZ - oz) * iz;
  const tz2 = (node.maxZ - oz) * iz;
  tmin = Math.max(tmin, Math.min(tz1, tz2));
  tmax = Math.min(tmax, Math.max(tz1, tz2));
  return tmax >= Math.max(RAY_EPS, tmin) && tmin < tMax;
}

interface RayHit {
  triIndex: number;
  t: number;
  u: number;
  v: number;
}

function traceBvh(
  tris: readonly WorldTriangle[],
  nodes: readonly BvhNode[],
  order: Uint32Array,
  ox: number,
  oy: number,
  oz: number,
  dx: number,
  dy: number,
  dz: number,
  maxDist: number,
  anyHit: boolean,
  stack: Int32Array,
  outHit: RayHit,
): boolean {
  if (nodes.length === 0) return false;
  const ix = Math.abs(dx) > 1e-12 ? 1 / dx : 1e12;
  const iy = Math.abs(dy) > 1e-12 ? 1 / dy : 1e12;
  const iz = Math.abs(dz) > 1e-12 ? 1 / dz : 1e12;
  let sp = 0;
  stack[sp++] = 0;
  let bestT = maxDist;
  let found = false;

  while (sp > 0) {
    const ni = stack[--sp] as number;
    const node = nodes[ni] as BvhNode;
    if (!hitAabb(node, ox, oy, oz, ix, iy, iz, bestT)) continue;
    if (node.count > 0) {
      const end = node.first + node.count;
      for (let i = node.first; i < end; i++) {
        const ti = order[i] as number;
        const tri = tris[ti] as WorldTriangle;
        const px = dy * tri.e2z - dz * tri.e2y;
        const py = dz * tri.e2x - dx * tri.e2z;
        const pz = dx * tri.e2y - dy * tri.e2x;
        const det = tri.e1x * px + tri.e1y * py + tri.e1z * pz;
        if (Math.abs(det) < 1e-9) continue;
        const invDet = 1 / det;
        const tx = ox - tri.p0x;
        const ty = oy - tri.p0y;
        const tz = oz - tri.p0z;
        const u = (tx * px + ty * py + tz * pz) * invDet;
        if (u < -1e-6 || u > 1 + 1e-6) continue;
        const qx = ty * tri.e1z - tz * tri.e1y;
        const qy = tz * tri.e1x - tx * tri.e1z;
        const qz = tx * tri.e1y - ty * tri.e1x;
        const v = (dx * qx + dy * qy + dz * qz) * invDet;
        if (v < -1e-6 || u + v > 1 + 1e-6) continue;
        const t = (tri.e2x * qx + tri.e2y * qy + tri.e2z * qz) * invDet;
        if (t > RAY_EPS && t < bestT) {
          bestT = t;
          outHit.triIndex = ti;
          outHit.t = t;
          outHit.u = u;
          outHit.v = v;
          found = true;
          if (anyHit) return true;
        }
      }
    } else {
      if (node.left >= 0) stack[sp++] = node.left;
      if (node.right >= 0) stack[sp++] = node.right;
    }
  }
  return found;
}

function transformNormal3x4(
  m: readonly number[],
  nx: number,
  ny: number,
  nz: number,
): [number, number, number] {
  const m0 = m[0] ?? 1;
  const m1 = m[1] ?? 0;
  const m2 = m[2] ?? 0;
  const m4 = m[4] ?? 0;
  const m5 = m[5] ?? 1;
  const m6 = m[6] ?? 0;
  const m8 = m[8] ?? 0;
  const m9 = m[9] ?? 0;
  const m10 = m[10] ?? 1;
  // Cofactor rows for inverse-transpose under non-uniform scale.
  const c0x = m5 * m10 - m6 * m9;
  const c0y = m6 * m8 - m4 * m10;
  const c0z = m4 * m9 - m5 * m8;
  const c1x = m9 * m2 - m10 * m1;
  const c1y = m10 * m0 - m8 * m2;
  const c1z = m8 * m1 - m9 * m0;
  const c2x = m1 * m6 - m2 * m5;
  const c2y = m2 * m4 - m0 * m6;
  const c2z = m0 * m5 - m1 * m4;
  const wx = c0x * nx + c0y * ny + c0z * nz;
  const wy = c1x * nx + c1y * ny + c1z * nz;
  const wz = c2x * nx + c2y * ny + c2z * nz;
  const len = Math.hypot(wx, wy, wz);
  if (len <= 1e-8) return [0, 1, 0];
  return [wx / len, wy / len, wz / len];
}

function buildIndicesFromClusters(mesh: LightmapBakeInstance["mesh"]): Uint32Array {
  const clusterCount = Math.floor(mesh.clusters.length / 4);
  let totalTris = 0;
  for (let c = 0; c < clusterCount; c++) {
    totalTris += mesh.clusters[c * 4 + 3] ?? 0;
  }
  const indices = new Uint32Array(totalTris * 3);
  let out = 0;
  for (let c = 0; c < clusterCount; c++) {
    const firstVertex = mesh.clusters[c * 4] ?? 0;
    const firstTri = mesh.clusters[c * 4 + 1] ?? 0;
    const triCount = mesh.clusters[c * 4 + 3] ?? 0;
    for (let t = 0; t < triCount; t++) {
      const tb = (firstTri + t) * 3;
      const k0 = mesh.clusterTriangles[tb] ?? 0;
      const k1 = mesh.clusterTriangles[tb + 1] ?? 0;
      const k2 = mesh.clusterTriangles[tb + 2] ?? 0;
      indices[out++] = mesh.clusterVertices[firstVertex + k0] ?? 0;
      indices[out++] = mesh.clusterVertices[firstVertex + k1] ?? 0;
      indices[out++] = mesh.clusterVertices[firstVertex + k2] ?? 0;
    }
  }
  return indices;
}

function aabbOverlaps(
  aMinX: number,
  aMinY: number,
  aMinZ: number,
  aMaxX: number,
  aMaxY: number,
  aMaxZ: number,
  b: readonly [number, number, number, number, number, number],
): boolean {
  return (
    aMaxX >= b[0] &&
    aMinX <= b[3] &&
    aMaxY >= b[1] &&
    aMinY <= b[4] &&
    aMaxZ >= b[2] &&
    aMinZ <= b[5]
  );
}

function orthonormalBasis(
  nx: number,
  ny: number,
  nz: number,
): readonly [number, number, number, number, number, number] {
  const sign = nz >= 0 ? 1 : -1;
  const a = -1 / (sign + nz);
  const b = nx * ny * a;
  const tx = 1 + sign * nx * nx * a;
  const ty = sign * b;
  const tz = -sign * nx;
  const bx = b;
  const by = sign + ny * ny * a;
  const bz = -ny;
  return [tx, ty, tz, bx, by, bz];
}

function evalHemisphereSky(dy: number, sky: Rgb, ground: Rgb): [number, number, number] {
  const t = Math.max(0, Math.min(1, dy * 0.5 + 0.5));
  return [
    ground[0] + (sky[0] - ground[0]) * t,
    ground[1] + (sky[1] - ground[1]) * t,
    ground[2] + (sky[2] - ground[2]) * t,
  ];
}

function dilateChart(
  linear: Float32Array,
  valid: Uint8Array,
  size: number,
  x0: number,
  y0: number,
  x1: number,
  y1: number,
  iterations: number,
): void {
  const minX = Math.max(0, x0);
  const minY = Math.max(0, y0);
  const maxX = Math.min(size - 1, x1);
  const maxY = Math.min(size - 1, y1);
  const nextValid = new Uint8Array(valid.length);
  nextValid.set(valid);
  const pending: number[] = [];

  for (let it = 0; it < iterations; it++) {
    pending.length = 0;
    for (let y = minY; y <= maxY; y++) {
      for (let x = minX; x <= maxX; x++) {
        const idx = y * size + x;
        if (valid[idx] !== 0) continue;
        let sr = 0;
        let sg = 0;
        let sb = 0;
        let count = 0;
        for (let dy = -1; dy <= 1; dy++) {
          const ny = y + dy;
          if (ny < minY || ny > maxY) continue;
          for (let dx = -1; dx <= 1; dx++) {
            if (dx === 0 && dy === 0) continue;
            const nx = x + dx;
            if (nx < minX || nx > maxX) continue;
            const nIdx = ny * size + nx;
            if (valid[nIdx] === 0) continue;
            sr += linear[nIdx * 3] ?? 0;
            sg += linear[nIdx * 3 + 1] ?? 0;
            sb += linear[nIdx * 3 + 2] ?? 0;
            count++;
          }
        }
        if (count > 0) {
          pending.push(idx, sr / count, sg / count, sb / count);
        }
      }
    }
    if (pending.length === 0) break;
    for (let i = 0; i < pending.length; i += 4) {
      const idx = pending[i] as number;
      linear[idx * 3] = pending[i + 1] as number;
      linear[idx * 3 + 1] = pending[i + 2] as number;
      linear[idx * 3 + 2] = pending[i + 3] as number;
      valid[idx] = 1;
    }
  }
}

function denoiseChart(
  linear: Float32Array,
  valid: Uint8Array,
  size: number,
  x0: number,
  y0: number,
  x1: number,
  y1: number,
): void {
  const w = x1 - x0 + 1;
  const h = y1 - y0 + 1;
  if (w <= 2 || h <= 2) return;
  const copy = new Float32Array(w * h * 3);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      const si = ((y0 + y) * size + (x0 + x)) * 3;
      const di = (y * w + x) * 3;
      copy[di] = linear[si] ?? 0;
      copy[di + 1] = linear[si + 1] ?? 0;
      copy[di + 2] = linear[si + 2] ?? 0;
    }
  }
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      const gi = (y0 + y) * size + (x0 + x);
      if (valid[gi] === 0) continue;
      const ci = (y * w + x) * 3;
      const cr = copy[ci] ?? 0;
      const cg = copy[ci + 1] ?? 0;
      const cb = copy[ci + 2] ?? 0;
      const cl = 0.2126 * cr + 0.7152 * cg + 0.0722 * cb;
      const sigma = Math.max(0.15, cl * 0.45);
      const inv2Sig2 = 1 / (2 * sigma * sigma);
      let sr = 0;
      let sg = 0;
      let sb = 0;
      let sw = 0;
      for (let dy = -1; dy <= 1; dy++) {
        const ny = y + dy;
        if (ny < 0 || ny >= h) continue;
        for (let dx = -1; dx <= 1; dx++) {
          const nx = x + dx;
          if (nx < 0 || nx >= w) continue;
          if (valid[(y0 + ny) * size + (x0 + nx)] === 0) continue;
          const ni = (ny * w + nx) * 3;
          const nr = copy[ni] ?? 0;
          const ng = copy[ni + 1] ?? 0;
          const nb = copy[ni + 2] ?? 0;
          const nl = 0.2126 * nr + 0.7152 * ng + 0.0722 * nb;
          const diff = nl - cl;
          const spatial = dx === 0 && dy === 0 ? 1.0 : dx === 0 || dy === 0 ? 0.5 : 0.25;
          const weight = spatial * Math.exp(-(diff * diff) * inv2Sig2);
          sr += nr * weight;
          sg += ng * weight;
          sb += nb * weight;
          sw += weight;
        }
      }
      if (sw > 1e-6) {
        linear[gi * 3] = sr / sw;
        linear[gi * 3 + 1] = sg / sw;
        linear[gi * 3 + 2] = sb / sw;
      }
    }
  }
}

/** Trilinearly samples a baked 3D `LightmapProbeGrid` at `worldPos` (returns `E / pi` irradiance). */
export function sampleProbeGrid(
  grid: LightmapProbeGrid,
  worldPos: readonly [number, number, number],
): { readonly irradiance: readonly [number, number, number]; readonly insideBounds: boolean } {
  const [dx, dy, dz] = grid.dims;
  const [ox, oy, oz] = grid.origin;
  const [sx, sy, sz] = grid.spacing;
  const fxRaw = sx > 1e-6 ? (worldPos[0] - ox) / sx : 0;
  const fyRaw = sy > 1e-6 ? (worldPos[1] - oy) / sy : 0;
  const fzRaw = sz > 1e-6 ? (worldPos[2] - oz) / sz : 0;
  const insideBounds =
    fxRaw >= -1e-4 &&
    fxRaw <= dx - 1 + 1e-4 &&
    fyRaw >= -1e-4 &&
    fyRaw <= dy - 1 + 1e-4 &&
    fzRaw >= -1e-4 &&
    fzRaw <= dz - 1 + 1e-4;

  const fx = Math.max(0, Math.min(dx - 1, fxRaw));
  const fy = Math.max(0, Math.min(dy - 1, fyRaw));
  const fz = Math.max(0, Math.min(dz - 1, fzRaw));
  const x0 = Math.floor(fx);
  const y0 = Math.floor(fy);
  const z0 = Math.floor(fz);
  const x1 = Math.min(dx - 1, x0 + 1);
  const y1 = Math.min(dy - 1, y0 + 1);
  const z1 = Math.min(dz - 1, z0 + 1);
  const tx = fx - x0;
  const ty = fy - y0;
  const tz = fz - z0;

  let r = 0;
  let g = 0;
  let b = 0;
  const data = grid.irradiance;
  for (let iz = 0; iz < 2; iz++) {
    const wz = iz === 0 ? 1 - tz : tz;
    const z = iz === 0 ? z0 : z1;
    for (let iy = 0; iy < 2; iy++) {
      const wy = iy === 0 ? 1 - ty : ty;
      const y = iy === 0 ? y0 : y1;
      for (let ix = 0; ix < 2; ix++) {
        const w = (ix === 0 ? 1 - tx : tx) * wy * wz;
        const x = ix === 0 ? x0 : x1;
        const off = ((z * dy + y) * dx + x) * 3;
        r += (data[off] ?? 0) * w;
        g += (data[off + 1] ?? 0) * w;
        b += (data[off + 2] ?? 0) * w;
      }
    }
  }
  return { irradiance: [r, g, b], insideBounds };
}

/**
 * Deterministic CPU raytraced multi-bounce lightmap and volumetric light probe baker.
 * All irradiance values are computed in `E / pi` units matching `icicle::gi::irradiance(dir)`.
 */
export function bakeLightmaps(input: LightmapBakeInput): LightmapBakeResult {
  const atlasSize = Math.max(16, Math.min(2048, Math.round(input.settings.atlasSize)));
  const maxRange = Math.max(1, input.settings.maxRange || LIGHTMAP_RGBM_MAX);
  const bounces = Math.max(0, Math.min(6, Math.floor(input.settings.bounces)));
  const samples = Math.max(1, Math.min(512, Math.floor(input.settings.samples)));
  const texelsPerUnit = Math.max(0.25, input.settings.texelsPerUnit);
  const bakeDirect = input.settings.bakeDirect;
  const denoise = input.settings.denoise ?? true;
  const gutter = Math.max(1, Math.min(4, Math.floor(atlasSize / 32)));

  // 1. Sort instances deterministically and expand to world-space triangles.
  const sortedInstances = [...input.instances].sort((a, b) => a.id - b.id);
  const allTris: WorldTriangle[] = [];
  const instanceArea = new Map<number, number>();
  const instanceBounds = new Map<number, [number, number, number, number, number, number]>();
  const instanceTris = new Map<number, WorldTriangle[]>();

  let sceneMinX = Number.POSITIVE_INFINITY;
  let sceneMinY = Number.POSITIVE_INFINITY;
  let sceneMinZ = Number.POSITIVE_INFINITY;
  let sceneMaxX = Number.NEGATIVE_INFINITY;
  let sceneMaxY = Number.NEGATIVE_INFINITY;
  let sceneMaxZ = Number.NEGATIVE_INFINITY;

  for (const inst of sortedInstances) {
    const { mesh, world: m } = inst;
    const indices = buildIndicesFromClusters(mesh);
    if (indices.length < 3) continue;
    const vertCount = Math.floor(mesh.positions.length / 3);
    const uv1 =
      mesh.uv1 && mesh.uv1.length >= vertCount * 2
        ? mesh.uv1
        : generateBoxChartUv1(mesh.positions, mesh.normals, indices);
    const nStride = mesh.normals.length >= vertCount * 7 ? 7 : 3;
    const m0 = m[0] ?? 1;
    const m1 = m[1] ?? 0;
    const m2 = m[2] ?? 0;
    const m3 = m[3] ?? 0;
    const m4 = m[4] ?? 0;
    const m5 = m[5] ?? 1;
    const m6 = m[6] ?? 0;
    const m7 = m[7] ?? 0;
    const m8 = m[8] ?? 0;
    const m9 = m[9] ?? 0;
    const m10 = m[10] ?? 1;
    const m11 = m[11] ?? 0;

    let areaSum = 0;
    let iMinX = Number.POSITIVE_INFINITY;
    let iMinY = Number.POSITIVE_INFINITY;
    let iMinZ = Number.POSITIVE_INFINITY;
    let iMaxX = Number.NEGATIVE_INFINITY;
    let iMaxY = Number.NEGATIVE_INFINITY;
    let iMaxZ = Number.NEGATIVE_INFINITY;
    const bucket: WorldTriangle[] = [];

    for (let i = 0; i + 2 < indices.length; i += 3) {
      const i0 = indices[i] as number;
      const i1 = indices[i + 1] as number;
      const i2 = indices[i + 2] as number;
      const lx0 = mesh.positions[i0 * 3] ?? 0;
      const ly0 = mesh.positions[i0 * 3 + 1] ?? 0;
      const lz0 = mesh.positions[i0 * 3 + 2] ?? 0;
      const lx1 = mesh.positions[i1 * 3] ?? 0;
      const ly1 = mesh.positions[i1 * 3 + 1] ?? 0;
      const lz1 = mesh.positions[i1 * 3 + 2] ?? 0;
      const lx2 = mesh.positions[i2 * 3] ?? 0;
      const ly2 = mesh.positions[i2 * 3 + 1] ?? 0;
      const lz2 = mesh.positions[i2 * 3 + 2] ?? 0;

      const p0x = m0 * lx0 + m1 * ly0 + m2 * lz0 + m3;
      const p0y = m4 * lx0 + m5 * ly0 + m6 * lz0 + m7;
      const p0z = m8 * lx0 + m9 * ly0 + m10 * lz0 + m11;
      const p1x = m0 * lx1 + m1 * ly1 + m2 * lz1 + m3;
      const p1y = m4 * lx1 + m5 * ly1 + m6 * lz1 + m7;
      const p1z = m8 * lx1 + m9 * ly1 + m10 * lz1 + m11;
      const p2x = m0 * lx2 + m1 * ly2 + m2 * lz2 + m3;
      const p2y = m4 * lx2 + m5 * ly2 + m6 * lz2 + m7;
      const p2z = m8 * lx2 + m9 * ly2 + m10 * lz2 + m11;

      const e1x = p1x - p0x;
      const e1y = p1y - p0y;
      const e1z = p1z - p0z;
      const e2x = p2x - p0x;
      const e2y = p2y - p0y;
      const e2z = p2z - p0z;
      const fx = e1y * e2z - e1z * e2y;
      const fy = e1z * e2x - e1x * e2z;
      const fz = e1x * e2y - e1y * e2x;
      const fLen = Math.hypot(fx, fy, fz);
      if (fLen <= 1e-10) continue;
      const area = 0.5 * fLen;
      areaSum += area;
      const fnx = fx / fLen;
      const fny = fy / fLen;
      const fnz = fz / fLen;

      const [n0x, n0y, n0z] = transformNormal3x4(
        m,
        mesh.normals[i0 * nStride] ?? fnx,
        mesh.normals[i0 * nStride + 1] ?? fny,
        mesh.normals[i0 * nStride + 2] ?? fnz,
      );
      const [n1x, n1y, n1z] = transformNormal3x4(
        m,
        mesh.normals[i1 * nStride] ?? fnx,
        mesh.normals[i1 * nStride + 1] ?? fny,
        mesh.normals[i1 * nStride + 2] ?? fnz,
      );
      const [n2x, n2y, n2z] = transformNormal3x4(
        m,
        mesh.normals[i2 * nStride] ?? fnx,
        mesh.normals[i2 * nStride + 1] ?? fny,
        mesh.normals[i2 * nStride + 2] ?? fnz,
      );

      const minX = Math.min(p0x, p1x, p2x);
      const minY = Math.min(p0y, p1y, p2y);
      const minZ = Math.min(p0z, p1z, p2z);
      const maxX = Math.max(p0x, p1x, p2x);
      const maxY = Math.max(p0y, p1y, p2y);
      const maxZ = Math.max(p0z, p1z, p2z);
      if (minX < iMinX) iMinX = minX;
      if (minY < iMinY) iMinY = minY;
      if (minZ < iMinZ) iMinZ = minZ;
      if (maxX > iMaxX) iMaxX = maxX;
      if (maxY > iMaxY) iMaxY = maxY;
      if (maxZ > iMaxZ) iMaxZ = maxZ;

      const tri: WorldTriangle = {
        instanceId: inst.id,
        p0x,
        p0y,
        p0z,
        e1x,
        e1y,
        e1z,
        e2x,
        e2y,
        e2z,
        n0x,
        n0y,
        n0z,
        n1x,
        n1y,
        n1z,
        n2x,
        n2y,
        n2z,
        fnx,
        fny,
        fnz,
        u0: uv1[i0 * 2] ?? 0,
        v0: uv1[i0 * 2 + 1] ?? 0,
        u1: uv1[i1 * 2] ?? 0,
        v1: uv1[i1 * 2 + 1] ?? 0,
        u2: uv1[i2 * 2] ?? 0,
        v2: uv1[i2 * 2 + 1] ?? 0,
        ar: inst.albedo[0],
        ag: inst.albedo[1],
        ab: inst.albedo[2],
        er: inst.emissive[0],
        eg: inst.emissive[1],
        eb: inst.emissive[2],
        castShadow: inst.castShadow,
        receiveLightmap: inst.receiveLightmap,
        area,
        minX,
        minY,
        minZ,
        maxX,
        maxY,
        maxZ,
        cx: (p0x + p1x + p2x) / 3,
        cy: (p0y + p1y + p2y) / 3,
        cz: (p0z + p1z + p2z) / 3,
      };
      allTris.push(tri);
      if (inst.receiveLightmap) bucket.push(tri);
    }

    if (bucket.length > 0) {
      instanceArea.set(inst.id, areaSum);
      instanceBounds.set(inst.id, [iMinX, iMinY, iMinZ, iMaxX, iMaxY, iMaxZ]);
      instanceTris.set(inst.id, bucket);
    }
    if (iMinX < sceneMinX) sceneMinX = iMinX;
    if (iMinY < sceneMinY) sceneMinY = iMinY;
    if (iMinZ < sceneMinZ) sceneMinZ = iMinZ;
    if (iMaxX > sceneMaxX) sceneMaxX = iMaxX;
    if (iMaxY > sceneMaxY) sceneMaxY = iMaxY;
    if (iMaxZ > sceneMaxZ) sceneMaxZ = iMaxZ;
  }

  // 2. Build deterministic BVH for shadow & bounce rays.
  const bvh = buildBvh(allTris);
  const stack = new Int32Array(Math.max(64, bvh.nodes.length));
  const hit: RayHit = { triIndex: -1, t: 0, u: 0, v: 0 };

  // Direct irradiance (in units of E / pi) arriving at (px, py, pz) with unit normal (nx, ny, nz).
  const evalDirectIrradiance = (
    px: number,
    py: number,
    pz: number,
    nx: number,
    ny: number,
    nz: number,
  ): [number, number, number] => {
    let dr = 0;
    let dg = 0;
    let db = 0;
    const ox = px + nx * 2e-3;
    const oy = py + ny * 2e-3;
    const oz = pz + nz * 2e-3;

    for (const dl of input.directionalLights) {
      const lx = dl.direction[0];
      const ly = dl.direction[1];
      const lz = dl.direction[2];
      const ndl = nx * lx + ny * ly + nz * lz;
      if (ndl <= 0) continue;
      if (
        dl.castShadows &&
        traceBvh(allTris, bvh.nodes, bvh.order, ox, oy, oz, lx, ly, lz, 1e6, true, stack, hit)
      ) {
        continue;
      }
      const f = ndl * INV_PI;
      dr += dl.color[0] * f;
      dg += dl.color[1] * f;
      db += dl.color[2] * f;
    }

    for (const pl of input.pointLights) {
      const vx = pl.position[0] - px;
      const vy = pl.position[1] - py;
      const vz = pl.position[2] - pz;
      const d2 = vx * vx + vy * vy + vz * vz;
      if (d2 <= 1e-8 || d2 >= pl.range * pl.range) continue;
      const dist = Math.sqrt(d2);
      const lx = vx / dist;
      const ly = vy / dist;
      const lz = vz / dist;
      const ndl = nx * lx + ny * ly + nz * lz;
      if (ndl <= 0) continue;
      if (
        traceBvh(
          allTris,
          bvh.nodes,
          bvh.order,
          ox,
          oy,
          oz,
          lx,
          ly,
          lz,
          dist - 2e-3,
          true,
          stack,
          hit,
        )
      ) {
        continue;
      }
      const ratio = dist / pl.range;
      const window = Math.max(0, 1 - ratio * ratio * ratio * ratio);
      const atten = (window * window) / Math.max(d2, 0.01);
      const f = ndl * atten * INV_PI;
      dr += pl.color[0] * f;
      dg += pl.color[1] * f;
      db += pl.color[2] * f;
    }

    for (const sl of input.spotLights) {
      const vx = sl.position[0] - px;
      const vy = sl.position[1] - py;
      const vz = sl.position[2] - pz;
      const d2 = vx * vx + vy * vy + vz * vz;
      if (d2 <= 1e-8 || d2 >= sl.range * sl.range) continue;
      const dist = Math.sqrt(d2);
      const lx = vx / dist;
      const ly = vy / dist;
      const lz = vz / dist;
      const ndl = nx * lx + ny * ly + nz * lz;
      if (ndl <= 0) continue;
      const cosTheta = -(lx * sl.direction[0] + ly * sl.direction[1] + lz * sl.direction[2]);
      if (cosTheta <= sl.cosOuter) continue;
      if (
        traceBvh(
          allTris,
          bvh.nodes,
          bvh.order,
          ox,
          oy,
          oz,
          lx,
          ly,
          lz,
          dist - 2e-3,
          true,
          stack,
          hit,
        )
      ) {
        continue;
      }
      const cone = Math.max(
        0,
        Math.min(1, (cosTheta - sl.cosOuter) / Math.max(sl.cosInner - sl.cosOuter, 1e-4)),
      );
      const ratio = dist / sl.range;
      const window = Math.max(0, 1 - ratio * ratio * ratio * ratio);
      const atten = (window * window * cone * cone) / Math.max(d2, 0.01);
      const f = ndl * atten * INV_PI;
      dr += sl.color[0] * f;
      dg += sl.color[1] * f;
      db += sl.color[2] * f;
    }

    return [dr, dg, db];
  };

  // Multi-bounce cosine-weighted indirect path trace returning incoming radiance average (= E / pi).
  const evalIndirectIrradiance = (
    px: number,
    py: number,
    pz: number,
    nx: number,
    ny: number,
    nz: number,
    seedA: number,
    seedB: number,
    rayCount: number,
  ): [number, number, number] => {
    if (bounces === 0) {
      return evalHemisphereSky(ny, input.skyColor, input.groundColor);
    }
    let accR = 0;
    let accG = 0;
    let accB = 0;

    for (let s = 0; s < rayCount; s++) {
      let curPx = px;
      let curPy = py;
      let curPz = pz;
      let curNx = nx;
      let curNy = ny;
      let curNz = nz;
      let thrR = 1;
      let thrG = 1;
      let thrB = 1;

      for (let b = 0; b < bounces; b++) {
        const seed = hashSeed(seedA, seedB, s, b + 1);
        // Stratified cosine-weighted hemisphere sampling.
        const r1 = (s + pcgHash(seed)) / rayCount;
        const r2 = pcgHash(seed ^ 0x9e3779b9);
        const phi = TWO_PI * r1;
        const sinTheta = Math.sqrt(Math.max(0, r2));
        const cosTheta = Math.sqrt(Math.max(0, 1 - r2));
        const lx = Math.cos(phi) * sinTheta;
        const ly = Math.sin(phi) * sinTheta;
        const lz = cosTheta;

        const [tx, ty, tz, bx, by, bz] = orthonormalBasis(curNx, curNy, curNz);
        const dx = tx * lx + bx * ly + curNx * lz;
        const dy = ty * lx + by * ly + curNy * lz;
        const dz = tz * lx + bz * ly + curNz * lz;

        const ox = curPx + curNx * 2e-3;
        const oy = curPy + curNy * 2e-3;
        const oz = curPz + curNz * 2e-3;

        if (
          !traceBvh(allTris, bvh.nodes, bvh.order, ox, oy, oz, dx, dy, dz, 1e6, false, stack, hit)
        ) {
          const [sr, sg, sb] = evalHemisphereSky(dy, input.skyColor, input.groundColor);
          accR += thrR * sr;
          accG += thrG * sg;
          accB += thrB * sb;
          break;
        }

        const hTri = allTris[hit.triIndex] as WorldTriangle;
        const hx = ox + dx * hit.t;
        const hy = oy + dy * hit.t;
        const hz = oz + dz * hit.t;
        const w0 = 1 - hit.u - hit.v;
        let hnx = hTri.n0x * w0 + hTri.n1x * hit.u + hTri.n2x * hit.v;
        let hny = hTri.n0y * w0 + hTri.n1y * hit.u + hTri.n2y * hit.v;
        let hnz = hTri.n0z * w0 + hTri.n1z * hit.u + hTri.n2z * hit.v;
        const nLen = Math.hypot(hnx, hny, hnz);
        if (nLen > 1e-6) {
          hnx /= nLen;
          hny /= nLen;
          hnz /= nLen;
        } else {
          hnx = hTri.fnx;
          hny = hTri.fny;
          hnz = hTri.fnz;
        }
        // Flip normal toward incoming ray for thin double-sided planes / backfaces.
        if (hnx * dx + hny * dy + hnz * dz > 0) {
          hnx = -hnx;
          hny = -hny;
          hnz = -hnz;
        }

        // Emissive radiance + Lambertian outgoing radiance (albedo * (E_direct / pi)).
        accR += thrR * hTri.er;
        accG += thrG * hTri.eg;
        accB += thrB * hTri.eb;
        const [dirR, dirG, dirB] = evalDirectIrradiance(hx, hy, hz, hnx, hny, hnz);
        accR += thrR * hTri.ar * dirR;
        accG += thrG * hTri.ag * dirG;
        accB += thrB * hTri.ab * dirB;

        thrR *= hTri.ar;
        thrG *= hTri.ag;
        thrB *= hTri.ab;
        if (thrR + thrG + thrB < 1e-4) break;
        curPx = hx;
        curPy = hy;
        curPz = hz;
        curNx = hnx;
        curNy = hny;
        curNz = hnz;
      }
    }
    const inv = 1 / rayCount;
    return [accR * inv, accG * inv, accB * inv];
  };

  // 3. Shelf-pack receiving instance charts into square atlasSize x atlasSize pages.
  const maxChartPx = Math.max(8, atlasSize - 2 * gutter);
  const charts: Array<{ readonly id: number; readonly sizePx: number }> = [];
  for (const inst of sortedInstances) {
    const area = instanceArea.get(inst.id);
    if (area === undefined || area <= 0) continue;
    const b = instanceBounds.get(inst.id);
    let importanceScale = 1;
    if (b && input.importanceVolumes.length > 0) {
      let best = 0;
      for (const iv of input.importanceVolumes) {
        if (aabbOverlaps(b[0], b[1], b[2], b[3], b[4], b[5], iv.bounds)) {
          best = Math.max(best, Math.max(0.1, iv.texelScale));
        }
      }
      if (best > 0) importanceScale = best;
    }
    const raw = Math.ceil(
      Math.sqrt(area) * texelsPerUnit * Math.max(0.1, inst.scale) * importanceScale,
    );
    const sizePx = Math.max(8, Math.min(maxChartPx, raw));
    charts.push({ id: inst.id, sizePx });
  }
  charts.sort((a, b) => b.sizePx - a.sizePx || a.id - b.id);

  interface WorkingAtlas {
    readonly linear: Float32Array;
    readonly valid: Uint8Array;
    cursorX: number;
    cursorY: number;
    rowHeight: number;
  }
  const working: WorkingAtlas[] = [];
  const allocations = new Map<number, LightmapAllocation>();
  const chartRects = new Map<
    number,
    { readonly atlas: number; readonly x: number; readonly y: number; readonly size: number }
  >();

  const allocateAtlas = (): WorkingAtlas => {
    const wa: WorkingAtlas = {
      linear: new Float32Array(atlasSize * atlasSize * 3),
      valid: new Uint8Array(atlasSize * atlasSize),
      cursorX: gutter,
      cursorY: gutter,
      rowHeight: 0,
    };
    working.push(wa);
    return wa;
  };

  for (const ch of charts) {
    const need = ch.sizePx + gutter;
    let chosenIdx = -1;
    for (let ai = 0; ai < working.length; ai++) {
      const wa = working[ai] as WorkingAtlas;
      if (wa.cursorX + need <= atlasSize && wa.cursorY + need <= atlasSize) {
        chosenIdx = ai;
        break;
      }
      if (gutter + need <= atlasSize && wa.cursorY + wa.rowHeight + gutter + need <= atlasSize) {
        wa.cursorX = gutter;
        wa.cursorY += wa.rowHeight + gutter;
        wa.rowHeight = 0;
        chosenIdx = ai;
        break;
      }
    }
    if (chosenIdx < 0) {
      allocateAtlas();
      chosenIdx = working.length - 1;
    }
    const wa = working[chosenIdx] as WorkingAtlas;
    const rx = wa.cursorX;
    const ry = wa.cursorY;
    wa.cursorX += need;
    if (ch.sizePx > wa.rowHeight) wa.rowHeight = ch.sizePx;
    chartRects.set(ch.id, { atlas: chosenIdx, x: rx, y: ry, size: ch.sizePx });
    allocations.set(ch.id, {
      atlas: chosenIdx,
      st: [ch.sizePx / atlasSize, ch.sizePx / atlasSize, rx / atlasSize, ry / atlasSize],
      widthPx: ch.sizePx,
      heightPx: ch.sizePx,
    });
  }

  // 4. Rasterize UV1 triangles and trace direct + multi-bounce indirect irradiance.
  let irrSum = 0;
  let irrCount = 0;
  for (const ch of charts) {
    const rect = chartRects.get(ch.id);
    const tris = instanceTris.get(ch.id);
    if (!rect || !tris) continue;
    const wa = working[rect.atlas] as WorkingAtlas;
    const cs = rect.size;

    for (const tri of tris) {
      const tu0 = tri.u0 * cs;
      const tv0 = tri.v0 * cs;
      const tu1 = tri.u1 * cs;
      const tv1 = tri.v1 * cs;
      const tu2 = tri.u2 * cs;
      const tv2 = tri.v2 * cs;

      const minTx = Math.max(0, Math.floor(Math.min(tu0, tu1, tu2) - 0.5));
      const maxTx = Math.min(cs - 1, Math.ceil(Math.max(tu0, tu1, tu2) + 0.5));
      const minTy = Math.max(0, Math.floor(Math.min(tv0, tv1, tv2) - 0.5));
      const maxTy = Math.min(cs - 1, Math.ceil(Math.max(tv0, tv1, tv2) + 0.5));

      const denom = (tv1 - tv2) * (tu0 - tu2) + (tu2 - tu1) * (tv0 - tv2);
      if (Math.abs(denom) < 1e-8) continue;
      const invDenom = 1 / denom;

      for (let ty = minTy; ty <= maxTy; ty++) {
        const pyUv = ty + 0.5;
        for (let tx = minTx; tx <= maxTx; tx++) {
          const pxUv = tx + 0.5;
          let b0 = ((tv1 - tv2) * (pxUv - tu2) + (tu2 - tu1) * (pyUv - tv2)) * invDenom;
          let b1 = ((tv2 - tv0) * (pxUv - tu2) + (tu0 - tu2) * (pyUv - tv2)) * invDenom;
          let b2 = 1 - b0 - b1;
          const margin = 0.04;
          if (b0 < -margin || b1 < -margin || b2 < -margin) continue;
          // Clamp borderline conservative texels onto the triangle interior.
          if (b0 < 0 || b1 < 0 || b2 < 0) {
            b0 = Math.max(0, b0);
            b1 = Math.max(0, b1);
            b2 = Math.max(0, b2);
            const sum = b0 + b1 + b2;
            if (sum <= 1e-6) continue;
            b0 /= sum;
            b1 /= sum;
            b2 /= sum;
          }

          const gx: number = rect.x + tx;
          const gy: number = rect.y + ty;
          const idx = gy * atlasSize + gx;
          if (wa.valid[idx] !== 0) continue;

          const wx = tri.p0x + tri.e1x * b1 + tri.e2x * b2;
          const wy = tri.p0y + tri.e1y * b1 + tri.e2y * b2;
          const wz = tri.p0z + tri.e1z * b1 + tri.e2z * b2;
          let nx = tri.n0x * b0 + tri.n1x * b1 + tri.n2x * b2;
          let ny = tri.n0y * b0 + tri.n1y * b1 + tri.n2y * b2;
          let nz = tri.n0z * b0 + tri.n1z * b1 + tri.n2z * b2;
          const nLen = Math.hypot(nx, ny, nz);
          if (nLen > 1e-6) {
            nx /= nLen;
            ny /= nLen;
            nz /= nLen;
          } else {
            nx = tri.fnx;
            ny = tri.fny;
            nz = tri.fnz;
          }

          const [ir, ig, ib] = evalIndirectIrradiance(
            wx,
            wy,
            wz,
            nx,
            ny,
            nz,
            ch.id,
            ty * atlasSize + tx,
            samples,
          );
          let outR = ir;
          let outG = ig;
          let outB = ib;
          if (bakeDirect) {
            const [dr, dg, db] = evalDirectIrradiance(wx, wy, wz, nx, ny, nz);
            outR += dr;
            outG += dg;
            outB += db;
          }
          wa.linear[idx * 3] = Math.min(maxRange, Math.max(0, outR));
          wa.linear[idx * 3 + 1] = Math.min(maxRange, Math.max(0, outG));
          wa.linear[idx * 3 + 2] = Math.min(maxRange, Math.max(0, outB));
          wa.valid[idx] = 1;
          irrSum += (outR + outG + outB) / 3;
          irrCount++;
        }
      }
    }

    if (denoise) {
      denoiseChart(
        wa.linear,
        wa.valid,
        atlasSize,
        rect.x,
        rect.y,
        rect.x + cs - 1,
        rect.y + cs - 1,
      );
    }
    dilateChart(
      wa.linear,
      wa.valid,
      atlasSize,
      rect.x - gutter,
      rect.y - gutter,
      rect.x + cs - 1 + gutter,
      rect.y + cs - 1 + gutter,
      gutter + 2,
    );
  }

  // 5. Encode baked atlases to RGBM + full-mip TexturePages BakedTextures.
  const atlases: BakedLightmapAtlas[] = working.map((wa) => ({
    size: atlasSize,
    linear: wa.linear,
    rgbm: encodeLinearAtlasToRgbm(wa.linear, atlasSize, atlasSize, maxRange),
    texture: buildRgbmBakedTexture(wa.linear, atlasSize, atlasSize, maxRange),
  }));

  // 6. Build 3D Volumetric Light Probe Grid (scoped to LightmapImportanceVolumes or padded scene AABB).
  let probes: Optional<LightmapProbeGrid>;
  let pMinX = Number.POSITIVE_INFINITY;
  let pMinY = Number.POSITIVE_INFINITY;
  let pMinZ = Number.POSITIVE_INFINITY;
  let pMaxX = Number.NEGATIVE_INFINITY;
  let pMaxY = Number.NEGATIVE_INFINITY;
  let pMaxZ = Number.NEGATIVE_INFINITY;
  let spacingTarget = Math.max(0.25, input.settings.probeSpacing || 2.0);

  if (input.importanceVolumes.length > 0) {
    let minOverride = Number.POSITIVE_INFINITY;
    for (const iv of input.importanceVolumes) {
      const b = iv.bounds;
      if (b[0] < pMinX) pMinX = b[0];
      if (b[1] < pMinY) pMinY = b[1];
      if (b[2] < pMinZ) pMinZ = b[2];
      if (b[3] > pMaxX) pMaxX = b[3];
      if (b[4] > pMaxY) pMaxY = b[4];
      if (b[5] > pMaxZ) pMaxZ = b[5];
      if (iv.probeSpacing > 0 && iv.probeSpacing < minOverride) {
        minOverride = iv.probeSpacing;
      }
    }
    if (Number.isFinite(minOverride)) spacingTarget = Math.max(0.25, minOverride);
  } else if (Number.isFinite(sceneMinX)) {
    pMinX = sceneMinX - 0.5;
    pMinY = sceneMinY - 0.5;
    pMinZ = sceneMinZ - 0.5;
    pMaxX = sceneMaxX + 0.5;
    pMaxY = sceneMaxY + 0.5;
    pMaxZ = sceneMaxZ + 0.5;
  }

  let probeCount = 0;
  if (Number.isFinite(pMinX) && allTris.length > 0) {
    const extX = Math.max(0.1, pMaxX - pMinX);
    const extY = Math.max(0.1, pMaxY - pMinY);
    const extZ = Math.max(0.1, pMaxZ - pMinZ);
    let nx = Math.max(2, Math.round(extX / spacingTarget) + 1);
    let ny = Math.max(2, Math.round(extY / spacingTarget) + 1);
    let nz = Math.max(2, Math.round(extZ / spacingTarget) + 1);
    while (nx * ny * nz > MAX_PROBES) {
      if (nx >= ny && nx >= nz && nx > 2) nx--;
      else if (ny >= nz && ny > 2) ny--;
      else if (nz > 2) nz--;
      else break;
    }
    const sx = extX / Math.max(1, nx - 1);
    const sy = extY / Math.max(1, ny - 1);
    const sz = extZ / Math.max(1, nz - 1);
    probeCount = nx * ny * nz;
    const data = new Float32Array(probeCount * 3);
    const probeRays = Math.max(8, Math.min(32, samples));
    const goldenAngle = Math.PI * (3 - Math.sqrt(5));

    for (let iz = 0; iz < nz; iz++) {
      const pz = pMinZ + iz * sz;
      for (let iy = 0; iy < ny; iy++) {
        const py = pMinY + iy * sy;
        for (let ix = 0; ix < nx; ix++) {
          const px = pMinX + ix * sx;
          let sr = 0;
          let sg = 0;
          let sb = 0;
          for (let r = 0; r < probeRays; r++) {
            const dy = 1 - ((r + 0.5) / probeRays) * 2;
            const rad = Math.sqrt(Math.max(0, 1 - dy * dy));
            const phi = goldenAngle * r;
            const dx = Math.cos(phi) * rad;
            const dz = Math.sin(phi) * rad;
            if (
              !traceBvh(
                allTris,
                bvh.nodes,
                bvh.order,
                px,
                py,
                pz,
                dx,
                dy,
                dz,
                1e6,
                false,
                stack,
                hit,
              )
            ) {
              const [kr, kg, kb] = evalHemisphereSky(dy, input.skyColor, input.groundColor);
              sr += kr;
              sg += kg;
              sb += kb;
              continue;
            }
            const hTri = allTris[hit.triIndex] as WorldTriangle;
            const hx = px + dx * hit.t;
            const hy = py + dy * hit.t;
            const hz = pz + dz * hit.t;
            let hnx = hTri.fnx;
            let hny = hTri.fny;
            let hnz = hTri.fnz;
            if (hnx * dx + hny * dy + hnz * dz > 0) {
              hnx = -hnx;
              hny = -hny;
              hnz = -hnz;
            }
            const [dr, dg, db] = evalDirectIrradiance(hx, hy, hz, hnx, hny, hnz);
            sr += hTri.er + hTri.ar * dr;
            sg += hTri.eg + hTri.ag * dg;
            sb += hTri.eb + hTri.ab * db;
          }
          const off = ((iz * ny + iy) * nx + ix) * 3;
          data[off] = Math.min(maxRange, Math.max(0, sr / probeRays));
          data[off + 1] = Math.min(maxRange, Math.max(0, sg / probeRays));
          data[off + 2] = Math.min(maxRange, Math.max(0, sb / probeRays));
        }
      }
    }
    probes = {
      origin: [pMinX, pMinY, pMinZ],
      spacing: [sx, sy, sz],
      dims: [nx, ny, nz],
      irradiance: data,
    };
  }

  return {
    atlases,
    allocations,
    probes,
    stats: {
      atlasCount: atlases.length,
      atlasSize,
      bakedEntities: allocations.size,
      probeCount,
      totalTriangles: allTris.length,
      bakedTexels: irrCount,
      averageIrradiance: irrCount > 0 ? irrSum / irrCount : 0,
      bakeDirect,
    },
  };
}
