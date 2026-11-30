import { expect, test } from "vitest";
import { RangeAllocator } from "./range-allocator.ts";

/** A repeatable stream of whole numbers below `n`. */
function randomBelow(seed: number): (n: number) => number {
  let state = seed;
  return (n) => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
    return Math.floor((state / 2 ** 32) * n);
  };
}

/** The first run of `count` free units in `taken`, trying the lowest first. */
function lowestRun(taken: readonly boolean[], count: number): number {
  for (let at = 0; at + count <= taken.length; at++) {
    if (!taken.slice(at, at + count).includes(true)) return at;
  }
  return -1;
}

test("a range takes the lowest free run that holds it, and the end when none does", () => {
  const space = new RangeAllocator();
  expect([space.allocate(4), space.allocate(3), space.allocate(4)]).toEqual([0, 4, 7]);
  space.free(4, 3);
  space.free(0, 2);
  expect(space.allocate(3)).toBe(4);
  expect(space.allocate(1)).toBe(0);
  expect(space.allocate(2)).toBe(11);
  expect([space.end, space.used]).toEqual([13, 12]);
});

test("freed neighbors merge on both sides", () => {
  const space = new RangeAllocator();
  for (let i = 0; i < 4; i++) space.allocate(2);
  space.free(0, 2);
  space.free(4, 2);
  expect(space.fit(6)).toBeUndefined();
  space.free(2, 2);
  expect(space.fit(6)).toBe(0);
});

test("room at the end is not joined with a new range, so what starts at `end` was never taken before", () => {
  const space = new RangeAllocator();
  space.allocate(10);
  space.free(6, 4);
  expect(space.largestFree(30)).toBe(24);
  expect(space.allocate(5)).toBe(10);
  expect(space.largestFree(30)).toBe(15);
});

test("extending the space frees the added units, which join a free run at the old end", () => {
  const space = new RangeAllocator();
  space.extendTo(8);
  expect(space.allocate(6)).toBe(0);
  expect(space.fit(4)).toBeUndefined();
  expect([space.endToFit(2), space.endToFit(4)]).toEqual([8, 10]);
  space.extendTo(16);
  expect([space.allocate(10), space.end, space.largestFree()]).toEqual([6, 16, 0]);
});

test("without merging, the range freed first is reused first and neighbors stay apart", () => {
  const space = new RangeAllocator({ merge: false });
  for (let i = 0; i < 4; i++) space.allocate(1);
  space.free(2, 1);
  space.free(1, 1);
  expect(space.allocate(2)).toBe(4);
  expect([space.allocate(1), space.allocate(1)]).toEqual([2, 1]);
});

test("an empty range takes no room and frees none", () => {
  const space = new RangeAllocator();
  space.allocate(4);
  space.free(0, 2);
  expect(space.fit(0)).toBe(4);
  expect(space.allocate(0)).toBe(4);
  space.free(3, 0);
  space.free(2, 2);
  expect([space.used, space.fit(4), space.endToFit(5)]).toEqual([0, 0, 5]);
});

test("random allocations and frees never overlap, always take the lowest run, and leave no fragments once all are freed", () => {
  for (let seed = 1; seed <= 20; seed++) {
    const below = randomBelow(seed);
    const space = new RangeAllocator();
    const taken: boolean[] = Array(64).fill(false);
    space.extendTo(taken.length);
    const live: { at: number; count: number }[] = [];
    for (let step = 0; step < 400; step++) {
      if (live.length > 0 && below(5) < 2) {
        const [range] = live.splice(below(live.length), 1) as [{ at: number; count: number }];
        space.free(range.at, range.count);
        taken.fill(false, range.at, range.at + range.count);
        continue;
      }
      const count = 1 + below(12);
      const at = lowestRun(taken, count);
      expect(space.fit(count)).toBe(at < 0 ? undefined : at);
      if (at < 0) continue;
      expect(space.allocate(count)).toBe(at);
      taken.fill(true, at, at + count);
      live.push({ at, count });
      expect(space.used).toBe(taken.filter(Boolean).length);
    }
    for (const { at, count } of live) space.free(at, count);
    expect([space.used, space.largestFree()]).toEqual([0, 64]);
  }
});
