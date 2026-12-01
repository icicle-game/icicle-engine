/**
 * Writes `models/parts.glb`, what the orrery is put together from: gears, a turned column, arms,
 * posts, orbit rails, the table, four kinds of planet, a moon, rocks and a star. Every byte comes
 * from this script, so the file is ours to redistribute.
 *
 * Run from anywhere: `node examples/orrery/scripts/generate-assets.ts`.
 */
import { writeFile } from "node:fs/promises";
import { Document, WebIO } from "@gltf-transform/core";

type Vec2 = readonly [number, number];
type Vec3 = readonly [number, number, number];

const TAU = 2 * Math.PI;
const add = (a: Vec3, b: Vec3): Vec3 => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const sub = (a: Vec3, b: Vec3): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const scale = (a: Vec3, k: number): Vec3 => [a[0] * k, a[1] * k, a[2] * k];
const cross = (a: Vec3, b: Vec3): Vec3 => [
  a[1] * b[2] - a[2] * b[1],
  a[2] * b[0] - a[0] * b[2],
  a[0] * b[1] - a[1] * b[0],
];
const unit = (a: Vec3): Vec3 => scale(a, 1 / Math.hypot(...a));
const mix = (a: Vec3, b: Vec3, t: number): Vec3 => add(scale(a, 1 - t), scale(b, t));
const clamp = (x: number) => Math.min(Math.max(x, 0), 1);
const white: Vec3 = [1, 1, 1];

/** An sRGB color `#rrggbb` as linear RGB. */
function linear(hex: string): Vec3 {
  const channel = (i: number) => {
    const c = Number.parseInt(hex.slice(i, i + 2), 16) / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  return [channel(1), channel(3), channel(5)];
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

/** Triangles being gathered into one Mesh. */
class Shape {
  readonly positions: Vec3[] = [];
  readonly colors: Vec3[] = [];
  readonly triangles: (readonly [number, number, number])[] = [];

  vertex(at: Vec3, color: Vec3 = white): number {
    this.colors.push(color);
    return this.positions.push(at) - 1;
  }

  /** A flat polygon with corners of its own, counter-clockwise seen from outside. */
  face(corners: readonly Vec3[], color: Vec3 = white): void {
    const first = this.positions.length;
    for (const c of corners) this.vertex(c, color);
    for (let i = 2; i < corners.length; i++) this.triangles.push([first, first + i - 1, first + i]);
  }

  /**
   * A profile of (radius, height) points turned about Y, from its top to its bottom, as they are met
   * going down the outside; each pair of points makes a band with edges of its own.
   */
  lathe(profile: readonly Vec2[], segments: number, color: (r: number, y: number) => Vec3): void {
    for (const [i, [r1, y1]] of profile.entries()) {
      const from = profile[i - 1];
      if (!from) continue;
      const [r0, y0] = from;
      const row = (r: number, y: number) =>
        Array.from({ length: segments }, (_, s) => {
          const a = (s / segments) * TAU;
          return this.vertex([r * Math.cos(a), y, -r * Math.sin(a)], color(r, y));
        });
      const [top, bottom] = [row(r0, y0), row(r1, y1)];
      for (const [s, a] of top.entries()) {
        const t = (s + 1) % segments;
        const [b, c, d] = [top[t] as number, bottom[s] as number, bottom[t] as number];
        if (r1 > 0) this.triangles.push([a, c, d]);
        if (r0 > 0) this.triangles.push([a, d, b]);
      }
    }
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

/** A ball of radius 1 whose triangles are all alike, `level` times split in four. */
function icosphere(level: number, place: (n: Vec3) => Vec3, color: (n: Vec3) => Vec3): Shape {
  const g = (1 + Math.sqrt(5)) / 2;
  let points: Vec3[] = [
    ...[-1, 1].flatMap((a) => [-g, g].map((b): Vec3 => [a, b, 0])),
    ...[-1, 1].flatMap((a) => [-g, g].map((b): Vec3 => [0, a, b])),
    ...[-1, 1].flatMap((a) => [-g, g].map((b): Vec3 => [b, 0, a])),
  ].map(unit);
  // Its faces: every three corners that are all next to each other.
  let faces: [number, number, number][] = [];
  const near = (i: number, j: number) =>
    Math.hypot(...sub(points[i] as Vec3, points[j] as Vec3)) < 1.1;
  for (let a = 0; a < 12; a++) {
    for (let b = a + 1; b < 12; b++) {
      for (let c = b + 1; c < 12; c++) {
        if (!(near(a, b) && near(b, c) && near(a, c))) continue;
        const [p, q, r] = [points[a], points[b], points[c]] as [Vec3, Vec3, Vec3];
        const n = cross(sub(q, p), sub(r, p));
        const out = n[0] * p[0] + n[1] * p[1] + n[2] * p[2] > 0;
        faces.push(out ? [a, b, c] : [a, c, b]);
      }
    }
  }
  for (let i = 0; i < level; i++) {
    const middles = new Map<string, number>();
    const next = [...points];
    const middle = (a: number, b: number) => {
      const key = a < b ? `${a},${b}` : `${b},${a}`;
      let m = middles.get(key);
      if (m === undefined) {
        m = next.push(unit(add(points[a] as Vec3, points[b] as Vec3))) - 1;
        middles.set(key, m);
      }
      return m;
    };
    faces = faces.flatMap(([a, b, c]): [number, number, number][] => {
      const [ab, bc, ca] = [middle(a, b), middle(b, c), middle(c, a)];
      return [
        [a, ab, ca],
        [b, bc, ab],
        [c, ca, bc],
        [ab, bc, ca],
      ];
    });
    points = next;
  }
  const shape = new Shape();
  for (const p of points) shape.vertex(place(p), color(p));
  shape.triangles.push(...faces);
  return shape;
}

/** The same triangles, each with corners of its own, so each is flat. */
function faceted(shape: Shape): Shape {
  const flat = new Shape();
  for (const t of shape.triangles) {
    const [a] = t;
    flat.face(
      t.map((i) => shape.positions[i] as Vec3),
      shape.colors[a],
    );
  }
  return flat;
}

/** Smooth noise over space, from -1 to 1. */
function noise([x, y, z]: Vec3): number {
  let sum = 0;
  for (const [k, w] of [
    [1.7, 0.5],
    [3.1, 0.3],
    [6.3, 0.2],
  ] as const) {
    sum +=
      w *
      Math.sin(k * x + 1.3 * Math.sin(k * 0.8 * z + 2 * k)) *
      Math.cos(k * y * 1.1 + 1.7 * Math.sin(k * 0.9 * x) + k);
  }
  return sum;
}

const banded = (hexes: readonly string[]) => {
  const colors = hexes.map(linear);
  return (n: Vec3): Vec3 => {
    const at = (n[1] + 0.07 * noise(scale(n, 1.6))) * 5 + 40;
    const i = Math.floor(at);
    const t = clamp((at - i - 0.35) / 0.3);
    return mix(
      colors[i % colors.length] as Vec3,
      colors[(i + 1) % colors.length] as Vec3,
      t * t * (3 - 2 * t),
    );
  };
};

const continents = (n: Vec3): Vec3 => {
  const land = noise(scale(n, 1.3)) + 0.1;
  const ice = Math.abs(n[1]) + 0.12 * noise(scale(n, 3)) > 0.86;
  if (ice) return linear("#eef4f5");
  if (land > 0.28) return linear("#b99a68");
  if (land > 0.06) return linear("#5d9a57");
  return land > -0.06 ? linear("#3f9fb0") : linear("#1f5f95");
};

const molten = (n: Vec3): Vec3 =>
  mix(linear("#5a2c22"), linear("#e08a4a"), clamp(0.5 + 1.4 * noise(scale(n, 2.1))));

/** A spur gear of `teeth` teeth about Y: pitch radius 1, spoked, its faces at ±`half`. */
function gear(teeth: number, half: number, spokes: number): Shape {
  const shape = new Shape();
  const at = (r: number, a: number, y: number): Vec3 => [r * Math.cos(a), y, -r * Math.sin(a)];
  const depth = 2.2 / teeth;
  const [root, tip, rim, hub, bore] = [1 - depth, 1 + depth * 0.85, 1 - depth - 0.1, 0.27, 0.08];
  // A tooth's outline: up its flank, along its tip, down, and along the root to the next.
  const outline: Vec2[] = [];
  for (let i = 0; i < teeth; i++) {
    for (const [r, u] of [
      [root, 0.06],
      [tip, 0.2],
      [tip, 0.36],
      [root, 0.5],
    ] as const) {
      outline.push([r, ((i + u) / teeth) * TAU]);
    }
  }
  for (const [i, [r0, a0]] of outline.entries()) {
    const [r1, a] = outline[(i + 1) % outline.length] as Vec2;
    const a1 = a < a0 ? a + TAU : a;
    const b0 = at(r0, a0, half);
    const [b1, c0, c1] = [at(r1, a1, half), at(r0, a0, -half), at(r1, a1, -half)];
    shape.face([b0, c0, c1, b1]);
    shape.face([b0, b1, at(rim, a1, half), at(rim, a0, half)]);
    shape.face([c1, c0, at(rim, a0, -half), at(rim, a1, -half)]);
    shape.face([at(rim, a0, half), at(rim, a1, half), at(rim, a1, -half), at(rim, a0, -half)]);
  }
  shape.lathe(
    [
      [bore, half * 1.5],
      [hub, half * 1.5],
      [hub, -half * 1.5],
      [bore, -half * 1.5],
    ],
    20,
    () => white,
  );
  for (let i = 0; i < spokes; i++) {
    const a = (i / spokes) * TAU;
    const [wide, narrow, y] = [0.09, 0.06, half * 0.7];
    const p = (r: number, w: number, up: number): Vec3 =>
      add(at(r, a, up), [w * Math.sin(a), 0, w * Math.cos(a)]);
    const [i0, i1, o0, o1] = [-wide, wide, -narrow, narrow];
    const [r0, r1] = [hub - 0.02, rim + 0.02];
    shape.face([p(r0, i1, y), p(r1, o1, y), p(r1, o0, y), p(r0, i0, y)]);
    shape.face([p(r0, i0, -y), p(r1, o0, -y), p(r1, o1, -y), p(r0, i1, -y)]);
    shape.face([p(r0, i1, -y), p(r1, o1, -y), p(r1, o1, y), p(r0, i1, y)]);
    shape.face([p(r0, i0, y), p(r1, o0, y), p(r1, o0, -y), p(r0, i0, -y)]);
  }
  return shape;
}

/** A rod along +X from the origin, 1 long and 1 across, to be scaled; its ends are open. */
function rod(): Shape {
  const shape = new Shape();
  const sides = 10;
  const row = (x: number) =>
    Array.from({ length: sides }, (_, s) => {
      const a = (s / sides) * TAU;
      return shape.vertex([x, 0.5 * Math.cos(a), 0.5 * Math.sin(a)]);
    });
  const [near, far] = [row(0), row(1)];
  for (const [s, a] of near.entries()) {
    const t = (s + 1) % sides;
    const [b, c, d] = [near[t] as number, far[s] as number, far[t] as number];
    shape.triangles.push([a, b, d], [a, d, c]);
  }
  return shape;
}

/** A flat ring of radius 1, `width` wide, its edges `half` above and below. */
function ring(segments: number, width: number, half: number): Shape {
  const shape = new Shape();
  shape.lathe(
    [
      [1 - width, -half],
      [1 - width, half],
      [1, half],
      [1, -half],
    ],
    segments,
    () => white,
  );
  return shape;
}

/** The table of radius 1: dark enamel with rings, ticks for every degree and a raised rim. */
function table(): { top: Shape; inlay: Shape; rim: Shape } {
  const [top, inlay, rim] = [new Shape(), new Shape(), new Shape()];
  const [deep, blue] = [linear("#0e1830"), linear("#1c3158")];
  top.lathe(
    [
      [0, 0],
      [0.45, 0],
      [0.9, 0],
      [0.945, 0],
    ],
    96,
    (r) => mix(blue, deep, clamp(r)),
  );
  const at = (r: number, a: number): Vec3 => [r * Math.cos(a), 0.0012, -r * Math.sin(a)];
  const bar = (r0: number, r1: number, a: number, half: number) => {
    const [i, o] = [half / r0, half / r1];
    inlay.face([at(r0, a - i), at(r1, a - o), at(r1, a + o), at(r0, a + i)]);
  };
  for (let i = 0; i < 180; i++) {
    const a = (i / 180) * TAU;
    bar(
      i % 15 === 0 ? 0.88 : i % 5 === 0 ? 0.905 : 0.918,
      0.932,
      a,
      i % 15 === 0 ? 0.0022 : 0.0011,
    );
  }
  for (let i = 0; i < 12; i++) bar(0.07, 0.86, ((i + 0.5) / 12) * TAU, 0.0008);
  rim.lathe(
    [
      [0.945, 0],
      [0.945, 0.014],
      [0.952, 0.018],
      [0.985, 0.018],
      [1, 0.008],
      [1, -0.05],
    ],
    96,
    () => white,
  );
  return { top, inlay, rim };
}

/** What the arms turn about, 1 high. */
function column(): Shape {
  const shape = new Shape();
  shape.lathe(
    [
      [0, 1],
      [0.1, 1],
      [0.13, 0.97],
      [0.13, 0.93],
      [0.085, 0.9],
      [0.085, 0.16],
      [0.16, 0.13],
      [0.2, 0.06],
      [0.34, 0.035],
      [0.4, 0],
    ],
    32,
    () => white,
  );
  return shape;
}

/** A collar that holds an arm to the column. */
function collar(): Shape {
  const shape = new Shape();
  shape.lathe(
    [
      [0.8, 1],
      [0.92, 1],
      [1, 0.75],
      [1, -0.75],
      [0.92, -1],
      [0.8, -1],
    ],
    24,
    () => white,
  );
  return shape;
}

function rock(seed: number): Shape {
  const random = randoms(seed);
  const shape = icosphere(
    0,
    (n) => scale(n, 0.7 + 0.5 * random()),
    () => white,
  );
  return faceted(shape);
}

const { top, inlay, rim } = table();
const ball = (color: (n: Vec3) => Vec3, level = 3) => icosphere(level, (n) => n, color);
const parts: Record<string, Shape> = {
  Table: top,
  Inlay: inlay,
  Rim: rim,
  Column: column(),
  Collar: collar(),
  Rod: rod(),
  Rail: ring(96, 0.007, 0.003),
  Band: ring(64, 0.12, 0.006),
  Gear48: gear(48, 0.06, 6),
  Gear24: gear(24, 0.11, 5),
  Gear16: gear(16, 0.16, 4),
  Ball: ball(() => white),
  Amber: ball(banded(["#e9d3a8", "#c98f5c", "#f1e2c4", "#a8683f", "#dcb684"])),
  Teal: ball(banded(["#8fd0cf", "#4f9fb5", "#c4e6df", "#2f7896"])),
  World: ball(continents),
  Molten: ball(molten),
  Moon: icosphere(
    1,
    (n) => n,
    (n) => scale(white, 0.75 + 0.25 * noise(scale(n, 3))),
  ),
  RockA: rock(3),
  RockB: rock(8),
  Star: faceted(
    icosphere(
      0,
      (n) => n,
      () => white,
    ),
  ),
};

const doc = new Document();
const buffer = doc.createBuffer();
const scene = doc.createScene("Parts");
const material = doc.createMaterial("Plain").setMetallicFactor(0).setRoughnessFactor(0.6);
for (const [name, shape] of Object.entries(parts)) {
  const accessor = (
    type: "SCALAR" | "VEC3" | "VEC4",
    array: Float32Array | Uint16Array | Uint8Array,
  ) =>
    doc
      .createAccessor()
      .setType(type)
      .setArray(array as Float32Array<ArrayBuffer>)
      .setBuffer(buffer);
  const p = doc
    .createPrimitive()
    .setAttribute("POSITION", accessor("VEC3", new Float32Array(shape.positions.flat())))
    .setAttribute("NORMAL", accessor("VEC3", new Float32Array(shape.normals())))
    .setIndices(accessor("SCALAR", new Uint16Array(shape.triangles.flat())))
    .setMaterial(material);
  if (shape.colors.some((c) => c.some((x) => x !== 1))) {
    const bytes = shape.colors.flatMap((c) => [...c.map((x) => Math.round(clamp(x) * 255)), 255]);
    p.setAttribute("COLOR_0", accessor("VEC4", new Uint8Array(bytes)).setNormalized(true));
  }
  scene.addChild(doc.createNode(name).setMesh(doc.createMesh(name).addPrimitive(p)));
}
const out = new URL("../assets/models/parts.glb", import.meta.url);
await writeFile(out, await new WebIO().writeBinary(doc));
