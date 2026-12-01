import { readFileSync } from "node:fs";
import { describe, expect, test } from "vitest";
import { bumps, type CorpusMesh, hardMeshes, random, sphere } from "./corpus.fixture.ts";
import { copyIn, type ImportWasm } from "./import-wasm.ts";

// The same sources as the wasm that ships, built to count what they do.
const url = new URL("../test/icicle-import-counted.wasm", import.meta.url);
const counted = new WebAssembly.Module(readFileSync(url));

/** The steps a bake takes, none of which depends on the machine. */
function bakeWork({ positions, indices, uvs }: CorpusMesh, resolution = 32): number {
  const { exports } = new WebAssembly.Instance(counted, {});
  const wasm = exports as unknown as ImportWasm & { work(): number };
  const [at = 0, indicesAt = 0, uvsAt = 0] = [positions, indices, uvs].map((a) => copyIn(wasm, a));
  const uvCount = (uvs?.length ?? 0) / 2;
  wasm.sdf_bake(at, positions.length / 3, indicesAt, indices.length, uvsAt, uvCount, resolution);
  return wasm.work();
}

const ball = (triangles: number): CorpusMesh => {
  const rings = Math.round(Math.sqrt(triangles / 4));
  return sphere(rings, rings * 2, bumps);
};

/** A Mesh of `vertices` vertices, `edges` of whose edges have the same place in a table of 2^18. */
function collidingEdges(vertices: number, edges: number): CorpusMesh {
  const next = random(vertices);
  const indices = Array.from({ length: vertices }, (_, v) => v);
  const multiplier = 0x9e3779b97f4a7c15n;
  const mask = (1n << 18n) - 1n;
  // The inverse of the multiplier, modulo 2^64.
  let inverse = 1n;
  for (let i = 0; i < 6; i++) inverse = BigInt.asUintN(64, inverse * (2n - multiplier * inverse));
  for (let b = 1; indices.length < vertices + edges * 3 && b < vertices; b++) {
    // The hash of the edge from a to b is (a << 32 | b) * multiplier, its upper half xored into its lower.
    const product = BigInt.asUintN(64, BigInt(b) * multiplier);
    const upper = (product & 0xffffffffn) - (product >> 32n);
    const a = Number(BigInt.asUintN(64, upper * inverse) & mask);
    if (a < b) indices.push(a, b, next() % vertices);
  }
  return {
    positions: Float32Array.from({ length: vertices * 3 }, () => next() / 2 ** 28),
    indices: Uint32Array.from(indices),
  };
}

test("edges that all have one hash are told apart no slower than by sorting them", () => {
  const mesh = collidingEdges(120_000, 10_000);
  const triangles = mesh.indices.length / 3;
  expect(triangles).toBeGreaterThan(49_000);
  expect(bakeWork(mesh, 4) / triangles).toBeLessThan(200);
});

describe("a Mesh SDF takes at most 4 times the work of a ball of as many triangles", () => {
  const work = bakeWork(ball(4000));
  test.each(Object.entries(hardMeshes(4000)))("%s", (_, mesh) => {
    expect(bakeWork(mesh) / work).toBeLessThan(4);
  });
});

test("a Mesh SDF far from the origin takes the work of one at the origin", () => {
  const { positions, indices } = ball(40_000);
  const moved = (offset: number) => ({
    positions: positions.map((v, i) => v * 20 + (i % 3 ? 0 : offset)),
    indices,
  });
  expect(bakeWork(moved(5e6)) / bakeWork(moved(0))).toBeLessThan(1.2);
});
