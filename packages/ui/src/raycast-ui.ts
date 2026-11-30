import type { Optional } from "@icicle-engine/core";

/** Intersection of a world-space 3D ray with a world-space UI quad panel. */
export interface UiRayHit {
  /** Parametric ray distance `t >= 0` along `rayDir`. */
  readonly distance: number;
  readonly worldPoint: readonly [number, number, number];
  /** Local-space `(x, y)` on the panel plane `z = 0`. */
  readonly localPoint: readonly [number, number];
  /** Top-left normalized UV in `[0, 1] x [0, 1]`. */
  readonly uv: readonly [number, number];
  /** Pixel coordinates `(u * textureWidth, v * textureHeight)`. */
  readonly pixel: readonly [number, number];
}

/** The inverse of a row-major 3x4 affine matrix's linear part, row-major 3x3; none for a flat one. */
export function invertLinear(m: readonly number[]): Optional<readonly number[]> {
  const [m0, m1, m2, , m4, m5, m6, , m8, m9, m10] = m as unknown as readonly [
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
  ];
  const c00 = m5 * m10 - m6 * m9;
  const c01 = m2 * m9 - m1 * m10;
  const c02 = m1 * m6 - m2 * m5;
  const det = m0 * c00 + m4 * c01 + m8 * c02;
  if (Math.abs(det) < 1e-12) return undefined;
  return [
    c00,
    c01,
    c02,
    m6 * m8 - m4 * m10,
    m0 * m10 - m2 * m8,
    m2 * m4 - m0 * m6,
    m4 * m9 - m5 * m8,
    m1 * m8 - m0 * m9,
    m0 * m5 - m1 * m4,
  ].map((c) => c / det);
}

/** A row-major 3x3 matrix times a vector. */
export function applyLinear(
  m: readonly number[],
  [x, y, z]: readonly [number, number, number],
): [number, number, number] {
  const row = (r: number) =>
    (m[r] as number) * x + (m[r + 1] as number) * y + (m[r + 2] as number) * z;
  return [row(0), row(3), row(6)];
}

/**
 * Intersects a world-space ray `(rayOrigin + t * rayDir)` against a 3D UI quad lying on the local
 * `z = 0` plane (`[-panelWidth/2, panelWidth/2] x [-panelHeight/2, panelHeight/2]`) transformed by
 * a row-major 3x4 affine `GlobalTransform.matrix`.
 */
export function raycastUiQuad(
  rayOrigin: readonly [number, number, number],
  rayDir: readonly [number, number, number],
  panelTransform: readonly number[],
  panelWidth: number,
  panelHeight: number,
  textureWidth = 1,
  textureHeight = 1,
  doubleSided = false,
): Optional<UiRayHit> {
  const inverse = invertLinear(panelTransform);
  if (!inverse) return undefined;
  const [localOx, localOy, localOz] = applyLinear(inverse, [
    rayOrigin[0] - (panelTransform[3] as number),
    rayOrigin[1] - (panelTransform[7] as number),
    rayOrigin[2] - (panelTransform[11] as number),
  ]);
  const [dx, dy, dz] = rayDir;
  const [localDx, localDy, localDz] = applyLinear(inverse, rayDir);

  if (Math.abs(localDz) < 1e-9) return undefined;
  // Front face normal is +Z, so a front-facing ray moves along -Z (localDz < 0).
  if (!doubleSided && localDz >= 0) return undefined;

  const t = -localOz / localDz;
  if (t < 0) return undefined;

  const lx = localOx + t * localDx;
  const ly = localOy + t * localDy;
  const halfW = panelWidth * 0.5;
  const halfH = panelHeight * 0.5;
  if (lx < -halfW || lx > halfW || ly < -halfH || ly > halfH) return undefined;

  const u = lx / panelWidth + 0.5;
  const v = 0.5 - ly / panelHeight;
  return {
    distance: t,
    worldPoint: [rayOrigin[0] + t * dx, rayOrigin[1] + t * dy, rayOrigin[2] + t * dz],
    localPoint: [lx, ly],
    uv: [u, v],
    pixel: [u * textureWidth, v * textureHeight],
  };
}
