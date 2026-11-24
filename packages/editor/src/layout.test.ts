import { expect, test } from "vitest";
import { parseLayout, serializeLayout } from "./layout.ts";

const ids = ["viewport", "assets", "tree", "inspector"];

/** What dockview's toJSON gives for a viewport with the tree beside it. */
const dock = () => ({
  grid: {
    root: {
      type: "branch",
      data: [
        { type: "leaf", data: { id: "1", views: ["tree"], activeView: "tree" }, size: 240 },
        {
          type: "leaf",
          data: { id: "2", views: ["viewport"], activeView: "viewport" },
          size: 1040,
        },
      ],
      size: 800,
    },
    width: 1280,
    height: 800,
    orientation: "HORIZONTAL",
  },
  panels: {
    tree: { id: "tree", contentComponent: "tree", tabComponent: "tree", title: "Entities" },
    viewport: { id: "viewport", contentComponent: "viewport", title: "Viewport" },
  },
  activeGroup: "2",
});

const file = (changes: object = {}) =>
  JSON.stringify({ version: 1, panels: ids, dock: dock(), ...changes });

test("a saved layout reads back as it was written, with the panels there were", () => {
  const text = serializeLayout(ids, dock() as never);
  expect(parseLayout(text, ids)).toEqual({ version: 1, panels: ids, dock: dock() });
  // Indented, for a person reading the file.
  expect(text).toContain('\n  "version": 1');
});

test("a layout that cannot be restored as written reads as none", () => {
  const bad = dock();
  expect(parseLayout("{", ids)).toBeUndefined();
  expect(parseLayout(file({ version: 0 }), ids)).toBeUndefined();
  expect(parseLayout(file({ panels: "tree" }), ids)).toBeUndefined();
  expect(parseLayout(file({ dock: null }), ids)).toBeUndefined();
  expect(
    parseLayout(
      file({ dock: { ...bad, panels: { ...bad.panels, timeline: { id: "timeline" } } } }),
      ids,
    ),
  ).toBeUndefined();
  expect(
    parseLayout(
      file({
        dock: {
          ...bad,
          panels: { ...bad.panels, tree: { id: "tree", contentComponent: "assets" } },
        },
      }),
      ids,
    ),
  ).toBeUndefined();
  expect(
    parseLayout(file({ dock: { ...bad, panels: { tree: bad.panels.tree } } }), ids),
  ).toBeUndefined();
});

test("groups popped out into windows of their own are left out", () => {
  const popped = { ...dock(), popoutGroups: [{ data: { id: "3", views: [] } }] };
  expect(parseLayout(file({ dock: popped }), ids)?.dock).toEqual(dock());
});
