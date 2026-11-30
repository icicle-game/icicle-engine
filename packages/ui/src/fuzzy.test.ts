import { expect, test } from "vitest";
import { fuzzyMatch } from "./fuzzy.ts";

test("a query matches as a case-insensitive subsequence, scoring word starts, the string start and gaps", () => {
  // S: 1 + 8 word start + 4 string start; s: 1 + 8 word start - 3 for the four skipped.
  expect(fuzzyMatch("ss", "Save Scene")).toEqual({ score: 19, positions: [0, 5] });
  expect(fuzzyMatch("xyz", "Save Scene")).toBeUndefined();
  expect(fuzzyMatch("sx", "Save Scene")).toBeUndefined();
});

test("the best-scoring positions win over the first ones", () => {
  // M at 0, then the word start S at 5 (19) rather than the s at 2 right after (13).
  expect(fuzzyMatch("ms", "Mesh Settings")).toEqual({ score: 19, positions: [0, 5] });
});

test("an uppercase letter after a lowercase one starts a word, and adjacent hits add up", () => {
  // U: 1 + 8 - 3 before it; i: 1 + 5 adjacent + 1 exact case.
  expect(fuzzyMatch("ui", "setUiScale")).toEqual({ score: 13, positions: [3, 4] });
  // 1 + 8 word start + 1 exact case, and each character before the first hit costs 1, at most 5.
  expect(fuzzyMatch("s", "xxxxxxxx.s")?.score).toBe(5);
});

test("the exact case scores one more", () => {
  expect(fuzzyMatch("S", "Save")?.score).toBe(14);
  expect(fuzzyMatch("s", "Save")?.score).toBe(13);
});

test("each word of the query must match, in any order, and the scores add up", () => {
  const save = fuzzyMatch("save", "File: Save Scene");
  const scene = fuzzyMatch("scene", "File: Save Scene");
  expect(fuzzyMatch("scene save", "File: Save Scene")).toEqual({
    score: (save?.score ?? 0) + (scene?.score ?? 0),
    positions: [6, 7, 8, 9, 11, 12, 13, 14, 15],
  });
  expect(fuzzyMatch("save xyz", "File: Save Scene")).toBeUndefined();
  expect(fuzzyMatch("  ", "File: Save Scene")).toEqual({ score: 0, positions: [] });
});
