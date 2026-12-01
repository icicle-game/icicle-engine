/**
 * Generates `models/blocks.glb`, all built from formulas: the `Cube` and the `Plank` with beveled
 * edges, the `Ball`, and the `Table` they stand on.
 *
 * Run from anywhere: `node examples/physics-pile/scripts/generate-assets.ts`.
 */
import { mkdir, writeFile } from "node:fs/promises";
import { Document, WebIO } from "@gltf-transform/core";

const models = new URL("../assets/models/", import.meta.url);

type Vec3 = readonly [number, number, number];

interface Geometry {
  readonly positions: number[];
  readonly normals: number[];
  readonly uvs: number[];
  readonly indices: number[];
}

const geometry = (): Geometry => ({ positions: [], normals: [], uvs: [], indices: [] });
const dot = (a: Vec3, b: Vec3) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const sub = (a: Vec3, b: Vec3): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const cross = (a: Vec3, b: Vec3): Vec3 => [
  a[1] * b[2] - a[2] * b[1],
  a[2] * b[0] - a[0] * b[2],
  a[0] * b[1] - a[1] * b[0],
];

/** Adds a convex polygon, wound to face along its first normal. */
function face(to: Geometry, corners: readonly Vec3[], normals: readonly Vec3[]): void {
  const first = to.positions.length / 3;
  const [a, b, c] = corners as readonly [Vec3, Vec3, Vec3];
  const flipped = dot(cross(sub(b, a), sub(c, a)), normals[0] as Vec3) < 0;
  corners.forEach((p, i) => {
    to.positions.push(...p);
    to.normals.push(...(normals[i] as Vec3));
    to.uvs.push(0.5 + p[0] / 2, 0.5 + p[2] / 2);
  });
  for (let i = 1; i + 1 < corners.length; i++) {
    to.indices.push(first, first + (flipped ? i + 1 : i), first + (flipped ? i : i + 1));
  }
}

/**
 * A box of these half extents whose edges are beveled by `bevel`. A bevel's normals are those of
 * the faces it joins, so it shades as if it were round.
 */
function beveledBox(half: Vec3, bevel: number): Geometry {
  const out = geometry();
  const axes = [0, 1, 2] as const;
  /** The corner of the box at `signs`, pulled in by the bevel along every axis but `axis`. */
  const corner = (signs: Vec3, axis: number): Vec3 =>
    axes.map(
      (k) => (signs[k] as number) * ((half[k] as number) - (k === axis ? 0 : bevel)),
    ) as unknown as Vec3;
  const normal = (axis: number, sign: number): Vec3 =>
    axes.map((k) => (k === axis ? sign : 0)) as unknown as Vec3;
  const at = (parts: Readonly<Record<number, number>>): Vec3 =>
    axes.map((k) => parts[k] ?? 1) as unknown as Vec3;
  for (const axis of axes) {
    const [u, v] = [(axis + 1) % 3, (axis + 2) % 3];
    for (const sign of [-1, 1]) {
      const n = normal(axis, sign);
      const corners = [
        at({ [axis]: sign, [u]: -1, [v]: -1 }),
        at({ [axis]: sign, [u]: 1, [v]: -1 }),
        at({ [axis]: sign, [u]: 1, [v]: 1 }),
        at({ [axis]: sign, [u]: -1, [v]: 1 }),
      ].map((s) => corner(s, axis));
      face(out, corners, [n, n, n, n]);
    }
    // The edges along `axis`, between the faces across u and v.
    for (const su of [-1, 1]) {
      for (const sv of [-1, 1]) {
        const [low, high] = [-1, 1].map((s) => at({ [axis]: s, [u]: su, [v]: sv })) as [Vec3, Vec3];
        face(
          out,
          [corner(low, u), corner(high, u), corner(high, v), corner(low, v)],
          [normal(u, su), normal(u, su), normal(v, sv), normal(v, sv)],
        );
      }
    }
  }
  for (let k = 0; k < 8; k++) {
    const signs: Vec3 = [k & 1 ? 1 : -1, k & 2 ? 1 : -1, k & 4 ? 1 : -1];
    face(
      out,
      axes.map((axis) => corner(signs, axis)),
      axes.map((axis) => normal(axis, signs[axis] as number)),
    );
  }
  return out;
}

function ball(radius: number, around: number, rings: number): Geometry {
  const out = geometry();
  for (let j = 0; j <= rings; j++) {
    for (let i = 0; i <= around; i++) {
      const [u, v] = [i / around, j / rings];
      const n: Vec3 = [
        Math.sin(v * Math.PI) * Math.cos(u * Math.PI * 2),
        Math.cos(v * Math.PI),
        Math.sin(v * Math.PI) * Math.sin(u * Math.PI * 2),
      ];
      out.positions.push(...n.map((c) => c * radius));
      out.normals.push(...n);
      out.uvs.push(u, v);
    }
  }
  const at = (i: number, j: number) => j * (around + 1) + i;
  for (let j = 0; j < rings; j++) {
    for (let i = 0; i < around; i++) {
      out.indices.push(at(i, j), at(i + 1, j), at(i, j + 1));
      out.indices.push(at(i + 1, j), at(i + 1, j + 1), at(i, j + 1));
    }
  }
  return out;
}

/** A round table top at y = 0 with a rounded rim. */
function table(radius: number, thickness: number, around: number): Geometry {
  const out = geometry();
  /** From the middle of the top over the rim: distance from the axis, height, and the normal's. */
  const profile: readonly (readonly [number, number, number, number])[] = [
    [0, 0, 0, 1],
    ...Array.from({ length: 7 }, (_, i) => {
      const a = (i / 6) * Math.PI;
      const round = thickness / 2;
      return [
        radius - round + Math.sin(a) * round,
        -round + Math.cos(a) * round,
        Math.sin(a),
        Math.cos(a),
      ] as const;
    }),
  ];
  for (const [r, y, nr, ny] of profile) {
    for (let i = 0; i <= around; i++) {
      const [c, s] = [Math.cos((i / around) * Math.PI * 2), Math.sin((i / around) * Math.PI * 2)];
      out.positions.push(r * c, y, r * s);
      out.normals.push(nr * c, ny, nr * s);
      out.uvs.push((r * c) / 2, (r * s) / 2);
    }
  }
  for (let j = 0; j + 1 < profile.length; j++) {
    for (let i = 0; i < around; i++) {
      const a = j * (around + 1) + i;
      const b = a + around + 1;
      out.indices.push(a, a + 1, b, a + 1, b + 1, b);
    }
  }
  return out;
}

const doc = new Document();
const buffer = doc.createBuffer();
const scene = doc.createScene("Blocks");
const clay = doc.createMaterial("Clay").setMetallicFactor(0).setRoughnessFactor(0.6);
const meshes: Readonly<Record<string, Geometry>> = {
  Cube: beveledBox([0.25, 0.25, 0.25], 0.025),
  Plank: beveledBox([0.75, 0.15, 0.25], 0.02),
  Ball: ball(0.5, 32, 16),
  Table: table(15, 0.5, 96),
};
for (const [name, { positions, normals, uvs, indices }] of Object.entries(meshes)) {
  const floats = (type: "VEC2" | "VEC3", values: number[]) =>
    doc.createAccessor().setType(type).setArray(new Float32Array(values)).setBuffer(buffer);
  const primitive = doc
    .createPrimitive()
    .setAttribute("POSITION", floats("VEC3", positions))
    .setAttribute("NORMAL", floats("VEC3", normals))
    .setAttribute("TEXCOORD_0", floats("VEC2", uvs))
    .setIndices(
      doc.createAccessor().setType("SCALAR").setArray(new Uint16Array(indices)).setBuffer(buffer),
    )
    .setMaterial(clay);
  scene.addChild(doc.createNode(name).setMesh(doc.createMesh(name).addPrimitive(primitive)));
}

await mkdir(models, { recursive: true });
await writeFile(new URL("blocks.glb", models), await new WebIO().writeBinary(doc));
