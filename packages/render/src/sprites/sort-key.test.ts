import { expect, test } from "vitest";
import { sortKey } from "./sort-key.ts";

const hex = (key: { hi: number; lo: number }) =>
  [key.hi, key.lo].map((w) => w.toString(16).padStart(8, "0")).join(" ");

test("a Sort Key packs layer, order, projection and Sort Group order from high bits to low", () => {
  // Layer 1 | order 2 + 0x8000 | projection 1.0 as 0xbf800000 | Sort Group order 7.
  expect(hex(sortKey(1, 2, 1, 7))).toBe("018002bf 80000007");
  expect(hex(sortKey(0, -1, -1))).toBe("007fff40 7fffff00");
});

const ascending = (keys: { hi: number; lo: number }[]) => {
  const wide = keys.map((k) => (BigInt(k.hi) << 32n) | BigInt(k.lo));
  return wide.every((k, i) => i === 0 || k > (wide[i - 1] as bigint));
};

test("a higher field outranks every lower one, and negative orders and projections come first", () => {
  expect(
    ascending([
      sortKey(0, -32768, Infinity, 255),
      sortKey(0, -1, 1e30, 255),
      sortKey(0, 0, -Infinity, 255),
      sortKey(0, 0, -2.5, 255),
      sortKey(0, 0, -1e-30, 255),
      sortKey(0, 0, 0, 0),
      sortKey(0, 0, 0, 1),
      sortKey(0, 0, 1e-30, 0),
      sortKey(0, 0, 2.5, 0),
      sortKey(0, 1, -Infinity, 0),
      sortKey(0, 32767, Infinity, 255),
      sortKey(1, -32768, -Infinity, 0),
    ]),
  ).toBe(true);
});

test("out-of-range fields clamp to their ends, and -0 and NaN projections read as 0", () => {
  expect(sortKey(300, 40000, 1, 999)).toEqual(sortKey(255, 32767, 1, 255));
  expect(sortKey(-5, -40000, 1, -3)).toEqual(sortKey(0, -32768, 1, 0));
  expect(sortKey(0, 0, -0)).toEqual(sortKey(0, 0, 0));
  expect(sortKey(0, 0, Number.NaN)).toEqual(sortKey(0, 0, 0));
});
