// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { expect, test } from "vitest";
import { bakeMesh } from "./bake-mesh.ts";
import { decodeOctahedral, encodeOctahedral } from "./outline-normals.ts";

// A hard-edged cube: 4 vertices of its own per face, so every corner position is split 3 ways.
function hardCube(): { positions: Float32Array; indices: Uint32Array; faceNormals: number[][] } {
  const positions: number[] = [];
  const indices: number[] = [];
  const faceNormals: number[][] = [];
  for (const axis of [0, 1, 2]) {
    for (const s of [1, -1]) {
      const n = [0, 0, 0];
      n[axis] = s;
      const base = positions.length / 3;
      for (const [a, b] of [
        [-1, -1],
        [1, -1],
        [1, 1],
        [-1, 1],
      ] as const) {
        const p = [0, 0, 0];
        p[axis] = s;
        p[(axis + 1) % 3] = a;
        p[(axis + 2) % 3] = b;
        positions.push(...p);
        faceNormals.push(n);
      }
      indices.push(
        ...(s > 0
          ? [base, base + 1, base + 2, base, base + 2, base + 3]
          : [base, base + 2, base + 1, base, base + 3, base + 2]),
      );
    }
  }
  return { positions: new Float32Array(positions), indices: new Uint32Array(indices), faceNormals };
}

test("vertices sharing a position share one Outline Normal that points out of every face there", async () => {
  const { positions, indices, faceNormals } = hardCube();
  const mesh = await bakeMesh(
    { positions, sections: [{ material: "m", indices }] },
    { outlineNormals: true },
  );
  const outline = mesh.outlineNormals!;
  expect(outline.length).toBe(24);

  const byPosition = new Map<string, number[]>();
  for (let v = 0; v < 24; v++) {
    const key = positions.subarray(v * 3, v * 3 + 3).join(",");
    byPosition.set(key, [...(byPosition.get(key) ?? []), v]);
  }
  expect(byPosition.size).toBe(8);
  for (const vertices of byPosition.values()) {
    expect(new Set(vertices.map((v) => outline[v])).size).toBe(1);
    const [x, y, z] = decodeOctahedral(outline[vertices[0]!]!);
    for (const v of vertices) {
      const [nx, ny, nz] = faceNormals[v]!;
      expect(x * nx! + y * ny! + z * nz!).toBeGreaterThan(0.4);
    }
  }
});

test("Outline Normals are absent unless asked for", async () => {
  const { positions, indices } = hardCube();
  const mesh = await bakeMesh({ positions, sections: [{ material: "m", indices }] });
  expect(mesh.outlineNormals).toBeUndefined();
});

test("octahedral encoding packs two snorm16 values, x in the low half, as unpack2x16snorm reads them", () => {
  expect(encodeOctahedral(1, 0, 0)).toBe(0x0000_7fff);
  expect(encodeOctahedral(0, 1, 0)).toBe(0x7fff_0000);
  expect(encodeOctahedral(-1, 0, 0)).toBe(0x0000_8001);
  expect(encodeOctahedral(0, 0, -1)).toBe(0x7fff_7fff);
});

test("octahedral decoding returns the encoded unit direction within 1e-4 radians", () => {
  const directions: [number, number, number][] = [];
  for (let i = 0; i < 500; i++) {
    // Fibonacci sphere: covers both hemispheres, including the folded lower one.
    const z = 1 - (2 * (i + 0.5)) / 500;
    const r = Math.sqrt(1 - z * z);
    const a = i * 2.399963229728653;
    directions.push([r * Math.cos(a), r * Math.sin(a), z]);
  }
  directions.push([0, 0, 1], [0, 0, -1], [1, 0, 0], [0, -1, 0], [-0.6, 0.8, 0]);

  for (const [x, y, z] of directions) {
    const [dx, dy, dz] = decodeOctahedral(encodeOctahedral(x, y, z));
    expect(Math.hypot(dx, dy, dz)).toBeCloseTo(1, 12);
    expect(Math.acos(Math.min(1, dx * x + dy * y + dz * z))).toBeLessThan(1e-4);
  }
});
