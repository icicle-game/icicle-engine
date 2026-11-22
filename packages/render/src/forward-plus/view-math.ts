// Matrices are column-major 4x4 like a WGSL `mat4x4f`, except where a name says row-major 3x4.

type Vec3 = readonly [number, number, number];

const at = (m: readonly number[], i: number): number => m[i] as number;

/** `a * b`. */
export function multiply(a: readonly number[], b: readonly number[]): number[] {
  const m: number[] = [];
  for (let c = 0; c < 4; c++) {
    for (let r = 0; r < 4; r++) {
      let sum = 0;
      for (let k = 0; k < 4; k++) sum += at(a, 4 * k + r) * at(b, 4 * c + k);
      m.push(sum);
    }
  }
  return m;
}

/** The 4x4 of a row-major 3x4 affine matrix. */
export function fromAffine(m: readonly number[]): number[] {
  return [0, 1, 2, 3].flatMap((c) => [at(m, c), at(m, 4 + c), at(m, 8 + c), c === 3 ? 1 : 0]);
}

/** The inverse, by cofactors; the matrix must be invertible. */
export function invert(m: readonly number[]): number[] {
  const [a00, a01, a02, a03, a10, a11, a12, a13, a20, a21, a22, a23, a30, a31, a32, a33] =
    m as unknown as number[] as [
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
      number,
      number,
      number,
      number,
      number,
    ];
  const b00 = a00 * a11 - a01 * a10;
  const b01 = a00 * a12 - a02 * a10;
  const b02 = a00 * a13 - a03 * a10;
  const b03 = a01 * a12 - a02 * a11;
  const b04 = a01 * a13 - a03 * a11;
  const b05 = a02 * a13 - a03 * a12;
  const b06 = a20 * a31 - a21 * a30;
  const b07 = a20 * a32 - a22 * a30;
  const b08 = a20 * a33 - a23 * a30;
  const b09 = a21 * a32 - a22 * a31;
  const b10 = a21 * a33 - a23 * a31;
  const b11 = a22 * a33 - a23 * a32;
  const d = 1 / (b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06);
  return [
    (a11 * b11 - a12 * b10 + a13 * b09) * d,
    (a02 * b10 - a01 * b11 - a03 * b09) * d,
    (a31 * b05 - a32 * b04 + a33 * b03) * d,
    (a22 * b04 - a21 * b05 - a23 * b03) * d,
    (a12 * b08 - a10 * b11 - a13 * b07) * d,
    (a00 * b11 - a02 * b08 + a03 * b07) * d,
    (a32 * b02 - a30 * b05 - a33 * b01) * d,
    (a20 * b05 - a22 * b02 + a23 * b01) * d,
    (a10 * b10 - a11 * b08 + a13 * b06) * d,
    (a01 * b08 - a00 * b10 - a03 * b06) * d,
    (a30 * b04 - a31 * b02 + a33 * b00) * d,
    (a21 * b02 - a20 * b04 - a23 * b00) * d,
    (a11 * b07 - a10 * b09 - a12 * b06) * d,
    (a00 * b09 - a01 * b07 + a02 * b06) * d,
    (a31 * b01 - a30 * b03 - a32 * b00) * d,
    (a20 * b03 - a21 * b01 + a22 * b00) * d,
  ];
}

/** `m * (x, y, z, 1)`, divided by w. */
export function project(m: readonly number[], [x, y, z]: Vec3): [number, number, number] {
  const row = (r: number) => at(m, r) * x + at(m, 4 + r) * y + at(m, 8 + r) * z + at(m, 12 + r);
  const w = row(3);
  return [row(0) / w, row(1) / w, row(2) / w];
}

/**
 * The six planes `(normal, d)` bounding clip space -w ≤ x, y ≤ w and 0 ≤ z ≤ w, normals inward,
 * so a sphere is outside when `dot(normal, center) + d < -radius` for one of them.
 */
export function frustumPlanes(clipFromWorld: readonly number[]): number[] {
  const row = (r: number) => [0, 1, 2, 3].map((c) => at(clipFromWorld, 4 * c + r));
  const [x, y, z, w] = [row(0), row(1), row(2), row(3)] as [number[], number[], number[], number[]];
  const planes = [
    w.map((v, i) => v + at(x, i)),
    w.map((v, i) => v - at(x, i)),
    w.map((v, i) => v + at(y, i)),
    w.map((v, i) => v - at(y, i)),
    z,
    w.map((v, i) => v - at(z, i)),
  ];
  return planes.flatMap((p) => {
    const length = Math.hypot(at(p, 0), at(p, 1), at(p, 2));
    return p.map((v) => v / length);
  });
}

const sub = (a: Vec3, b: Vec3): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const dot = (a: Vec3, b: Vec3): number => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a: Vec3, b: Vec3): Vec3 => [
  a[1] * b[2] - a[2] * b[1],
  a[2] * b[0] - a[0] * b[2],
  a[0] * b[1] - a[1] * b[0],
];
const normalize = (a: Vec3): Vec3 => {
  const l = Math.hypot(...a);
  return [a[0] / l, a[1] / l, a[2] / l];
};

/** A shadow cascade's orthographic clip-from-world matrix and the size of one shadow map texel. */
export interface Cascade {
  readonly clipFromWorld: number[];
  /** Meters one texel covers. */
  readonly texel: number;
  /** Depth units per meter along the light. */
  readonly depthPerMeter: number;
}

/**
 * Fits an orthographic, reverse-Z cascade around the bounding sphere of the camera frustum up to
 * `distance` meters, looking along the light; depth 1 lies `casters` meters beyond the sphere
 * toward the light, so casters outside the frustum still cast.
 */
export function fitCascade(
  clipFromWorld: readonly number[],
  toLight: Vec3,
  { distance, casters, size }: { distance: number; casters: number; size: number },
): Cascade {
  const worldFromClip = invert(clipFromWorld);
  const corners: Vec3[] = [];
  for (const [x, y] of [
    [-1, -1],
    [1, -1],
    [-1, 1],
    [1, 1],
  ] as const) {
    const near = project(worldFromClip, [x, y, 1]);
    const far = project(worldFromClip, [x, y, 0]);
    const ray = sub(far, near);
    const t = Math.min(1, distance / Math.hypot(...ray));
    corners.push(near, [near[0] + ray[0] * t, near[1] + ray[1] * t, near[2] + ray[2] * t]);
  }
  const center = [0, 1, 2].map(
    (i) => corners.reduce((s, c) => s + (c[i] as number), 0) / 8,
  ) as unknown as Vec3;
  const r = Math.max(...corners.map((c) => Math.hypot(...sub(c, center))));
  const z = normalize(toLight);
  const x = normalize(cross(Math.abs(z[1]) > 0.99 ? [1, 0, 0] : [0, 1, 0], z));
  const y = cross(z, x);
  const depth = 2 * r + casters;
  return {
    clipFromWorld: [
      x[0] / r,
      y[0] / r,
      z[0] / depth,
      0,
      x[1] / r,
      y[1] / r,
      z[1] / depth,
      0,
      x[2] / r,
      y[2] / r,
      z[2] / depth,
      0,
      -dot(x, center) / r,
      -dot(y, center) / r,
      (r - dot(z, center)) / depth,
      1,
    ],
    texel: (2 * r) / size,
    depthPerMeter: 1 / depth,
  };
}
