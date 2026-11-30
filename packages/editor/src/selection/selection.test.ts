import { InputModifier } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { boxed, clicked, inverted, type Selection, selectionOf, withRemoved } from "./selection.ts";

const { Shift: SHIFT, Control: CTRL } = InputModifier;
const ab: Selection = { ids: ["a", "b"], active: "a" };

test("a Selection's Active Entity is the last one given unless it names another it holds", () => {
  expect(selectionOf(["a", "b", "a"])).toEqual({ ids: ["a", "b"], active: "b" });
  expect(selectionOf(["a", "b"], "a")).toEqual({ ids: ["a", "b"], active: "a" });
  expect(selectionOf(["a"], "z")).toEqual({ ids: ["a"], active: "a" });
  expect(selectionOf([])).toEqual({ ids: [], active: null });
});

test("removing the Active Entity makes the last one left Active", () => {
  expect(withRemoved({ ids: ["a", "b", "c"], active: "b" }, ["b"])).toEqual({
    ids: ["a", "c"],
    active: "c",
  });
  expect(withRemoved({ ids: ["a", "b", "c"], active: "a" }, ["c"])).toEqual({
    ids: ["a", "b"],
    active: "a",
  });
});

test("a Viewport click replaces, Shift adds or makes Active, Ctrl toggles; on nothing only a bare click clears", () => {
  expect(clicked(ab, "c", 0)).toEqual({ ids: ["c"], active: "c" });
  expect(clicked(ab, "c", SHIFT)).toEqual({ ids: ["a", "b", "c"], active: "c" });
  expect(clicked(ab, "b", SHIFT)).toEqual({ ids: ["a", "b"], active: "b" });
  expect(clicked(ab, "c", CTRL)).toEqual({ ids: ["a", "b", "c"], active: "c" });
  expect(clicked(ab, "a", CTRL)).toEqual({ ids: ["b"], active: "b" });
  expect(clicked(ab, null, 0)).toEqual({ ids: [], active: null });
  expect(clicked(ab, null, SHIFT)).toBe(ab);
  expect(clicked(ab, null, CTRL)).toBe(ab);
});

test("a box replaces, Shift adds, Ctrl subtracts, keeping the Active Entity while it stays selected", () => {
  expect(boxed(ab, ["c", "d"], 0)).toEqual({ ids: ["c", "d"], active: "c" });
  expect(boxed(ab, ["c", "a"], 0)).toEqual({ ids: ["c", "a"], active: "a" });
  expect(boxed(ab, ["c", "d"], SHIFT)).toEqual({ ids: ["a", "b", "c", "d"], active: "a" });
  expect(boxed(ab, ["a"], CTRL)).toEqual({ ids: ["b"], active: "b" });
  expect(boxed(ab, [], 0)).toEqual({ ids: [], active: null });
});

test("inverting selects every other one of all, the last of them Active", () => {
  expect(inverted(ab, ["a", "b", "c", "d"])).toEqual({ ids: ["c", "d"], active: "d" });
});
