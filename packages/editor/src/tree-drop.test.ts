import type { Nullable } from "@icicle-engine/core/protocol-client";
import { expect, test } from "vitest";
import type { TreeEntity } from "./entity-tree.ts";
import { derived, dropAt, moveOps, reparentOps, takesChildren } from "./tree-drop.ts";

/**
 * Roots shelf, barrel, crate, kit: shelf > box > nail, crate > x, y, and kit a Scene Instance
 * whose part it made.
 */
const rows: TreeEntity[] = [
  { entity: 1, sceneId: "shelf", components: [] },
  { entity: 2, sceneId: "box", parent: 1, components: ["icicle.ChildOf"] },
  { entity: 3, sceneId: "nail", parent: 2, components: ["icicle.ChildOf"] },
  { entity: 4, sceneId: "barrel", components: [] },
  { entity: 5, sceneId: "crate", components: [] },
  { entity: 6, sceneId: "x", parent: 5, components: ["icicle.ChildOf"] },
  { entity: 7, sceneId: "y", parent: 5, components: ["icicle.ChildOf"] },
  { entity: 8, sceneId: "kit", components: ["icicle.SceneInstance"] },
  { entity: 9, sceneId: "kit/part", parent: 8, components: ["icicle.ChildOf"] },
];
const entities = new Map(rows.map((e) => [e.entity, e]));
const order = new Map(rows.map((e, i) => [e.entity, i]));
const by = (name: string) => rows.find((e) => e.sceneId === name) as TreeEntity;
const named = (...names: string[]) => names.map(by);
const moveTo = (entity: string, parent: Nullable<string>, before: Nullable<string>) => ({
  op: "reparent",
  entity,
  parent,
  before,
  keepWorldTransform: true,
});

test("an Entity under a Scene Instance is derived; it and the instance itself take no children", () => {
  expect(named("box", "kit", "kit/part").map((e) => derived(e, entities))).toEqual([
    false,
    false,
    true,
  ]);
  expect(named("box", "kit", "kit/part").map((e) => takesChildren(e, entities))).toEqual([
    true,
    false,
    false,
  ]);
});

test("a row's top quarter drops before it, its bottom quarter after it, its middle into it", () => {
  const view = { open: false, next: 5, takesChildren: true };
  expect(dropAt(by("barrel"), 4, 20, view)).toEqual({ parent: undefined, before: 4 });
  expect(dropAt(by("x"), 4, 20, { ...view, next: 7 })).toEqual({ parent: 5, before: 6 });
  expect(dropAt(by("barrel"), 16, 20, view)).toEqual({ parent: undefined, before: 5 });
  expect(dropAt(by("y"), 16, 20, { open: false, takesChildren: true })).toEqual({
    parent: 5,
    before: undefined,
  });
  expect(dropAt(by("barrel"), 10, 20, view)).toEqual({ into: 4 });
});

test("the bottom quarter of an open row showing children drops as its first child", () => {
  expect(dropAt(by("crate"), 16, 20, { open: true, firstChild: 6, takesChildren: true })).toEqual({
    parent: 5,
    before: 6,
  });
});

test("a row that takes no children drops before it on its top half and after it on its bottom half", () => {
  const view = { open: true, firstChild: 9, takesChildren: false };
  expect(dropAt(by("kit"), 9, 20, view)).toEqual({ parent: undefined, before: 8 });
  expect(dropAt(by("kit"), 11, 20, view)).toEqual({ parent: undefined, before: undefined });
});

test("a drop moves the topmost of the rows dragged, in the order they show, keeping their world placement", () => {
  expect(reparentOps(named("shelf", "nail"), { parent: 5, before: 7 }, entities, order)).toEqual([
    moveTo("shelf", "crate", "y"),
  ]);
  expect(reparentOps(named("y", "barrel"), { into: 1 }, entities, order)).toEqual([
    moveTo("barrel", "shelf", null),
    moveTo("y", "shelf", null),
  ]);
  expect(
    reparentOps(named("box"), { parent: undefined, before: undefined }, entities, order),
  ).toEqual([moveTo("box", null, null)]);
});

test("a drop before a row that is itself dragged goes before the next sibling not dragged", () => {
  expect(reparentOps(named("x", "barrel"), { parent: 5, before: 6 }, entities, order)).toEqual([
    moveTo("barrel", "crate", "y"),
    moveTo("x", "crate", "y"),
  ]);
});

test("a drop into the dragged rows' own subtree, or that changes nothing, moves nothing", () => {
  expect(reparentOps(named("shelf"), { into: 3 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("shelf"), { parent: 2, before: 3 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("shelf"), { into: 1 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("x"), { parent: 5, before: 7 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("y"), { into: 5 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("x", "y"), { parent: 5, before: 6 }, entities, order)).toBeUndefined();
});

test("a Scene Instance takes no drop into its subtree, and what it made does not move", () => {
  expect(reparentOps(named("barrel"), { into: 8 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("barrel"), { parent: 8, before: 9 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("kit/part"), { parent: 5, before: 6 }, entities, order)).toBeUndefined();
  expect(reparentOps(named("kit"), { parent: 5, before: 6 }, entities, order)).toEqual([
    moveTo("kit", "crate", "x"),
  ]);
});

test("moving up puts each group of selected siblings before the sibling above it", () => {
  expect(moveOps("up", named("y"), entities, order)).toEqual([moveTo("y", "crate", "x")]);
  expect(moveOps("up", named("y", "barrel"), entities, order)).toEqual([
    moveTo("barrel", null, "shelf"),
    moveTo("y", "crate", "x"),
  ]);
  expect(moveOps("up", named("x"), entities, order)).toBeUndefined();
  expect(moveOps("up", named("x", "y"), entities, order)).toBeUndefined();
  expect(moveOps("up", named("box"), entities, order)).toBeUndefined();
});

test("moving down puts each group after the sibling below it", () => {
  expect(moveOps("down", named("x"), entities, order)).toEqual([moveTo("x", "crate", null)]);
  expect(moveOps("down", named("shelf", "nail"), entities, order)).toEqual([
    moveTo("shelf", null, "crate"),
  ]);
  expect(moveOps("down", named("y"), entities, order)).toBeUndefined();
});

test("indenting makes each group the last children of the sibling above it, where that takes children", () => {
  expect(moveOps("indent", named("barrel"), entities, order)).toEqual([
    moveTo("barrel", "shelf", null),
  ]);
  expect(moveOps("indent", named("y"), entities, order)).toEqual([moveTo("y", "x", null)]);
  expect(moveOps("indent", named("shelf"), entities, order)).toBeUndefined();
  const afterKit = new Map([...entities, [10, { entity: 10, sceneId: "lamp", components: [] }]]);
  const lampLast = new Map([...order, [10, 9]]);
  expect(moveOps("indent", [{ entity: 10, sceneId: "lamp" }], afterKit, lampLast)).toBeUndefined();
});

test("outdenting puts each group right after its parent, among the parent's siblings", () => {
  expect(moveOps("outdent", named("box"), entities, order)).toEqual([
    moveTo("box", null, "barrel"),
  ]);
  expect(moveOps("outdent", named("nail"), entities, order)).toEqual([
    moveTo("nail", "shelf", null),
  ]);
  expect(moveOps("outdent", named("shelf"), entities, order)).toBeUndefined();
});

test("what a Scene Instance made does not move by keys either", () => {
  expect(moveOps("up", named("kit/part"), entities, order)).toBeUndefined();
  expect(moveOps("outdent", named("kit/part"), entities, order)).toBeUndefined();
});
