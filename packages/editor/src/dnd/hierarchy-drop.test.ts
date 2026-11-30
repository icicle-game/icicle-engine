import { describe, expect, test } from "vitest";
import { type DropRow, hierarchyDrop, reparentOps } from "./hierarchy-drop.ts";

const row = (id: string, depth: number, more: Partial<DropRow> = {}): DropRow => ({
  id,
  depth,
  expanded: true,
  instance: false,
  derived: false,
  ...more,
});

/**
 * sun
 * crate
 *   lid
 *     hinge
 * floor
 */
const rows = [row("sun", 0), row("crate", 0), row("lid", 1), row("hinge", 2), row("floor", 0)];
const INDENT = 16;

describe("hierarchyDrop", () => {
  test("the top quarter of a row inserts before it, among its siblings", () => {
    expect(hierarchyDrop(rows, ["sun"], { row: 2, fy: 0.1, x: 40, indent: INDENT })).toEqual({
      kind: "line",
      parent: "crate",
      before: "lid",
      depth: 1,
      boundary: 2,
    });
  });

  test("the middle half of a row makes the dragged Entities its last children", () => {
    expect(hierarchyDrop(rows, ["sun"], { row: 4, fy: 0.5, x: 0, indent: INDENT })).toEqual({
      kind: "into",
      parent: "floor",
      row: 4,
    });
  });

  test("the bottom quarter of a row that shows its children inserts as its first child", () => {
    expect(hierarchyDrop(rows, ["sun"], { row: 1, fy: 0.9, x: 0, indent: INDENT })).toEqual({
      kind: "line",
      parent: "crate",
      before: "lid",
      depth: 1,
      boundary: 2,
    });
  });

  test("after the last child of a subtree the pointer's x picks the depth, out to any ancestor", () => {
    const at = (x: number) => hierarchyDrop(rows, ["sun"], { row: 3, fy: 0.9, x, indent: INDENT });
    expect(at(40)).toEqual({ kind: "line", parent: "lid", before: null, depth: 2, boundary: 4 });
    expect(at(20)).toEqual({ kind: "line", parent: "crate", before: null, depth: 1, boundary: 4 });
    expect(at(-30)).toEqual({ kind: "line", parent: null, before: "floor", depth: 0, boundary: 4 });
  });

  test("the bottom of a collapsed row inserts after it among its siblings", () => {
    const shown = [row("sun", 0), row("crate", 0, { expanded: false }), row("floor", 0)];
    expect(hierarchyDrop(shown, ["sun"], { row: 1, fy: 0.9, x: 40, indent: INDENT })).toEqual({
      kind: "line",
      parent: null,
      before: "floor",
      depth: 0,
      boundary: 2,
    });
  });

  test("the blank below the last row moves to the end of the roots", () => {
    expect(hierarchyDrop(rows, ["lid"], { row: 5, fy: 0.5, x: 40, indent: INDENT })).toEqual({
      kind: "line",
      parent: null,
      before: null,
      depth: 0,
      boundary: 5,
    });
  });

  test("a drop onto a dragged Entity or into its subtree is refused", () => {
    for (const fy of [0.1, 0.5, 0.9]) {
      expect(hierarchyDrop(rows, ["crate"], { row: 1, fy, x: 0, indent: INDENT })).toBeNull();
      expect(hierarchyDrop(rows, ["crate"], { row: 3, fy, x: 0, indent: INDENT })).toBeNull();
    }
  });

  test("a line goes before the next sibling that is not itself dragged", () => {
    expect(hierarchyDrop(rows, ["crate"], { row: 0, fy: 0.9, x: 0, indent: INDENT })).toMatchObject(
      {
        parent: null,
        before: "floor",
      },
    );
  });

  test("a Scene Instance and its subtree take no children", () => {
    const shown = [
      row("level", 0, { instance: true }),
      row("level/tree", 1, { derived: true }),
      row("level/rock", 1, { derived: true }),
      row("floor", 0),
    ];
    const at = (r: number, fy: number) =>
      hierarchyDrop(shown, ["floor"], { row: r, fy, x: 16, indent: INDENT });
    expect(at(0, 0.5)).toBeNull();
    expect(at(1, 0.5)).toBeNull();
    expect(at(2, 0.1)).toBeNull();
    expect(at(0, 0.1)).toMatchObject({ parent: null, before: "level" });
  });
});

describe("reparentOps", () => {
  test("reparents each dragged Entity in Hierarchy order, keeping its world placement unless asked not to", () => {
    const drop = { kind: "line", parent: "crate", before: "lid", depth: 1, boundary: 2 } as const;
    expect(reparentOps(["sun", "floor"], drop, true)).toEqual([
      { op: "reparent", entity: "sun", parent: "crate", before: "lid", keepWorldTransform: true },
      { op: "reparent", entity: "floor", parent: "crate", before: "lid", keepWorldTransform: true },
    ]);
    expect(reparentOps(["sun"], { kind: "into", parent: "floor", row: 4 }, false)).toEqual([
      { op: "reparent", entity: "sun", parent: "floor", before: null, keepWorldTransform: false },
    ]);
  });
});
