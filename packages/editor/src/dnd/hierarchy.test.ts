import type { JsonValue } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { enUS } from "../i18n/en-US/index.ts";
import { hierarchyDnd } from "./hierarchy.ts";
import type { DropRow } from "./hierarchy-drop.ts";
import { assetsPayload, entitiesPayload } from "./payloads.ts";

const row = (id: string, depth: number): DropRow => ({
  id,
  depth,
  expanded: true,
  instance: false,
  derived: false,
});
const ROW = 24;

/** A Hierarchy of rows 24 px tall from y = 0, indented 16 px a depth, with what its drops ran. */
function hierarchy(selected: string[] = [], assets?: () => boolean) {
  const ran: [string, JsonValue][] = [];
  let shift = false;
  let copy = false;
  const rows = [row("sun", 0), row("crate", 0), row("lid", 1)];
  const dnd = hierarchyDnd({
    rows: () => rows,
    pointer: ([x, y]) => ({
      row: Math.min(rows.length, Math.floor(y / ROW)),
      fy: (y % ROW) / ROW,
      x,
      indent: 16,
    }),
    selection: () => selected,
    select: (ids) => selected.splice(0, selected.length, ...ids),
    shift: () => shift,
    copy: () => copy,
    run: async (id, args) => {
      ran.push([id, args]);
      return { ok: true };
    },
    group: async (label, body) => {
      const grouped = (id: string, args: JsonValue) => {
        ran.push([`${label(enUS)}: ${id}`, args]);
        return Promise.resolve({ ok: true as const });
      };
      await body(grouped);
    },
    assets,
  });
  return { dnd, ran, selected, holdShift: () => (shift = true), holdCtrl: () => (copy = true) };
}

test("dragging a row that is not selected selects it first and drags it alone", () => {
  const { dnd, selected } = hierarchy(["sun"]);
  expect(dnd.rowDrag(row("crate", 0), "crate")?.payload()).toEqual(
    entitiesPayload(["crate"], "crate"),
  );
  expect(selected).toEqual(["crate"]);
});

test("dragging a selected row drags the whole Selection", () => {
  const { dnd } = hierarchy(["sun", "lid"]);
  expect(dnd.rowDrag(row("lid", 1), "lid")?.payload()).toEqual(
    entitiesPayload(["sun", "lid"], "lid"),
  );
});

test("a row in a Scene Instance's subtree does not drag", () => {
  const { dnd } = hierarchy();
  expect(dnd.rowDrag({ ...row("level/tree", 1), derived: true }, "tree")).toBeUndefined();
});

test("a drop of Entities answers its insertion line and moves them there, keeping world placement unless Shift is held", async () => {
  const { dnd, ran, holdShift } = hierarchy(["sun"]);
  const sun = entitiesPayload(["sun"], "sun");
  // The top quarter of lid.
  expect(dnd.listDrop.accept(sun, [40, 50])).toEqual({
    effect: "move",
    feedback: { kind: "line", parent: "crate", before: "lid", depth: 1, boundary: 2 },
  });
  expect(dnd.listDrop.accept(sun, [40, 12])).toBeUndefined();
  dnd.listDrop.onDrop(sun, [40, 50], "move");
  holdShift();
  dnd.listDrop.onDrop(sun, [40, 36], "move");
  await expect
    .poll(() => ran)
    .toEqual([
      ["entity.move-to", { parent: "crate", before: "lid", keepWorldTransform: true }],
      ["entity.move-to", { parent: "crate", before: null, keepWorldTransform: false }],
    ]);
});

test("a drop of Entities while Ctrl is held duplicates them and moves the copies, as one Undo Group", async () => {
  const { dnd, ran, holdCtrl } = hierarchy(["sun"]);
  holdCtrl();
  dnd.listDrop.onDrop(entitiesPayload(["sun"], "sun"), [40, 36], "move");
  await expect
    .poll(() => ran)
    .toEqual([
      ["Duplicate: entity.duplicate", null],
      ["Duplicate: entity.move-to", { parent: "crate", before: null, keepWorldTransform: true }],
    ]);
});

test("a drop of Assets places each one there, as one Undo Group", async () => {
  const { dnd, ran } = hierarchy();
  const rock = assetsPayload({ paths: ["models/rock.glb#scene"], kinds: ["icicle.scene"] }, "rock");
  expect(dnd.listDrop.accept(rock, [0, 36])).toMatchObject({ effect: "copy" });
  expect(
    dnd.listDrop.accept(
      assetsPayload({ paths: ["ui/moss.png"], kinds: ["icicle.texture"] }, "moss"),
      [0, 36],
    ),
  ).toBeUndefined();
  dnd.listDrop.onDrop(rock, [0, 36], "copy");
  await expect
    .poll(() => ran)
    .toEqual([
      [
        "Place Asset: assets.place",
        { path: "models/rock.glb#scene", parent: "crate", before: null },
      ],
    ]);
});

test("while the rows take no Assets, as while playing, an Asset drop is refused and Entities still move", () => {
  const { dnd } = hierarchy([], () => false);
  const rock = assetsPayload({ paths: ["models/rock.glb#scene"], kinds: ["icicle.scene"] }, "rock");
  expect(dnd.listDrop.accept(rock, [0, 36])).toBeUndefined();
  expect(dnd.listDrop.accept(entitiesPayload(["sun"], "sun"), [0, 36 + ROW / 2])).toMatchObject({
    effect: "move",
  });
});
