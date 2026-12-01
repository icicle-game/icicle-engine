/**
 * Writes the crowd's models: `models/character.glb` (a low-poly figure of five Sections, skinned to
 * 60 Joints, with the Animation Clips Walk, Run and Dance) and `models/plaza.glb` (the paving, the
 * houses around it, a tree in a planter and a lamp). Every byte comes from this script, so the files
 * are ours to redistribute.
 *
 * Run from anywhere: `node examples/crowd/scripts/generate-assets.ts`. It prints how fast the Walk
 * and Run Clips travel, the speeds the game matches them to.
 */
import { writeFile } from "node:fs/promises";
import {
  type Accessor,
  Document,
  type Material,
  type Node,
  type Primitive,
  WebIO,
} from "@gltf-transform/core";

type Vec3 = readonly [number, number, number];
type Quat = readonly [number, number, number, number];

const models = new URL("../assets/models/", import.meta.url);

const add = (a: Vec3, b: Vec3): Vec3 => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const sub = (a: Vec3, b: Vec3): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const scale = (a: Vec3, k: number): Vec3 => [a[0] * k, a[1] * k, a[2] * k];
const dot = (a: Vec3, b: Vec3): number => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a: Vec3, b: Vec3): Vec3 => [
  a[1] * b[2] - a[2] * b[1],
  a[2] * b[0] - a[0] * b[2],
  a[0] * b[1] - a[1] * b[0],
];
const unit = (a: Vec3): Vec3 => scale(a, 1 / Math.hypot(...a));
const clamp = (x: number) => Math.min(Math.max(x, 0), 1);

/** A turn of `degrees` about `axis`. */
function turn(axis: Vec3, degrees: number): Quat {
  const half = (degrees * Math.PI) / 360;
  const [x, y, z] = scale(unit(axis), Math.sin(half));
  return [x, y, z, Math.cos(half)];
}
const front: Vec3 = [0, 0, 1];
const rx = (d: number) => turn([1, 0, 0], d);
const ry = (d: number) => turn([0, 1, 0], d);
const rz = (d: number) => turn(front, d);

/** The turns of `qs` one after another, the last applied first. */
const mul = (...qs: Quat[]): Quat =>
  qs.reduce(([ax, ay, az, aw], [bx, by, bz, bw]) => [
    aw * bx + ax * bw + ay * bz - az * by,
    aw * by - ax * bz + ay * bw + az * bx,
    aw * bz + ax * by - ay * bx + az * bw,
    aw * bw - ax * bx - ay * by - az * bz,
  ]);

function rotate(q: Quat, v: Vec3): Vec3 {
  const u: Vec3 = [q[0], q[1], q[2]];
  const t = scale(cross(u, v), 2);
  return add(add(v, scale(t, q[3])), cross(u, t));
}

/** A repeatable stream of numbers in [0, 1). */
function randoms(seed: number): () => number {
  let s = seed;
  return () => {
    s = (s + 0x6d2b79f5) >>> 0;
    let t = s;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
  };
}

/** An sRGB color `#rrggbb` as linear RGB. */
function linear(hex: string): Vec3 {
  const channel = (i: number) => {
    const c = Number.parseInt(hex.slice(i, i + 2), 16) / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  return [channel(1), channel(3), channel(5)];
}

/** What a vertex follows: up to 4 Joints by name and how much of each. */
type Weights = Readonly<Record<string, number>>;

interface Ring {
  readonly at: Vec3;
  readonly u: Vec3;
  readonly v: Vec3;
  readonly color: Vec3;
}

/** Triangles being gathered into one Section. */
class Shape {
  readonly positions: Vec3[] = [];
  readonly colors: Vec3[] = [];
  readonly weights: Weights[] = [];
  readonly triangles: (readonly [number, number, number])[] = [];

  vertex(at: Vec3, color: Vec3, weights: Weights = {}): number {
    this.colors.push(color);
    this.weights.push(weights);
    return this.positions.push(at) - 1;
  }

  /** A flat polygon with corners of its own, counter-clockwise seen from outside. */
  face(corners: readonly Vec3[], color: Vec3): void {
    const first = this.positions.length;
    for (const c of corners) this.vertex(c, color);
    for (let i = 2; i < corners.length; i++) this.triangles.push([first, first + i - 1, first + i]);
  }

  /** A box from `min` to `max`, moved by `place`, without the two faces against the ground and a wall. */
  box(min: Vec3, max: Vec3, color: Vec3, place: (v: Vec3) => Vec3): void {
    const at = (x: 0 | 1, y: 0 | 1, z: 0 | 1): Vec3 =>
      place([(x ? max : min)[0], (y ? max : min)[1], (z ? max : min)[2]]);
    this.face([at(1, 0, 1), at(1, 0, 0), at(1, 1, 0), at(1, 1, 1)], color);
    this.face([at(0, 0, 0), at(0, 0, 1), at(0, 1, 1), at(0, 1, 0)], color);
    this.face([at(0, 1, 1), at(1, 1, 1), at(1, 1, 0), at(0, 1, 0)], color);
    this.face([at(0, 0, 1), at(1, 0, 1), at(1, 1, 1), at(0, 1, 1)], color);
  }

  /**
   * A skin over `rings`, each an ellipse of half-axes `u` and `v` about `at`, closed at both ends.
   * u × v points along the rings.
   */
  loft(rings: readonly Ring[], segments: number, weigh: (at: Vec3) => Weights = () => ({})): void {
    const rows = rings.map(({ at, u, v, color }) =>
      Array.from({ length: segments }, (_, s) => {
        const a = (s / segments) * TAU;
        const p = add(at, add(scale(u, Math.cos(a)), scale(v, Math.sin(a))));
        return this.vertex(p, color, weigh(p));
      }),
    );
    const cap = (row: readonly number[], { at, color }: Ring, start: boolean) => {
      const tip = this.vertex(at, color, weigh(at));
      for (const [s, a] of row.entries()) {
        const b = row[(s + 1) % segments] as number;
        this.triangles.push(start ? [tip, b, a] : [tip, a, b]);
      }
    };
    for (const [r, below] of rows.entries()) {
      if (r === 0) cap(below, rings[r] as Ring, true);
      const above = rows[r + 1];
      if (!above) {
        cap(below, rings[r] as Ring, false);
        continue;
      }
      for (const [s, a] of below.entries()) {
        const t = (s + 1) % segments;
        const [b, c, d] = [below[t] as number, above[s] as number, above[t] as number];
        this.triangles.push([a, b, d], [a, d, c]);
      }
    }
  }

  /** An ellipsoid of half-axes `radii`. */
  ball(at: Vec3, radii: Vec3, rings: number, segments: number, color: Vec3, weights: Weights = {}) {
    this.loft(
      Array.from({ length: rings - 1 }, (_, i): Ring => {
        const a = ((i + 1) / rings - 0.5) * Math.PI;
        const [c, s] = [Math.cos(a), Math.sin(a)];
        return {
          at: add(at, [0, radii[1] * s, 0]),
          u: [0, 0, radii[2] * c],
          v: [radii[0] * c, 0, 0],
          color,
        };
      }),
      segments,
      () => weights,
    );
  }

  /** Each vertex's normal, the mean of its triangles' by area. */
  normals(): number[] {
    const sum = this.positions.map((): Vec3 => [0, 0, 0]);
    for (const t of this.triangles) {
      const [a, b, c] = t.map((i) => this.positions[i] as Vec3) as [Vec3, Vec3, Vec3];
      const n = cross(sub(b, a), sub(c, a));
      for (const i of t) sum[i] = add(sum[i] as Vec3, n);
    }
    return sum.flatMap((n) => unit(Math.hypot(...n) > 0 ? n : [0, 1, 0]));
  }
}

/** A whole turn. */
const TAU = 2 * Math.PI;

type Typed = Float32Array | Uint16Array | Uint8Array;
const accessor = (doc: Document, type: "SCALAR" | "VEC3" | "VEC4" | "MAT4", array: Typed) =>
  doc
    .createAccessor()
    .setType(type)
    .setArray(array as Float32Array<ArrayBuffer>)
    .setBuffer(doc.getRoot().listBuffers()[0] ?? null);

function section(doc: Document, shape: Shape, material: Material): Primitive {
  const p = doc
    .createPrimitive()
    .setAttribute("POSITION", accessor(doc, "VEC3", new Float32Array(shape.positions.flat())))
    .setAttribute("NORMAL", accessor(doc, "VEC3", new Float32Array(shape.normals())))
    .setIndices(accessor(doc, "SCALAR", new Uint16Array(shape.triangles.flat())))
    .setMaterial(material);
  if (shape.colors.some((c) => c.some((x) => x !== 1))) {
    const bytes = shape.colors.flatMap((c) => [...c.map((x) => Math.round(clamp(x) * 255)), 255]);
    p.setAttribute("COLOR_0", accessor(doc, "VEC4", new Uint8Array(bytes)).setNormalized(true));
  }
  return p;
}

// The character.

/** Each Joint's parent and where it is in the bind pose, every one turned as the model is. */
const joints = new Map<string, { parent: string; at: Vec3 }>();
const joint = (name: string, parent: string, at: Vec3) => void joints.set(name, { parent, at });
const at = (name: string): Vec3 => joints.get(name)?.at ?? [0, 0, 0];

const sides = [
  ["L", 1],
  ["R", -1],
] as const;
const fingers = ["Thumb", "Index", "Middle", "Ring", "Little"] as const;
/** Along the arm of side `s` in the bind pose, 45° down. */
const armward = (s: number): Vec3 => [Math.SQRT1_2 * s, -Math.SQRT1_2, 0];

joint("Hips", "", [0, 0.94, 0]);
joint("Spine", "Hips", [0, 1.04, 0]);
joint("Waist", "Spine", [0, 1.15, 0]);
joint("Chest", "Waist", [0, 1.27, -0.01]);
joint("Neck", "Chest", [0, 1.43, -0.01]);
joint("Head", "Neck", [0, 1.5, 0]);
joint("Hair1", "Head", [0, 1.71, -0.125]);
joint("Hair2", "Hair1", [0, 1.62, -0.17]);
for (const [side, s] of sides) {
  const d = armward(s);
  const along = (from: Vec3, k: number, z = 0): Vec3 => add(add(from, scale(d, k)), [0, 0, z]);
  const shoulder: Vec3 = [0.165 * s, 1.365, -0.01];
  const wrist = along(shoulder, 0.5);
  joint(`Clavicle${side}`, "Chest", [0.04 * s, 1.38, 0]);
  joint(`UpperArm${side}`, `Clavicle${side}`, shoulder);
  joint(`UpperTwist${side}`, `UpperArm${side}`, along(shoulder, 0.13));
  joint(`Forearm${side}`, `UpperArm${side}`, along(shoulder, 0.26));
  joint(`ForeTwist${side}`, `Forearm${side}`, along(shoulder, 0.38));
  joint(`Hand${side}`, `Forearm${side}`, wrist);
  for (const [f, finger] of fingers.entries()) {
    const thumb = f === 0;
    const base = thumb ? along(wrist, 0.025, 0.03) : along(wrist, 0.085, 0.063 - 0.024 * f);
    const step = thumb ? unit(add(d, [0, 0, 0.7])) : d;
    const length = [0.026, 0.026, 0.029, 0.027, 0.021][f] as number;
    for (let k = 0; k < 3; k++) {
      const parent = k === 0 ? `Hand${side}` : `${finger}${k}${side}`;
      joint(`${finger}${k + 1}${side}`, parent, add(base, scale(step, k * length)));
    }
  }
  joint(`Hem${side}`, "Hips", [0.08 * s, 0.95, 0]);
  joint(`Thigh${side}`, "Hips", [0.088 * s, 0.9, 0]);
  joint(`Shin${side}`, `Thigh${side}`, [0.092 * s, 0.5, 0.012]);
  joint(`Foot${side}`, `Shin${side}`, [0.095 * s, 0.09, -0.02]);
  joint(`Toe${side}`, `Foot${side}`, [0.1 * s, 0.03, 0.1]);
}

/** Weights along a chain: `stops` are Joints and where each takes over, over `blend` to each side. */
function chain(x: number, blend: number, ...stops: (readonly [string, number])[]): Weights {
  let i = 0;
  while (x > (stops[i + 1]?.[1] ?? Infinity)) i++;
  const [name, from] = stops[i] as readonly [string, number];
  const [next, before] = [stops[i + 1], stops[i - 1]];
  if (next && next[1] - x < blend) {
    const w = 0.5 * (1 - (next[1] - x) / blend);
    return { [name]: 1 - w, [next[0]]: w };
  }
  if (before && x - from < blend) {
    const w = 0.5 * (1 - (x - from) / blend);
    return { [name]: 1 - w, [before[0]]: w };
  }
  return { [name]: 1 };
}

const white: Vec3 = [1, 1, 1];
const grey = (k: number): Vec3 => [k, k, k];
/** A level ring about (x, y, z). */
const level = (y: number, w: number, d: number, z = 0, color = white, x = 0): Ring => ({
  at: [x, y, z],
  u: [0, 0, d],
  v: [w, 0, 0],
  color,
});

type Parts = Readonly<Record<"Skin" | "Top" | "Bottom" | "Hair" | "Dark", Shape>>;

function trunk({ Top }: Parts): void {
  // A tunic that flares over the hips, its hem, belt and collar of a darker cloth.
  Top.loft(
    [
      level(0.79, 0.16, 0.14, 0, grey(0.35)),
      level(0.8, 0.208, 0.186, 0, grey(0.35)),
      level(0.83, 0.204, 0.18, 0, grey(0.35)),
      level(0.835, 0.203, 0.179),
      level(0.93, 0.18, 0.148),
      level(0.995, 0.14, 0.108),
      level(1.0, 0.143, 0.111, 0, grey(0.22)),
      level(1.035, 0.14, 0.108, 0, grey(0.22)),
      level(1.04, 0.138, 0.106),
      level(1.16, 0.152, 0.112),
      level(1.28, 0.178, 0.118, -0.005),
      level(1.36, 0.168, 0.102, -0.01),
      level(1.41, 0.11, 0.08, -0.01),
      level(1.415, 0.085, 0.075, -0.008, grey(0.35)),
      level(1.45, 0.068, 0.066, -0.005, grey(0.35)),
    ],
    14,
    (p) => {
      if (p[1] > 0.95) {
        return chain(
          p[1],
          0.06,
          ["Hips", 0],
          ["Spine", 1.04],
          ["Waist", 1.15],
          ["Chest", 1.27],
          ["Neck", 1.43],
        );
      }
      const hem = clamp((0.95 - p[1]) / 0.14) * 0.8;
      const left = clamp(0.5 + p[0] / 0.12);
      return { Hips: 1 - hem, HemL: hem * left, HemR: hem * (1 - left) };
    },
  );
}

function head({ Skin, Hair, Dark }: Parts): void {
  Skin.loft(
    [level(1.4, 0.05, 0.05, -0.01), level(1.47, 0.047, 0.05, -0.008), level(1.53, 0.05, 0.055)],
    10,
    (p) => chain(p[1], 0.03, ["Chest", 0], ["Neck", 1.42], ["Head", 1.5]),
  );
  const all = { Head: 1 };
  // A broad brow over a small chin.
  Skin.loft(
    [
      level(1.508, 0.035, 0.04, 0.028),
      level(1.525, 0.062, 0.068, 0.024),
      level(1.57, 0.09, 0.098, 0.012),
      level(1.63, 0.106, 0.117, 0.002),
      level(1.69, 0.11, 0.122, -0.002),
      level(1.75, 0.1, 0.11, -0.006),
      level(1.795, 0.07, 0.077, -0.008),
      level(1.815, 0.03, 0.034, -0.008),
    ],
    14,
    () => all,
  );
  Skin.ball([0, 1.615, 0.122], [0.013, 0.02, 0.016], 4, 6, [1, 0.86, 0.8], all);
  for (const [, s] of sides) {
    Skin.ball([0.108 * s, 1.625, 0], [0.014, 0.03, 0.022], 4, 6, [1, 0.88, 0.84], all);
    Dark.ball([0.04 * s, 1.65, 0.104], [0.012, 0.017, 0.01], 5, 8, grey(0.02), all);
    Dark.ball([0.043 * s, 1.656, 0.112], [0.004, 0.005, 0.003], 4, 5, white, all);
    Hair.ball([0.042 * s, 1.687, 0.11], [0.022, 0.006, 0.01], 4, 6, grey(0.7), all);
  }
  Dark.ball([0, 1.573, 0.107], [0.022, 0.005, 0.006], 4, 6, [0.4, 0.1, 0.09], all);

  // A cap set back from the brow, a fringe, and a tail that follows its own Joints.
  Hair.loft(
    [
      level(1.56, 0.07, 0.05, -0.075),
      level(1.61, 0.112, 0.092, -0.045),
      level(1.67, 0.122, 0.112, -0.03),
      level(1.72, 0.12, 0.126, -0.01),
      level(1.77, 0.104, 0.118, -0.004),
      level(1.815, 0.072, 0.084, -0.006),
      level(1.838, 0.03, 0.036, -0.008),
    ],
    14,
    () => all,
  );
  Hair.ball([0.035, 1.745, 0.085], [0.075, 0.034, 0.045], 5, 8, grey(0.92), all);
  const tail: [y: number, z: number, r: number][] = [
    [1.725, -0.1, 0.02],
    [1.725, -0.135, 0.036],
    [1.67, -0.165, 0.042],
    [1.6, -0.18, 0.036],
    [1.53, -0.178, 0.022],
    [1.49, -0.172, 0.006],
  ];
  Hair.loft(
    tail.map(([y, z, r], i): Ring => {
      const [y1, z1] = tail[i + 1] ?? [y - 1, z];
      const along = unit([0, y1 - y, z1 - z]);
      return {
        at: [0, y, z],
        u: [r, 0, 0],
        v: scale(cross(along, [1, 0, 0]), r),
        color: grey(0.85),
      };
    }),
    8,
    (p) => chain(-p[1], 0.05, ["Hair1", -2], ["Hair2", -1.62]),
  );
}

function armParts({ Top, Skin }: Parts, [side, s]: (typeof sides)[number]): void {
  const d = armward(s);
  const shoulder = at(`UpperArm${side}`);
  const reach = (p: Vec3) => dot(sub(p, shoulder), d);
  const over = cross(front, d);
  /** A ring across the arm, `k` along it, `w` wide front to back and `h` thick. */
  const across = (k: number, w: number, h: number, color = white): Ring => ({
    at: add(shoulder, scale(d, k)),
    u: scale(over, -h),
    v: scale(front, w),
    color,
  });
  const weigh = (p: Vec3): Weights =>
    chain(
      reach(p),
      0.045,
      [`Clavicle${side}`, -1],
      [`UpperArm${side}`, -0.02],
      [`UpperTwist${side}`, 0.13],
      [`Forearm${side}`, 0.26],
      [`ForeTwist${side}`, 0.38],
      [`Hand${side}`, 0.5],
    );
  Top.loft(
    [
      across(-0.06, 0.05, 0.05),
      across(-0.02, 0.068, 0.07),
      across(0.06, 0.06, 0.06),
      across(0.15, 0.054, 0.054),
      across(0.225, 0.054, 0.054),
      across(0.23, 0.056, 0.056, grey(0.35)),
      across(0.26, 0.056, 0.056, grey(0.35)),
      across(0.262, 0.045, 0.045, grey(0.3)),
    ],
    10,
    weigh,
  );
  Skin.loft(
    [
      across(0.2, 0.034, 0.034),
      across(0.27, 0.039, 0.039),
      across(0.34, 0.038, 0.037),
      across(0.45, 0.028, 0.027),
      across(0.5, 0.027, 0.023),
      across(0.54, 0.042, 0.022),
      across(0.59, 0.045, 0.02),
      across(0.6, 0.038, 0.012),
    ],
    10,
    (p) => (reach(p) > 0.53 ? { [`Hand${side}`]: 1 } : weigh(p)),
  );
  for (const [f, finger] of fingers.entries()) {
    const [a, b, c] = [1, 2, 3].map((k) => at(`${finger}${k}${side}`)) as [Vec3, Vec3, Vec3];
    const along = unit(sub(b, a));
    const span = Math.hypot(...sub(b, a));
    const u = unit(cross(along, front));
    const ring = (p: Vec3, r: number): Ring => ({
      at: p,
      u: scale(u, r),
      v: scale(cross(along, u), r),
      color: white,
    });
    const r = f === 0 ? 0.0125 : f === 4 ? 0.009 : 0.011;
    Skin.loft(
      [
        ring(sub(a, scale(along, 0.012)), r * 0.9),
        ring(a, r),
        ring(b, r * 0.95),
        ring(c, r * 0.88),
        ring(add(c, scale(along, span * 0.7)), r * 0.6),
      ],
      5,
      (p) =>
        chain(
          dot(sub(p, a), along),
          0.006,
          [`Hand${side}`, -1],
          [`${finger}1${side}`, -0.006],
          [`${finger}2${side}`, span],
          [`${finger}3${side}`, 2 * span],
        ),
    );
  }
}

function legParts({ Bottom, Dark }: Parts, [side, s]: (typeof sides)[number]): void {
  const x = at(`Thigh${side}`)[0];
  const down = (y: number, w: number, d: number, z: number, color = white): Ring => ({
    at: [x + 0.006 * s * (0.9 - y), y, z],
    u: [w, 0, 0],
    v: [0, 0, d],
    color,
  });
  Bottom.loft(
    [
      down(0.98, 0.06, 0.08, 0),
      down(0.93, 0.084, 0.106, 0),
      down(0.83, 0.09, 0.1, 0),
      down(0.68, 0.078, 0.084, 0.004),
      down(0.54, 0.066, 0.068, 0.01),
      down(0.48, 0.063, 0.065, 0.01),
      down(0.38, 0.063, 0.068, 0),
      down(0.2, 0.054, 0.058, -0.015),
      down(0.135, 0.054, 0.058, -0.018),
      down(0.13, 0.057, 0.061, -0.018, grey(0.6)),
      down(0.1, 0.057, 0.061, -0.018, grey(0.6)),
    ],
    12,
    (p) =>
      chain(
        -p[1],
        0.06,
        ["Hips", -2],
        [`Thigh${side}`, -0.9],
        [`Shin${side}`, -0.5],
        [`Foot${side}`, -0.09],
      ),
  );
  const shoe = (z: number, y: number, w: number, h: number): Ring => ({
    at: [at(`Foot${side}`)[0] + 0.004 * s, y, z],
    u: [w, 0, 0],
    v: [0, h, 0],
    color: grey(0.1),
  });
  Dark.loft(
    [
      shoe(-0.085, 0.05, 0.026, 0.026),
      shoe(-0.075, 0.056, 0.044, 0.052),
      shoe(-0.02, 0.062, 0.05, 0.06),
      shoe(0.04, 0.05, 0.052, 0.048),
      shoe(0.1, 0.038, 0.056, 0.036),
      shoe(0.15, 0.034, 0.048, 0.031),
      shoe(0.172, 0.032, 0.024, 0.018),
    ],
    10,
    (p) => chain(p[2], 0.03, [`Foot${side}`, -1], [`Toe${side}`, 0.095]),
  );
}

function figure(): Parts {
  const parts: Parts = {
    Skin: new Shape(),
    Top: new Shape(),
    Bottom: new Shape(),
    Hair: new Shape(),
    Dark: new Shape(),
  };
  trunk(parts);
  head(parts);
  for (const side of sides) {
    armParts(parts, side);
    legParts(parts, side);
  }
  return parts;
}

/** How the Joints are turned at one moment; a Joint left out is as in the bind pose. */
interface Pose {
  readonly turns: Readonly<Record<string, Quat>>;
  /** How the Hips are moved, before the soles are put on the ground. */
  readonly shift: Vec3;
  /** How far the lower sole is above the ground. */
  readonly air: number;
}

/** Where each Joint is, and how it is turned, the Hips moved by `shift`. */
function posed({ turns, shift }: Pose): Map<string, { at: Vec3; turn: Quat }> {
  const out = new Map<string, { at: Vec3; turn: Quat }>();
  for (const [name, { parent, at: bind }] of joints) {
    const over = out.get(parent);
    const own = turns[name] ?? [0, 0, 0, 1];
    if (!over) out.set(name, { at: add(bind, shift), turn: own });
    else {
      const offset = rotate(over.turn, sub(bind, at(parent)));
      out.set(name, { at: add(over.at, offset), turn: mul(over.turn, own) });
    }
  }
  return out;
}

/** The soles' points: heel and ball of each foot, and the tip of each toe. */
function soles(pose: Pose): Vec3[] {
  const now = posed(pose);
  return sides.flatMap(([side]) =>
    (
      [
        ["Foot", -0.06],
        ["Foot", 0.095],
        ["Toe", 0.16],
      ] as const
    ).map(([name, z]) => {
      const p = now.get(name + side) as { at: Vec3; turn: Quat };
      const bind = at(name + side);
      return add(p.at, rotate(p.turn, [0.004, -bind[1], z - bind[2]]));
    }),
  );
}

/** The Hips' translation that puts the lowest sole `air` above the ground. */
function hipsAt(pose: Pose): Vec3 {
  const lowest = Math.min(...soles(pose).map((p) => p[1]));
  return add(add(at("Hips"), pose.shift), [0, pose.air - lowest, 0]);
}

const cos = (turns: number) => Math.cos(turns * TAU);
const sin = (turns: number) => Math.sin(turns * TAU);
const wrap = (x: number) => x - Math.floor(x);
/** A bump of 1 at phase `at`, about `width` wide to each side. */
const bump = (phase: number, at: number, width: number) => {
  const d = phase - at - Math.round(phase - at);
  return Math.exp(-((d / width) ** 2));
};

type Turns = Record<string, Quat>;

/** Curls the fingers by about `degrees` a Joint. */
function curl(turns: Turns, degrees: number): void {
  for (const [side, s] of sides) {
    for (const [f, finger] of fingers.entries()) {
      for (let k = 1; k <= 3; k++) {
        turns[`${finger}${k}${side}`] =
          f === 0 ? turn(armward(s), -s * degrees * 0.3) : rz(-s * degrees * (0.7 + 0.1 * f));
      }
    }
  }
}

/** Hangs an arm, swung `swing` forward, `out` from the body and turned in by `twist`, its elbow bent. */
function bendArm(
  turns: Turns,
  [side, s]: (typeof sides)[number],
  { swing, out, elbow, twist = 0 }: { swing: number; out: number; elbow: number; twist?: number },
): void {
  turns[`UpperArm${side}`] = mul(rx(-swing), ry(s * twist), rz(s * (out - 45)));
  turns[`UpperTwist${side}`] = turn(armward(s), s * 4);
  turns[`Forearm${side}`] = turn(cross(armward(s), front), elbow);
  turns[`ForeTwist${side}`] = turn(armward(s), s * 6);
}

/** One stride of walking or running, the left foot landing at phase 0. */
function gait(p: number, run: boolean): Pose {
  const turns: Turns = {};
  for (const [side, s] of sides) {
    // 0 as this foot lands.
    const q = wrap(p + (s > 0 ? 0 : 0.5));
    const forward = run ? 8 + 38 * cos(q + 0.07) : 3 + 25 * cos(q + 0.08);
    const knee = run
      ? 16 + 22 * bump(q, 0.13, 0.1) + 84 * bump(q, 0.71, 0.18)
      : 4 + 13 * bump(q, 0.14, 0.09) + 58 * bump(q, 0.74, 0.16);
    const toes = run
      ? 34 * bump(q, 0.42, 0.14) - 6 * bump(q, 0.95, 0.1) + 10 * bump(q, 0.72, 0.2)
      : 34 * bump(q, 0.58, 0.13) - 18 * bump(q, 0.97, 0.1);
    turns[`Thigh${side}`] = mul(rx(-forward), rz(run ? 0 : s * 1.5));
    turns[`Shin${side}`] = rx(knee);
    turns[`Foot${side}`] = rx(toes - (knee - forward));
    turns[`Toe${side}`] = rx(-0.7 * Math.max(toes, 0));
    turns[`Hem${side}`] = rx(-0.6 * forward - (run ? 4 : 1));
    const swing = -cos(q);
    bendArm(turns, [side, s] as (typeof sides)[number], {
      swing: run ? 44 * swing - 4 : 24 * swing + 2,
      out: run ? 12 : 8,
      elbow: run ? 88 + 12 * swing : 18 + 10 * swing,
    });
    turns[`Hand${side}`] = rz(-s * (run ? 2 : 6));
    turns[`Clavicle${side}`] = ry(-s * swing * 4);
  }
  curl(turns, run ? 62 : 24 + 5 * sin(p * 2));
  const k = run ? 1.5 : 1;
  turns.Hips = mul(ry(-6 * k * cos(p)), rz(4 * cos(p + 0.2)), rx(run ? 9 : 2));
  turns.Spine = mul(ry(4 * k * cos(p)), rx(run ? 3 : 1), rz(-3 * cos(p + 0.2)));
  turns.Waist = ry(4 * k * cos(p));
  turns.Chest = mul(ry(4 * k * cos(p)), rx(-1 + sin(2 * p)));
  turns.Neck = mul(ry(-3 * k * cos(p)), rx(run ? -5 : -1));
  turns.Head = mul(ry(-3 * k * cos(p)), rx((run ? -5 : -1) + 1.5 * cos(2 * p + 0.2)));
  turns.Hair1 = mul(rx((run ? 26 : 5) + 5 * k * cos(2 * p)), rz(6 * k * sin(p)));
  turns.Hair2 = mul(rx((run ? 14 : 3) + 6 * k * cos(2 * p - 0.15)), rz(6 * k * sin(p - 0.1)));
  // A runner leaves the ground between steps.
  const flight = Math.max(0, cos(2 * (p - 0.43))) ** 1.5;
  return { turns, shift: [run ? 0 : 0.018 * sin(p + 0.05), 0, 0], air: run ? 0.075 * flight : 0 };
}

/** Eight beats: some swaying with the arms waved overhead, some stepping with rolling arms. */
function dance(beat: number): Pose {
  const turns: Turns = {};
  // A dip on each beat, and a sway to each side every four.
  const dip = 0.5 + 0.5 * cos(beat);
  const sway = sin(beat / 4 + 0.125);
  const swing = sin(beat / 2);
  const up = clamp(0.5 + 1.1 * cos(beat / 8));
  const shift: Vec3 = [0.085 * sway, 0, 0.015 * cos(beat / 2)];
  const bend = 14 + 20 * dip;
  for (const [side, s] of sides) {
    // The foot away from the sway lifts its heel.
    const free = clamp(-s * sway * 1.6 - 0.3);
    const thigh = bend + 16 * free;
    const knee = 2 * bend + 34 * free;
    const spread = s * 13 - (shift[0] / 0.8) * 57;
    const half = s > 0 ? 0 : 0.5;
    const wave = sin(beat / 2 + half);
    turns[`Thigh${side}`] = mul(rz(spread), ry(s * 14), rx(-thigh));
    turns[`Shin${side}`] = rx(knee);
    turns[`Foot${side}`] = mul(rx(26 * free + thigh - knee), rz(-spread));
    turns[`Toe${side}`] = rx(-20 * free);
    turns[`Hem${side}`] = mul(rz(s * 9), rx(-0.72 * thigh));
    bendArm(turns, [side, s] as (typeof sides)[number], {
      swing: (1 - up) * (34 + 16 * sin(beat + half)) + up * 8 * wave,
      out: (1 - up) * 22 + up * (128 + 16 * wave - s * 14 * sway),
      elbow: (1 - up) * (84 + 14 * cos(beat + half)) + up * (34 + 22 * wave),
      twist: (1 - up) * -34,
    });
    turns[`Hand${side}`] = mul(rz(s * (-10 + 22 * wave * up)), rx(8 * sin(beat + half)));
    turns[`Clavicle${side}`] = rz(s * (up * 16 + 3 * dip));
  }
  curl(turns, 20 + 24 * (1 - up) + 10 * swing);
  turns.Hips = mul(ry(13 * sin(beat / 4)), rz(-8 * sway), rx(4 + 3 * dip));
  turns.Spine = mul(rz(6 * sway), ry(-5 * sin(beat / 4)), rx(2));
  turns.Waist = mul(rz(5 * sway), rx(3 * dip - 2));
  turns.Chest = mul(rz(6 * sway), ry(10 * swing * (1 - up)), rx(-4 * dip));
  turns.Neck = mul(rx(5 * dip - 3), rz(-4 * sway));
  turns.Head = mul(ry(14 * sin(beat / 4 + 0.1)), rx(10 * dip - 8 - 6 * up), rz(-7 * sway));
  turns.Hair1 = mul(rx(8 * cos(beat - 0.2)), rz(16 * sin(beat / 4)));
  turns.Hair2 = mul(rx(9 * cos(beat - 0.35)), rz(16 * sin(beat / 4 - 0.1)));
  return { turns, shift, air: 0 };
}

const WALK = 1.05;
const RUN = 0.7;
const DANCE = 4;

/** Meters a second a gait travels: how fast the ball of a foot goes back while that foot is flat. */
function pace(run: boolean, seconds: number): number {
  const [from, to] = run ? [0.08, 0.26] : [0.1, 0.42];
  const ball = (p: number) => (soles(gait(p, run))[1] as Vec3)[2];
  return (ball(from) - ball(to)) / ((to - from) * seconds);
}

function addClip(
  doc: Document,
  nodes: ReadonlyMap<string, Node>,
  name: string,
  seconds: number,
  keys: number,
  pose: (u: number) => Pose,
): void {
  const animation = doc.createAnimation(name);
  const times = Array.from({ length: keys + 1 }, (_, i) => (i / keys) * seconds);
  // The last keyframe is the first again, exactly.
  const poses = times.map((_, i) => pose((i % keys) / keys));
  const every = accessor(doc, "SCALAR", new Float32Array(times));
  const once = accessor(doc, "SCALAR", new Float32Array([0]));
  const channel = (node: Node, path: "translation" | "rotation", values: readonly number[][]) => {
    const [first = []] = values;
    const still = values.every((v) => v.every((x, i) => Math.abs(x - (first[i] ?? 0)) < 1e-6));
    const input: Accessor = still ? once : every;
    const output = new Float32Array((still ? [first] : values).flat());
    const sampler = doc
      .createAnimationSampler()
      .setInput(input)
      .setOutput(accessor(doc, path === "rotation" ? "VEC4" : "VEC3", output));
    animation
      .addSampler(sampler)
      .addChannel(
        doc.createAnimationChannel().setTargetNode(node).setTargetPath(path).setSampler(sampler),
      );
  };
  const hips = poses.map((p) => [...hipsAt(p)]);
  channel(nodes.get("Hips") as Node, "translation", hips);
  for (const [name, node] of nodes) {
    const rotations = poses.map((p) => [...(p.turns[name] ?? [0, 0, 0, 1])]);
    channel(node, "rotation", rotations);
  }
}

async function character(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const nodes = new Map<string, Node>();
  const skin = doc.createSkin("Skin");
  for (const [name, { parent, at: bind }] of joints) {
    const node = doc.createNode(name).setTranslation([...sub(bind, at(parent))]);
    nodes.set(name, node);
    nodes.get(parent)?.addChild(node);
    skin.addJoint(node);
  }
  const inverse = [...joints.values()].flatMap(({ at: [x, y, z] }) => [
    ...[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    ...[-x, -y, -z, 1],
  ]);
  skin.setInverseBindMatrices(accessor(doc, "MAT4", new Float32Array(inverse)));

  const looks: Record<string, [string, number]> = {
    Skin: ["#e0a583", 0.65],
    Top: ["#d8574a", 0.85],
    Bottom: ["#37496b", 0.9],
    Hair: ["#4a2f22", 0.6],
    Dark: ["#ffffff", 0.45],
  };
  const order = [...joints.keys()];
  const mesh = doc.createMesh("Body");
  for (const [name, shape] of Object.entries(figure())) {
    const [hex, roughness] = looks[name] as [string, number];
    const material = doc
      .createMaterial(name)
      .setBaseColorFactor([...linear(hex), 1])
      .setMetallicFactor(0)
      .setRoughnessFactor(roughness);
    const followed = shape.weights.map((w) => {
      const own = Object.entries(w).filter(([, v]) => v > 0);
      const total = own.reduce((n, [, v]) => n + v, 0);
      return Array.from({ length: 4 }, (_, i): [number, number] => {
        const [name, v] = own[i] ?? ["Hips", 0];
        return [order.indexOf(name), v / total];
      });
    });
    const [indices, weights] = [0, 1].map((k) => followed.flat().map((f) => f[k] as number));
    mesh.addPrimitive(
      section(doc, shape, material)
        .setAttribute("JOINTS_0", accessor(doc, "VEC4", new Uint8Array(indices ?? [])))
        .setAttribute("WEIGHTS_0", accessor(doc, "VEC4", new Float32Array(weights ?? []))),
    );
  }
  const body = doc.createNode("Body").setMesh(mesh).setSkin(skin);
  const rig = doc.createNode("Rig").addChild(nodes.get("Hips") as Node);
  doc.createScene("Character").addChild(rig.addChild(body));
  addClip(doc, nodes, "Walk", WALK, 20, (u) => gait(u, false));
  addClip(doc, nodes, "Run", RUN, 18, (u) => gait(u, true));
  addClip(doc, nodes, "Dance", DANCE, 64, (u) => dance(u * 8));
  return new WebIO().writeBinary(doc);
}

// The plaza.

/** Paving in rings about a round mosaic, each stone a shade of its own, set off by dark joints. */
function paving(): Shape {
  const shape = new Shape();
  const random = randoms(11);
  const stone = (hex: string, spread = 0.12): Vec3 =>
    scale(linear(hex), 1 - spread / 2 + spread * random());
  const polar = (r: number, a: number, y = 0): Vec3 => [r * Math.sin(a), y, r * Math.cos(a)];
  const gap = 0.022;
  const tile = (inner: number, outer: number, a0: number, a1: number, color: Vec3) => {
    const [i, o] = [inner + gap, outer - gap];
    const corners = [polar(i, a0 + gap / i), polar(o, a0 + gap / o)];
    shape.face([...corners, polar(o, a1 - gap / o), polar(i, a1 - gap / i)], color);
  };
  // The mortar under it all.
  const rim = Array.from({ length: 48 }, (_, i) => polar(34, (i / 48) * TAU, -0.015));
  shape.face(rim, linear("#6d6256"));
  // The mosaic: a sun of rays in four colors, then bands.
  const rays = ["#f2c14e", "#2f6f8f", "#e2725b", "#f3e3c3"];
  const bands: [inner: number, outer: number, stones: number, hex: (i: number) => string][] = [
    [0.1, 0.9, 8, (i) => (i % 2 ? "#f3e3c3" : "#f2c14e")],
    [0.9, 2.1, 16, (i) => rays[i % 4] as string],
    [2.1, 3.4, 32, (i) => rays[(i >> 1) % 4] as string],
    [3.4, 3.8, 48, () => "#f3e3c3"],
    [3.8, 5.2, 48, (i) => ["#f2c14e", "#2f6f8f", "#3d8aa8"][i % 3] as string],
    [5.2, 6.6, 64, (i) => (i % 4 < 2 ? "#e2725b" : "#f3e3c3")],
    [6.6, 7.1, 72, () => "#8c5a4a"],
  ];
  for (const [inner, outer, n, hex] of bands) {
    for (let i = 0; i < n; i++) {
      tile(inner, outer, (i / n) * TAU, ((i + 1) / n) * TAU, stone(hex(i)));
    }
  }
  for (let ring = 0; ring < 11; ring++) {
    const inner = 7.1 + ring * 1.35;
    const n = Math.round((inner * TAU) / 1.9);
    for (let i = 0; i < n; i++) {
      const a = ((i + (ring % 2) * 0.5) / n) * TAU;
      tile(inner, inner + 1.35, a, a + TAU / n, stone(ring % 4 === 3 ? "#a58f78" : "#cdbba2", 0.2));
    }
  }
  return shape;
}

/** Houses with pitched roofs around all but the near side of the plaza. */
function houses(): { walls: Shape; glass: Shape } {
  const [walls, glass] = [new Shape(), new Shape()];
  const random = randoms(5);
  const pick = (list: readonly string[]) =>
    linear(list[Math.floor(random() * list.length)] as string);
  const plaster = ["#e8b48a", "#d98b72", "#f0d7a8", "#b9c4b1", "#c98f9b", "#8fa9bf", "#e3cfc0"];
  const roofs = ["#8a4a3a", "#6f4a44", "#5a5560", "#94553f"];
  const doors = ["#3c5a52", "#6b3a3a", "#2f4560"];
  let around = -2.55;
  let last = -1;
  while (around < 2.5) {
    const w = 4.2 + 2.6 * random();
    const d = 5 + 2 * random();
    const floors = 2 + Math.floor(random() * 3);
    const h = 0.9 + 2.7 * floors;
    const step = (w + 0.05) / 23.4;
    const mid = around + step / 2 + Math.PI;
    around += step;
    // x along the facade, y up, z toward the plaza's middle.
    const place = ([x, y, z]: Vec3): Vec3 => [
      (23.2 - z) * Math.sin(mid) - x * Math.cos(mid),
      y,
      (23.2 - z) * Math.cos(mid) + x * Math.sin(mid),
    ];
    const box = (min: Vec3, max: Vec3, color: Vec3) => walls.box(min, max, color, place);
    const face = (corners: readonly Vec3[], color: Vec3) => walls.face(corners.map(place), color);
    let shade = Math.floor(random() * plaster.length);
    if (shade === last) shade = (shade + 1) % plaster.length;
    last = shade;
    const color = linear(plaster[shade] as string);
    box([-w / 2, 0, -d], [w / 2, h, 0], color);
    box([-w / 2, 0, 0], [w / 2, 0.5, 0.06], scale(color, 0.55));
    box([-w / 2 - 0.1, h - 0.12, -d - 0.1], [w / 2 + 0.1, h + 0.06, 0.18], scale(color, 0.8));
    // A gabled roof whose ridge runs along the facade.
    const roof = pick(roofs);
    const ridge = 1.5 + random();
    const corner = (x: number, up: number, z: number): Vec3 => [
      x * (w / 2 + 0.12),
      h + 0.06 + up,
      z,
    ];
    const [near, far, middle] = [0.28, -d - 0.28, -d / 2];
    const [left, right] = [corner(-1, ridge, middle), corner(1, ridge, middle)];
    face([corner(-1, 0, near), corner(1, 0, near), right, left], roof);
    face([corner(1, 0, far), corner(-1, 0, far), left, right], roof);
    face([corner(1, 0, near), corner(1, 0, far), right], color);
    face([corner(-1, 0, far), corner(-1, 0, near), left], color);
    if (random() < 0.6) {
      const x = (random() - 0.5) * w * 0.6;
      const top = h + ridge + 0.7;
      box([x - 0.3, h, middle - 0.3], [x + 0.3, top, middle + 0.3], scale(roof, 0.7));
    }
    const columns = Math.max(2, Math.round(w / 1.7));
    const door = Math.floor(random() * columns);
    const awning = pick(plaster);
    for (let i = 0; i < floors * columns; i++) {
      const [floor, column] = [Math.floor(i / columns), i % columns];
      const x = ((column + 0.5) / columns - 0.5) * (w - 0.4);
      const y = 0.9 + 2.7 * floor + (floor === 0 ? -0.1 : 0.3);
      if (i === door) {
        box([x - 0.55, 0, 0], [x + 0.55, 2.35, 0.08], scale(color, 1.1));
        box([x - 0.45, 0, 0.02], [x + 0.45, 2.25, 0.12], pick(doors));
        continue;
      }
      box([x - 0.5, y - 0.1, 0], [x + 0.5, y + 1.5, 0.07], linear("#efe4d2"));
      const pane: Vec3[] = [
        [x - 0.4, y, 0.085],
        [x + 0.4, y, 0.085],
        [x + 0.4, y + 1.4, 0.085],
        [x - 0.4, y + 1.4, 0.085],
      ];
      if (random() < 0.45) glass.face(pane.map(place), white);
      else face(pane, linear("#33424f"));
      box([x - 0.6, y - 0.2, 0], [x + 0.6, y - 0.1, 0.16], scale(color, 0.65));
      if (floor > 0) continue;
      const [l, r, top] = [x - 0.7, x + 0.7, y + 1.85];
      const slope: Vec3[] = [
        [l, top - 0.5, 0.9],
        [r, top - 0.5, 0.9],
        [r, top, 0.05],
        [l, top, 0.05],
      ];
      face(slope, awning);
      face(slope.toReversed(), scale(awning, 0.6));
    }
  }
  return { walls, glass };
}

/** A tree in a round planter. */
function tree(): Shape {
  const shape = new Shape();
  const round = (y: number, r: number, color: Vec3) => level(y, r, r, 0, color);
  const [rock, soil, bark] = [linear("#b7a48c"), linear("#4a3728"), linear("#6b4a33")];
  shape.loft(
    [round(0, 1.1, scale(rock, 0.8)), round(0.02, 1.15, rock), round(0.42, 1.15, rock)],
    20,
  );
  shape.loft([round(0.42, 1.24, rock), round(0.54, 1.24, scale(rock, 1.15))], 20);
  shape.loft([round(0.5, 0.95, soil), round(0.58, 0.9, soil)], 16);
  shape.loft([round(0.5, 0.24, bark), round(0.9, 0.17, bark), round(2.4, 0.13, bark)], 8);
  const random = randoms(3);
  const leaves = ["#5f8f4e", "#77a659", "#4d7d4b", "#8db567"];
  const crowns: [at: Vec3, radius: number][] = [
    [[0, 3.1, 0], 1.15],
    [[0.75, 2.7, 0.35], 0.75],
    [[-0.7, 2.75, 0.2], 0.8],
    [[0.1, 2.65, -0.8], 0.78],
    [[-0.15, 2.6, 0.8], 0.7],
    [[0.2, 3.85, 0.05], 0.72],
  ];
  for (const [i, [p, r]] of crowns.entries()) {
    const first = shape.positions.length;
    shape.ball(p, [r, r * 0.86, r], 6, 9, scale(linear(leaves[i % 4] as string), 0.9));
    // Roughened, so each crown reads as leaves.
    for (let v = first; v < shape.positions.length; v++) {
      const out = sub(shape.positions[v] as Vec3, p);
      shape.positions[v] = add(p, scale(out, 0.9 + 0.24 * random()));
    }
  }
  return shape;
}

function lamp(): { post: Shape; globe: Shape } {
  const [post, globe] = [new Shape(), new Shape()];
  const round = (y: number, r: number) => level(y, r, r, 0, linear("#2b3138"));
  const shaft = [round(0.16, 0.12), round(0.5, 0.07), round(3.1, 0.045)];
  post.loft([round(0, 0.2), round(0.12, 0.2), ...shaft, round(3.14, 0.1), round(3.2, 0.1)], 10);
  post.loft([round(3.57, 0.09), round(3.61, 0.08), round(3.7, 0.015)], 8);
  globe.ball([0, 3.38, 0], [0.2, 0.22, 0.2], 8, 12, white);
  return { post, globe };
}

async function plaza(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const painted = doc.createMaterial("Painted").setMetallicFactor(0).setRoughnessFactor(0.85);
  const glow = (name: string, color: Vec3) =>
    doc
      .createMaterial(name)
      .setBaseColorFactor([...scale(color, 0.5), 1])
      .setMetallicFactor(0)
      .setRoughnessFactor(0.4)
      .setEmissiveFactor([...color]);
  const { walls, glass } = houses();
  const { post, globe } = lamp();
  const meshes: Record<string, [Shape, Material][]> = {
    Paving: [[paving(), painted]],
    Houses: [
      [walls, painted],
      [glass, glow("Window", [1, 0.72, 0.36])],
    ],
    Tree: [[tree(), painted]],
    Lamp: [
      [post, painted],
      [globe, glow("Globe", [1, 0.86, 0.6])],
    ],
  };
  const scene = doc.createScene("Plaza");
  for (const [name, sections] of Object.entries(meshes)) {
    const mesh = doc.createMesh(name);
    for (const [shape, material] of sections) mesh.addPrimitive(section(doc, shape, material));
    scene.addChild(doc.createNode(name).setMesh(mesh));
  }
  return new WebIO().writeBinary(doc);
}

await writeFile(new URL("character.glb", models), await character());
await writeFile(new URL("plaza.glb", models), await plaza());
console.log(
  `${joints.size} Joints; Walk ${pace(false, WALK).toFixed(3)} m/s, Run ${pace(true, RUN).toFixed(3)} m/s.`,
);
