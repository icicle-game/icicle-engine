import { expect, test } from "vitest";
import type { TreeEntity } from "./entity-tree.ts";
import { renderHiding } from "./render-hiding.ts";

/** `shelf`(1) > `box`(2) > #3 (no Scene Id), and `barrel`(4) beside the shelf. */
const entities = new Map<number, TreeEntity>(
  [
    { entity: 1, sceneId: "shelf", components: [] },
    { entity: 2, sceneId: "box", parent: 1, components: [] },
    { entity: 3, parent: 2, components: [] },
    { entity: 4, sceneId: "barrel", components: [] },
  ].map((e) => [e.entity, e]),
);
const at = (entity: number) => entities.get(entity) as TreeEntity;
const hows = (h: ReturnType<typeof renderHiding>) =>
  [1, 2, 3, 4].map((e) => h.hiddenBy(at(e), entities));

test("hiding an Entity hides its subtree, which the render.set_hidden params list", () => {
  const h = renderHiding();
  expect(h.setHiddenParams(entities)).toEqual({ entities: [] });
  h.toggle("box");
  expect(hows(h)).toEqual([undefined, "self", "ancestor", undefined]);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [2, 3] });
  h.toggle("box");
  expect(h.setHiddenParams(entities)).toEqual({ entities: [] });
});

test("isolating draws only the isolated subtree, less what is hidden within it", () => {
  const h = renderHiding();
  h.toggle(3);
  h.isolate(["shelf"]);
  expect(hows(h)).toEqual([undefined, undefined, "self", "isolation"]);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [1, 2], only: true });
  h.isolate(undefined);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [3] });
});

test("references the tree no longer has are dropped from the render.set_hidden params", () => {
  const h = renderHiding();
  h.toggle("gone");
  h.toggle(99);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [] });
  h.isolate(["gone"]);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [], only: true });
});

test("show all clears what is hidden and the isolation", () => {
  const h = renderHiding();
  h.toggle("barrel");
  h.isolate(["box"]);
  h.showAll();
  expect(h.hidden().size).toBe(0);
  expect(h.isolated()).toBeUndefined();
  expect(h.setHiddenParams(entities)).toEqual({ entities: [] });
});

test("isolating several Entities draws each one's subtree", () => {
  const h = renderHiding();
  h.isolate(["box", "barrel"]);
  expect([...(h.isolated() ?? [])]).toEqual(["box", "barrel"]);
  expect(hows(h)).toEqual(["isolation", undefined, undefined, undefined]);
  expect(h.setHiddenParams(entities)).toEqual({ entities: [2, 3, 4], only: true });
});
