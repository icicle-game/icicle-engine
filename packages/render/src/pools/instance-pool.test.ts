import { expect, test } from "vitest";
import { InstancePool } from "./instance-pool.ts";

test("an Entity keeps its contiguous slots, and freed slots are reused", () => {
  const pool = new InstancePool();
  expect(pool.allocate(100, 1)).toBe(0);
  expect(pool.allocate(200, 3)).toBe(1);
  expect(pool.allocate(300, 1)).toBe(4);
  expect(pool.length).toBe(5);
  expect([0, 1, 2, 3, 4].map((s) => pool.entityOf(s))).toEqual([100, 200, 200, 200, 300]);
  expect(pool.slotsOf(200)).toEqual({ first: 1, count: 3 });

  pool.free(200);
  expect(pool.entityOf(2)).toBeUndefined();
  expect(pool.slotsOf(200)).toBeUndefined();
  // Too big for the hole, so it goes to the end; smaller ones fill the hole.
  expect(pool.allocate(400, 4)).toBe(5);
  expect(pool.allocate(500, 2)).toBe(1);
  expect(pool.allocate(600, 1)).toBe(3);
  expect(pool.entityOf(3)).toBe(600);
  expect(pool.slotsOf(100)).toEqual({ first: 0, count: 1 });
  expect(pool.length).toBe(9);
});

test("clustersByMaterial sums the Clusters of every record per Material, freed ones counting none", () => {
  const pool = new InstancePool();
  const record = (clusterCount: number, material: number) => ({
    world: Array(12).fill(0),
    bounds: [0, 0, 0, 1],
    firstCluster: 0,
    clusterCount,
    material,
    flags: 0,
    deformVertexBase: 0,
    staticVertexBase: 0,
    instanceData: 0,
  });
  pool.write(pool.allocate(100, 1), record(3, 0));
  const two = pool.allocate(200, 2);
  pool.write(two, record(4, 0));
  pool.write(two + 1, record(5, 2));
  expect(pool.clustersByMaterial()).toEqual(
    new Map([
      [0, 7],
      [2, 5],
    ]),
  );

  pool.free(200);
  expect(pool.clustersByMaterial()).toEqual(new Map([[0, 3]]));

  // Overwriting a slot's material or clusterCount updates totals incrementally.
  pool.write(0, record(5, 4));
  expect(pool.clustersByMaterial()).toEqual(new Map([[4, 5]]));
  pool.write(0, record(0, 4));
  expect(pool.clustersByMaterial()).toEqual(new Map());
});

test("writeWorld updates only the world matrix across an Entity's slots while keeping other fields", () => {
  const pool = new InstancePool();
  const first = pool.allocate(100, 2);
  pool.write(first, {
    world: [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3],
    bounds: [0, 0, 0, 5],
    firstCluster: 10,
    clusterCount: 4,
    material: 7,
    flags: 1,
    deformVertexBase: 11,
    staticVertexBase: 12,
    instanceData: 13,
  });
  pool.write(first + 1, {
    world: [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3],
    bounds: [0, 0, 0, 5],
    firstCluster: 14,
    clusterCount: 6,
    material: 8,
    flags: 1,
    deformVertexBase: 11,
    staticVertexBase: 12,
    instanceData: 13,
  });
  const next = new Float32Array([0, 0, 0, 0, 1, 0, 0, 9, 0, 1, 0, 8, 0, 0, 1, 7]);
  pool.writeWorld(first, 2, next, 4);
  // Material cluster counts and slot ownership remain intact.
  expect(pool.clustersByMaterial()).toEqual(
    new Map([
      [7, 4],
      [8, 6],
    ]),
  );
  expect(pool.slotsOf(100)).toEqual({ first, count: 2 });
});

test("clustersVersion increments only when a Material's Cluster total changes", () => {
  const pool = new InstancePool();
  const record = (clusterCount: number, material: number) => ({
    world: Array(12).fill(0),
    bounds: [0, 0, 0, 1],
    firstCluster: 0,
    clusterCount,
    material,
    flags: 0,
    deformVertexBase: 0,
    staticVertexBase: 0,
    instanceData: 0,
  });
  const v0 = pool.clustersVersion;
  const slot = pool.allocate(1, 1);
  pool.write(slot, record(3, 0));
  const v1 = pool.clustersVersion;
  expect(v1).toBeGreaterThan(v0);

  // Moving the instance or rewriting the same material/clusterCount does not bump clustersVersion.
  pool.writeWorld(slot, 1, [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3]);
  pool.write(slot, record(3, 0));
  expect(pool.clustersVersion).toBe(v1);

  // Changing material, clusterCount, or freeing bumps clustersVersion.
  pool.write(slot, record(3, 1));
  const v2 = pool.clustersVersion;
  expect(v2).toBeGreaterThan(v1);

  pool.free(1);
  expect(pool.clustersVersion).toBeGreaterThan(v2);
});

test("prevWorlds tracks each slot's previous-frame world matrix across birth, motion, stillness, and free", () => {
  const pool = new InstancePool();
  const worldAt = (x: number) => [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0];
  const rec = (x: number) => ({
    world: worldAt(x),
    bounds: [0, 0, 0, 1],
    firstCluster: 0,
    clusterCount: 3,
    leafClusterCount: 2,
    sdfId: 5,
    material: 0,
    flags: 0,
    deformVertexBase: 0,
    staticVertexBase: 0,
    instanceData: 0,
  });

  // Birth frame: prevWorld initializes to the birth world.
  pool.advancePrevWorlds();
  const s = pool.allocate(1, 1);
  pool.write(s, rec(1));
  expect(Array.from(pool.prevWorldOf(s))).toEqual(worldAt(1));

  // Frame 1: entity moves from x=1 to x=2; prevWorld stays x=1 for reprojection.
  pool.advancePrevWorlds();
  pool.writeWorld(s, 1, worldAt(2));
  expect(Array.from(pool.prevWorldOf(s))).toEqual(worldAt(1));

  // Frame 2: entity moves again from x=2 to x=5; prevWorld advances to x=2.
  pool.advancePrevWorlds();
  pool.writeWorld(s, 1, worldAt(5));
  expect(Array.from(pool.prevWorldOf(s))).toEqual(worldAt(2));

  // Frame 3: entity stays still at x=5; prevWorld catches up to x=5.
  pool.advancePrevWorlds();
  expect(Array.from(pool.prevWorldOf(s))).toEqual(worldAt(5));

  // Freeing zeroes prevWorld; reallocating the slot treats it as fresh again.
  pool.free(1);
  expect(Array.from(pool.prevWorldOf(s))).toEqual(Array(12).fill(0));
  pool.advancePrevWorlds();
  const s2 = pool.allocate(2, 1);
  expect(s2).toBe(s);
  pool.write(s2, rec(9));
  expect(Array.from(pool.prevWorldOf(s2))).toEqual(worldAt(9));
});
