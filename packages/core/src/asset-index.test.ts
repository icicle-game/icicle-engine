import { expect, test } from "vitest";
import { createAssetIndex } from "./asset-index.ts";

const X = "x111111111";
const Y = "y222222222";

test("the Asset Index finds a file by its id and an id by its file, also of two files that swap names", () => {
  const index = createAssetIndex();
  index.set([
    ["a.png", X],
    ["b.png", Y],
  ]);
  expect([index.idOf("a.png"), index.pathOf(X)]).toEqual([X, "a.png"]);
  index.set([
    ["a.png", Y],
    ["b.png", X],
  ]);
  expect([index.pathOf(X), index.pathOf(Y)]).toEqual(["b.png", "a.png"]);
  expect(index.duplicates()).toEqual([]);
});

test("an id two files hold when first seen is neither's, in whatever order, until one gives it up", () => {
  for (const order of [
    ["a.png", "b.png"],
    ["b.png", "a.png"],
  ]) {
    const index = createAssetIndex();
    index.set(order.map((path) => [path, X] as const));
    expect(index.pathOf(X)).toBeUndefined();
    expect(index.idOf("a.png")).toBeUndefined();
    expect(index.heldBy("a.png")).toBe(X);
    expect(index.holdersOf(X)).toEqual(["a.png", "b.png"]);
    expect(index.duplicates()).toEqual([X]);
    index.set([["a.png", undefined]]);
    expect(index.pathOf(X)).toBe("b.png");
    expect(index.duplicates()).toEqual([]);
  }
});

test("a file that comes to hold another's id is the copy, and takes it over once the first is gone", () => {
  const index = createAssetIndex();
  index.set([["b.png", X]]);
  index.set([
    ["a.png", X],
    ["c.png", X],
  ]);
  expect(index.pathOf(X)).toBe("b.png");
  expect([index.idOf("a.png"), index.idOf("b.png")]).toEqual([undefined, X]);
  expect(index.duplicates()).toEqual([X]);
  index.set([
    ["b.png", undefined],
    ["c.png", Y],
  ]);
  expect(index.pathOf(X)).toBe("a.png");
  expect(index.idOf("a.png")).toBe(X);
});

test("an id whose file is gone keeps where it was last, also through the cache's text", () => {
  const index = createAssetIndex();
  index.set([["a.png", X]]);
  index.set([
    ["a.png", undefined],
    ["c/a.png", X],
  ]);
  index.set([["c/a.png", undefined]]);
  expect(index.pathOf(X)).toBeUndefined();
  expect(index.lastPathOf(X)).toBe("c/a.png");
  expect(index.lostAt("c/a.png")).toBe(X);
  const next = createAssetIndex();
  next.recall(index.seenText());
  expect(next.lastPathOf(X)).toBe("c/a.png");
  expect(next.knows(X)).toBe(true);
});

test("the cache tells which of two files had their id first, and nothing the files contradict", () => {
  const index = createAssetIndex();
  index.set([
    ["b.png", X],
    ["a.png", X],
    ["y.png", Y],
  ]);
  index.recall(JSON.stringify({ [X]: "a.png", [Y]: "elsewhere.png", nonsense: "z" }));
  expect(index.pathOf(X)).toBe("a.png");
  expect(index.lastPathOf(Y)).toBe("y.png");
  for (const text of ["", "{", "[]", "null", "3", '{"x111111111": 3}']) {
    const bare = createAssetIndex();
    bare.recall(text);
    expect(bare.knows(X)).toBe(false);
  }
});
