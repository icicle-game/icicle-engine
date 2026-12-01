import { expect, test } from "vitest";
import { random } from "./corpus.fixture.ts";
import { rowIds } from "./row-ids.ts";

/** The same by comparing every row with every other. */
function slowRowIds(rows: Int32Array, width: number) {
  const of = (row: number) => `${rows.subarray(row * width, (row + 1) * width)}`;
  const count = rows.length / width;
  const seen: string[] = [];
  const first: number[] = [];
  const ids = Array.from({ length: count }, (_, row) => {
    const at = seen.indexOf(of(row));
    if (at >= 0) return at;
    first.push(row);
    return seen.push(of(row)) - 1;
  });
  return { ids: Uint32Array.from(ids), first: Uint32Array.from(first) };
}

/** Rows of three with one hash, the last number of each chosen to make it so; every fifth repeats. */
function colliding(count: number): Int32Array {
  const next = random(count);
  const rows = new Int32Array(count * 3);
  for (let row = 0; row < count; row++) {
    const at = row * 3;
    if (row % 5 === 4) {
      rows.copyWithin(at, at - 9, at - 6);
      continue;
    }
    let hash = 0;
    for (let k = 0; k < 2; k++) {
      rows[at + k] = next();
      hash = Math.imul(hash ^ (rows[at + k] as number), 0x9e3779b1);
      hash ^= hash >>> 15;
    }
    rows[at + 2] = hash;
  }
  return rows;
}

test("rows are numbered in order of first appearance, whether or not they have one hash", () => {
  const next = random(5);
  const few = Int32Array.from({ length: 900 }, () => (next() % 5) - 2);
  for (const rows of [few, colliding(600), new Int32Array(0)]) {
    expect(rowIds(rows, 3)).toEqual(slowRowIds(rows, 3));
  }
});

test("rows with one hash are read no more often than sorting them takes", () => {
  const reads = (rows: Int32Array) => {
    let count = 0;
    const counted = new Proxy(rows, {
      get(target, key) {
        count++;
        return Reflect.get(target, key);
      },
    });
    rowIds(counted, 3);
    return count / (rows.length / 3);
  };
  const next = random(9);
  expect(reads(Int32Array.from({ length: 12_000 }, () => next()))).toBeLessThan(10);
  expect(reads(colliding(4000))).toBeLessThan(200);
});
