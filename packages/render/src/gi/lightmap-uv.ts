import type { BakedTexture } from "../textures/baked-texture.ts";

/** Default linear HDR peak encoded by RGBM lightmap textures (`rgb * a * LIGHTMAP_RGBM_MAX`). */
export const LIGHTMAP_RGBM_MAX = 16.0;

const WRAP_PAGE_TIERS: readonly number[] = [256, 512, 1024, 2048];

/** Encodes a non-negative linear RGB irradiance triplet into 8-bit RGBM (`[r8, g8, b8, a8]`). */
export function encodeRgbToRgbm(
  r: number,
  g: number,
  b: number,
  maxRange: number = LIGHTMAP_RGBM_MAX,
): readonly [number, number, number, number] {
  const safeRange = Math.max(1e-4, maxRange);
  const cr = Math.max(0, Number.isFinite(r) ? r : 0) / safeRange;
  const cg = Math.max(0, Number.isFinite(g) ? g : 0) / safeRange;
  const cb = Math.max(0, Number.isFinite(b) ? b : 0) / safeRange;
  const peak = Math.max(cr, cg, cb);
  if (peak <= 1e-6) return [0, 0, 0, 0];
  const mRaw = Math.min(1, peak);
  const a8 = Math.max(1, Math.min(255, Math.ceil(mRaw * 255)));
  const m = a8 / 255;
  const r8 = Math.max(0, Math.min(255, Math.round(Math.min(1, cr / m) * 255)));
  const g8 = Math.max(0, Math.min(255, Math.round(Math.min(1, cg / m) * 255)));
  const b8 = Math.max(0, Math.min(255, Math.round(Math.min(1, cb / m) * 255)));
  return [r8, g8, b8, a8];
}

/** Decodes an 8-bit RGBM texel back to linear RGB irradiance. */
export function decodeRgbmToRgb(
  r8: number,
  g8: number,
  b8: number,
  a8: number,
  maxRange: number = LIGHTMAP_RGBM_MAX,
): readonly [number, number, number] {
  const scale = (a8 / 255) * maxRange * (1 / 255);
  return [r8 * scale, g8 * scale, b8 * scale];
}

/** Encodes an interleaved linear RGB float buffer (`width * height * 3`) into RGBA8 RGBM bytes. */
export function encodeLinearAtlasToRgbm(
  linearRgb: Float32Array,
  width: number,
  height: number,
  maxRange: number = LIGHTMAP_RGBM_MAX,
): Uint8Array {
  const pixels = width * height;
  const out = new Uint8Array(pixels * 4);
  for (let i = 0; i < pixels; i++) {
    const [r8, g8, b8, a8] = encodeRgbToRgbm(
      linearRgb[i * 3] ?? 0,
      linearRgb[i * 3 + 1] ?? 0,
      linearRgb[i * 3 + 2] ?? 0,
      maxRange,
    );
    out[i * 4] = r8;
    out[i * 4 + 1] = g8;
    out[i * 4 + 2] = b8;
    out[i * 4 + 3] = a8;
  }
  return out;
}

function nearestWrapTier(dim: number): number {
  for (const tier of WRAP_PAGE_TIERS) {
    if (dim <= tier) return tier;
  }
  return 2048;
}

function resampleLinearRgb(
  src: Float32Array,
  sw: number,
  sh: number,
  dw: number,
  dh: number,
): Float32Array {
  if (sw === dw && sh === dh) return src;
  const dst = new Float32Array(dw * dh * 3);
  for (let y = 0; y < dh; y++) {
    const sy = ((y + 0.5) / dh) * sh - 0.5;
    const y0 = Math.max(0, Math.min(sh - 1, Math.floor(sy)));
    const y1 = Math.max(0, Math.min(sh - 1, y0 + 1));
    const fy = Math.max(0, Math.min(1, sy - y0));
    for (let x = 0; x < dw; x++) {
      const sx = ((x + 0.5) / dw) * sw - 0.5;
      const x0 = Math.max(0, Math.min(sw - 1, Math.floor(sx)));
      const x1 = Math.max(0, Math.min(sw - 1, x0 + 1));
      const fx = Math.max(0, Math.min(1, sx - x0));
      const i00 = (y0 * sw + x0) * 3;
      const i10 = (y0 * sw + x1) * 3;
      const i01 = (y1 * sw + x0) * 3;
      const i11 = (y1 * sw + x1) * 3;
      const o = (y * dw + x) * 3;
      for (let c = 0; c < 3; c++) {
        const top = (src[i00 + c] ?? 0) * (1 - fx) + (src[i10 + c] ?? 0) * fx;
        const bot = (src[i01 + c] ?? 0) * (1 - fx) + (src[i11 + c] ?? 0) * fx;
        dst[o + c] = top * (1 - fy) + bot * fy;
      }
    }
  }
  return dst;
}

/**
 * Converts a linear RGB irradiance atlas into a full-mip linear `rgba8unorm` RGBM `BakedTexture`
 * fitted to an existing `TexturePages` wrap size tier (`256 | 512 | 1024 | 2048`).
 */
export function buildRgbmBakedTexture(
  linearRgb: Float32Array,
  width: number,
  height: number,
  maxRange: number = LIGHTMAP_RGBM_MAX,
): BakedTexture {
  const tier = nearestWrapTier(Math.max(width, height));
  let curLinear = resampleLinearRgb(linearRgb, width, height, tier, tier);
  let curSize = tier;
  const levels: Uint8Array[] = [];
  while (curSize >= 1) {
    levels.push(encodeLinearAtlasToRgbm(curLinear, curSize, curSize, maxRange));
    if (curSize === 1) break;
    const nextSize = curSize >>> 1;
    const nextLinear = new Float32Array(nextSize * nextSize * 3);
    for (let y = 0; y < nextSize; y++) {
      for (let x = 0; x < nextSize; x++) {
        const o = (y * nextSize + x) * 3;
        const a = (y * 2 * curSize + x * 2) * 3;
        const b = a + 3;
        const c = ((y * 2 + 1) * curSize + x * 2) * 3;
        const d = c + 3;
        for (let k = 0; k < 3; k++) {
          nextLinear[o + k] =
            0.25 *
            ((curLinear[a + k] ?? 0) +
              (curLinear[b + k] ?? 0) +
              (curLinear[c + k] ?? 0) +
              (curLinear[d + k] ?? 0));
        }
      }
    }
    curLinear = nextLinear;
    curSize = nextSize;
  }
  return {
    colorSpace: "linear",
    usage: "wrap",
    sampler: "linear-clamp",
    sourceSize: [tier, tier],
    pixelsPerUnit: 1,
    anchor: [0.5, 0.5],
    width: tier,
    height: tier,
    levels,
  };
}

/**
 * Deterministic 6-axis box-projection UV1 generator for static meshes lacking authored `uv1`.
 * Places each vertex into one of 6 padded cells (`3x2` grid) according to its dominant normal axis.
 */
export function generateBoxChartUv1(
  positions: ArrayLike<number>,
  normals: ArrayLike<number>,
  indices: ArrayLike<number>,
  gutter = 0.03,
): Float32Array {
  const vertCount = Math.floor(positions.length / 3);
  const uv1 = new Float32Array(vertCount * 2);
  if (vertCount === 0) return uv1;

  let minX = Number.POSITIVE_INFINITY;
  let minY = Number.POSITIVE_INFINITY;
  let minZ = Number.POSITIVE_INFINITY;
  let maxX = Number.NEGATIVE_INFINITY;
  let maxY = Number.NEGATIVE_INFINITY;
  let maxZ = Number.NEGATIVE_INFINITY;
  for (let i = 0; i < vertCount; i++) {
    const x = positions[i * 3] ?? 0;
    const y = positions[i * 3 + 1] ?? 0;
    const z = positions[i * 3 + 2] ?? 0;
    if (x < minX) minX = x;
    if (y < minY) minY = y;
    if (z < minZ) minZ = z;
    if (x > maxX) maxX = x;
    if (y > maxY) maxY = y;
    if (z > maxZ) maxZ = z;
  }
  const spanX = Math.max(maxX - minX, 1e-5);
  const spanY = Math.max(maxY - minY, 1e-5);
  const spanZ = Math.max(maxZ - minZ, 1e-5);
  const normalStride = normals.length >= vertCount * 7 ? 7 : 3;

  const cellW = 1 / 3;
  const cellH = 1 / 2;
  const padU = Math.max(0, Math.min(0.25, gutter)) * cellW;
  const padV = Math.max(0, Math.min(0.25, gutter)) * cellH;
  const su = cellW - 2 * padU;
  const sv = cellH - 2 * padV;

  const assigned = new Uint8Array(vertCount);
  const projectVertex = (vi: number, nx: number, ny: number, nz: number): void => {
    const x = positions[vi * 3] ?? 0;
    const y = positions[vi * 3 + 1] ?? 0;
    const z = positions[vi * 3 + 2] ?? 0;
    const ax = Math.abs(nx);
    const ay = Math.abs(ny);
    const az = Math.abs(nz);
    let cell = 0;
    let lu = 0;
    let lv = 0;
    if (ax >= ay && ax >= az) {
      cell = nx >= 0 ? 0 : 1;
      lu = (z - minZ) / spanZ;
      lv = (y - minY) / spanY;
    } else if (ay >= az) {
      cell = ny >= 0 ? 2 : 3;
      lu = (x - minX) / spanX;
      lv = (z - minZ) / spanZ;
    } else {
      cell = nz >= 0 ? 4 : 5;
      lu = (x - minX) / spanX;
      lv = (y - minY) / spanY;
    }
    const col = cell % 3;
    const row = Math.floor(cell / 3);
    uv1[vi * 2] = col * cellW + padU + Math.max(0, Math.min(1, lu)) * su;
    uv1[vi * 2 + 1] = row * cellH + padV + Math.max(0, Math.min(1, lv)) * sv;
    assigned[vi] = 1;
  };

  for (let i = 0; i + 2 < indices.length; i += 3) {
    const i0 = indices[i] as number;
    const i1 = indices[i + 1] as number;
    const i2 = indices[i + 2] as number;
    const x0 = positions[i0 * 3] ?? 0;
    const y0 = positions[i0 * 3 + 1] ?? 0;
    const z0 = positions[i0 * 3 + 2] ?? 0;
    const e1x = (positions[i1 * 3] ?? 0) - x0;
    const e1y = (positions[i1 * 3 + 1] ?? 0) - y0;
    const e1z = (positions[i1 * 3 + 2] ?? 0) - z0;
    const e2x = (positions[i2 * 3] ?? 0) - x0;
    const e2y = (positions[i2 * 3 + 1] ?? 0) - y0;
    const e2z = (positions[i2 * 3 + 2] ?? 0) - z0;
    const fnx = e1y * e2z - e1z * e2y;
    const fny = e1z * e2x - e1x * e2z;
    const fnz = e1x * e2y - e1y * e2x;
    for (const vi of [i0, i1, i2]) {
      if (vi < vertCount && assigned[vi] === 0) {
        projectVertex(vi, fnx, fny, fnz);
      }
    }
  }
  for (let i = 0; i < vertCount; i++) {
    if (assigned[i] === 0) {
      projectVertex(
        i,
        normals[i * normalStride] ?? 0,
        normals[i * normalStride + 1] ?? 1,
        normals[i * normalStride + 2] ?? 0,
      );
    }
  }
  return uv1;
}
