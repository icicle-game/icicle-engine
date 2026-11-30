import type { GpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { grownCapacity, storageRefusal } from "./growable-buffer.ts";

test("capacities short of what is needed double, or grow to just that when doubling is refused", () => {
  const capacity = { vertices: 100, clusters: 10 };
  const any = () => undefined;
  expect(grownCapacity(capacity, { vertices: 100, clusters: 10 }, any)).toBeUndefined();
  expect(grownCapacity(capacity, { vertices: 101, clusters: 3 }, any)).toEqual({
    vertices: 200,
    clusters: 10,
  });
  expect(grownCapacity(capacity, { vertices: 101, clusters: 25 }, any)).toEqual({
    vertices: 200,
    clusters: 25,
  });
  const atMost = (most: number) => (c: typeof capacity) =>
    c.vertices > most ? `${c.vertices} is more than ${most}.` : undefined;
  expect(grownCapacity(capacity, { vertices: 120, clusters: 12 }, atMost(150))).toEqual({
    vertices: 120,
    clusters: 12,
  });
  expect(() => grownCapacity(capacity, { vertices: 160, clusters: 12 }, atMost(150))).toThrow(
    new RangeError("160 is more than 150."),
  );
});

test("storage is refused past either device limit, and past the Residency Budget all together", () => {
  const session = (maxStorageBufferBindingSize: number, maxBufferSize: number) =>
    ({ device: { limits: { maxStorageBufferBindingSize, maxBufferSize } } }) as GpuSession;
  expect(storageRefusal(session(100, 100), "The pool", [100, 90])).toBeUndefined();
  expect(storageRefusal(session(100, 100), "The pool", [100, 90], 190)).toBeUndefined();
  expect(storageRefusal(session(99, 200), "The pool", [60, 100])).toBe(
    "The pool needs 100 bytes, more than the 99 the device allows a storage buffer.",
  );
  expect(storageRefusal(session(200, 99), "The pool", [60, 100])).toBe(
    "The pool needs 100 bytes, more than the 99 the device allows a storage buffer.",
  );
  expect(storageRefusal(session(100, 100), "The pool", [100, 90], 189)).toBe(
    "The pool needs 190 bytes, more than its Residency Budget of 189.",
  );
});
