import { InputModifier } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { createListSelection } from "./list.ts";
import { NO_SELECTION, type Selection } from "./selection.ts";

const { Shift: SHIFT, Control: CTRL } = InputModifier;

/** A list of rows a to e, with the Selection it keeps. */
function list(rows = ["a", "b", "c", "d", "e"]) {
  let selection: Selection = NO_SELECTION;
  const controller = createListSelection({
    rows: () => rows,
    get: () => selection,
    set: (next) => {
      selection = next;
    },
  });
  const click = (id: string | null, modifiers = 0) => {
    controller.press(id, modifiers);
    if (id !== null) controller.release(id, false);
  };
  return { controller, click, selection: () => selection };
}

test("a click replaces; Ctrl toggles; Shift selects the run from the anchor, Ctrl+Shift adds it", () => {
  const { click, selection } = list();
  click("b");
  expect(selection()).toEqual({ ids: ["b"], active: "b" });
  click("d", CTRL);
  expect(selection()).toEqual({ ids: ["b", "d"], active: "d" });
  // The Ctrl+click moved the anchor to d.
  click("b", SHIFT);
  expect(selection()).toEqual({ ids: ["d", "c", "b"], active: "b" });
  click("a", CTRL);
  click("b", CTRL);
  expect(selection()).toEqual({ ids: ["d", "c", "a"], active: "a" });
  // Removing the Active one makes the last one left Active.
  click("a", CTRL);
  expect(selection()).toEqual({ ids: ["d", "c"], active: "c" });
  click("e");
  click("c", CTRL | SHIFT);
  expect(selection()).toEqual({ ids: ["e", "d", "c"], active: "c" });
  click("a", CTRL | SHIFT);
  expect(selection()).toEqual({ ids: ["e", "d", "c", "b", "a"], active: "a" });
  click(null);
  expect(selection()).toEqual({ ids: [], active: null });
});

test("a run counts only the rows shown", () => {
  const { click, selection } = list(["a", "c", "e"]);
  click("a");
  click("e", SHIFT);
  expect(selection().ids).toEqual(["a", "c", "e"]);
});

test("a bare press on a selected row replaces only on a release without a drag", () => {
  const { controller, click, selection } = list();
  click("a");
  click("b", CTRL);
  controller.press("a", 0);
  controller.release("a", true);
  expect(selection().ids).toEqual(["a", "b"]);
  controller.press("a", 0);
  expect(selection().ids).toEqual(["a", "b"]);
  controller.release("a", false);
  expect(selection()).toEqual({ ids: ["a"], active: "a" });
});

test("arrows move and select, Shift extends from the anchor, Ctrl only moves; Space selects, Ctrl+Space toggles", () => {
  const { controller, click, selection } = list();
  const key = (key: string, focus: number, modifiers = 0) =>
    controller.key({ key, modifiers }, focus, 2);
  click("b");
  expect(key("ArrowDown", 1)).toBe(2);
  expect(selection()).toEqual({ ids: ["c"], active: "c" });
  expect(key("ArrowDown", 2, SHIFT)).toBe(3);
  expect(key("ArrowDown", 3, SHIFT)).toBe(4);
  expect(selection()).toEqual({ ids: ["c", "d", "e"], active: "e" });
  expect(key("ArrowUp", 4, CTRL)).toBe(3);
  expect(key("ArrowUp", 3, CTRL)).toBe(2);
  expect(key("ArrowUp", 2, CTRL)).toBe(1);
  expect(selection().ids).toEqual(["c", "d", "e"]);
  expect(key(" ", 1, CTRL)).toBe(1);
  expect(selection()).toEqual({ ids: ["c", "d", "e", "b"], active: "b" });
  expect(key(" ", 0)).toBe(0);
  expect(selection()).toEqual({ ids: ["a"], active: "a" });
  expect(key("End", 0, SHIFT)).toBe(4);
  expect(selection().ids).toEqual(["a", "b", "c", "d", "e"]);
  expect(key("PageUp", 4)).toBe(2);
  expect(key("Home", 2)).toBe(0);
  expect(key("ArrowUp", 0)).toBe(0);
  expect(selection()).toEqual({ ids: ["a"], active: "a" });
  expect(key("x", 0)).toBeUndefined();
});
