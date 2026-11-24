import { expect, test } from "vitest";
import type { TreeEntity } from "./entity-tree.ts";
import { derived, dropAt, takesChildren } from "./tree-drop.ts";

const shelf: TreeEntity = { entity: 1, components: [] };
const box: TreeEntity = { entity: 2, parent: 1, components: ["icicle.ChildOf"] };
const instance: TreeEntity = { entity: 3, components: ["icicle.SceneInstance"] };
const made: TreeEntity = { entity: 4, parent: 3, components: ["icicle.ChildOf"] };
const madeChild: TreeEntity = { entity: 5, parent: 4, components: ["icicle.ChildOf"] };
const entities = new Map([shelf, box, instance, made, madeChild].map((e) => [e.entity, e]));

test("an Entity under a Scene Instance is derived; it and the instance itself take no children", () => {
  expect([shelf, box, instance, made, madeChild].map((e) => derived(e, entities))).toEqual([
    false,
    false,
    false,
    true,
    true,
  ]);
  expect([shelf, box, instance, made, madeChild].map((e) => takesChildren(e, entities))).toEqual([
    true,
    true,
    false,
    false,
    false,
  ]);
});

test("the top quarter of a row goes before it, the bottom quarter after it, the middle into it", () => {
  const view = { open: false, next: 9, takesChildren: true };
  expect(dropAt(box, 4, 20, view)).toEqual({ parent: 1, before: 2 });
  expect(dropAt(box, 10, 20, view)).toEqual({ into: 2 });
  expect(dropAt(box, 16, 20, view)).toEqual({ parent: 1, before: 9 });
  expect(dropAt(shelf, 16, 20, { open: false, takesChildren: true })).toEqual({
    parent: undefined,
    before: undefined,
  });
});

test("the bottom of an open row with children shown goes first among them", () => {
  expect(dropAt(shelf, 16, 20, { open: true, firstChild: 2, takesChildren: true })).toEqual({
    parent: 1,
    before: 2,
  });
});

test("a row that takes no children splits in halves, before and after it", () => {
  const view = { open: false, next: 5, takesChildren: false };
  expect(dropAt(made, 9, 20, view)).toEqual({ parent: 3, before: 4 });
  expect(dropAt(made, 11, 20, view)).toEqual({ parent: 3, before: 5 });
});
