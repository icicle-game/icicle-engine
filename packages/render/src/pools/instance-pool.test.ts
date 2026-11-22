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
});
