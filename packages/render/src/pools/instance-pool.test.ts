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
