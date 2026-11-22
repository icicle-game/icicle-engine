import { expect, test } from "vitest";
import { sortKey } from "./sort-key.ts";
import { SortedSprites } from "./sorted-sprites.ts";

test("slots sort by Sort Key, equal keys by slot, and segments cut only where the Draw Bucket changes", () => {
  const sorted = new SortedSprites();
  sorted.set(4, sortKey(0, 0, 2), 0);
  sorted.set(1, sortKey(0, 0, 2), 0);
  sorted.set(0, sortKey(1, 0, 0), 1);
  sorted.set(2, sortKey(0, 0, -1), 0);
  sorted.set(3, sortKey(0, 5, 0), 1);
  sorted.set(5, sortKey(2, 0, 0), 1);

  expect(sorted.update()).toBe(true);
  expect(sorted.slots).toEqual([2, 1, 4, 3, 0, 5]);
  expect(sorted.segments).toEqual([
    { first: 0, count: 3, bucket: 0 },
    { first: 3, count: 3, bucket: 1 },
  ]);
});

test("incremental updates give the same order and segments as sorting everything afresh", () => {
  let seed = 7;
  // Small ranges, so equal keys and bucket runs are common.
  const next = (n: number) => {
    seed = (seed * 1103515245 + 12345) % 2 ** 31;
    return seed % n;
  };
  const live = new Map<number, [ReturnType<typeof sortKey>, number]>();
  const incremental = new SortedSprites();
  for (let round = 0; round < 50; round++) {
    // Most rounds change a few slots; every tenth changes nearly all of them.
    const changes = round % 10 === 9 ? 200 : next(8);
    for (let c = 0; c < changes; c++) {
      const slot = next(64);
      if (next(5) === 0) {
        live.delete(slot);
        incremental.delete(slot);
      } else {
        const entry: [ReturnType<typeof sortKey>, number] = [
          sortKey(next(3), next(5) - 2, next(7) - 3),
          next(3),
        ];
        live.set(slot, entry);
        incremental.set(slot, ...entry);
      }
    }
    incremental.update();
    const fresh = new SortedSprites();
    for (const [slot, entry] of live) fresh.set(slot, ...entry);
    fresh.update();
    expect(incremental.slots).toEqual(fresh.slots);
    expect(incremental.segments).toEqual(fresh.segments);
  }
});

test("update reports a change only when a slot's key or Draw Bucket did change", () => {
  const sorted = new SortedSprites();
  sorted.set(0, sortKey(0, 0, 1), 0);
  sorted.set(1, sortKey(0, 0, 2), 0);
  sorted.update();

  sorted.set(0, sortKey(0, 0, 1), 0);
  sorted.delete(9);
  expect(sorted.update()).toBe(false);
  sorted.set(0, sortKey(0, 0, 1), 1);
  expect(sorted.update()).toBe(true);
  expect(sorted.segments).toEqual([
    { first: 0, count: 1, bucket: 1 },
    { first: 1, count: 1, bucket: 0 },
  ]);
  sorted.delete(0);
  expect(sorted.update()).toBe(true);
  expect(sorted.slots).toEqual([1]);
});
