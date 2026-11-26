import { stringify } from "smol-toml";
import { expect, test } from "vitest";
import { defaultConsolePrefs } from "./console-log.ts";
import { defaultGameSettings } from "./game-view.ts";
import {
  defaultViewportLayout,
  parseLayout,
  serializeLayout,
  shownCells,
  splitTo,
} from "./layout.ts";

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
  stringify({ version: 2, panels: ids, dock: dock(), ...changes });

/** The same grid with the inspector popped out into a window of its own. */
const popped = () => ({
  ...dock(),
  panels: {
    ...dock().panels,
    inspector: { id: "inspector", contentComponent: "inspector", title: "Inspector" },
  },
  popoutGroups: [
    {
      data: { id: "3", views: ["inspector"], activeView: "inspector" },
      gridReferenceGroup: "2",
      position: { top: 120, left: 900.5, width: 320, height: 600 },
      url: "/__icicle/editor/popout.html",
    },
  ],
});

test("a saved layout reads back as it was written, with the panels there were", () => {
  const text = serializeLayout(ids, dock() as never);
  expect(parseLayout(text, ids)).toEqual({
    version: 2,
    panels: ids,
    dock: dock(),
    viewport: { split: 1, focused: 0, presets: ["perspective", "top", "front", "right"] },
    console: {
      levels: { debug: false, info: true, warn: true, error: true },
      collapse: true,
      clearOnPlay: true,
    },
    game: { size: "free", scale: "fit" },
  });
  // TOML, for a person reading the file.
  expect(text).toMatch(/^version = 2$/m);
});

test("groups popped out into windows of their own read back with their windows' places", () => {
  const text = serializeLayout(ids, popped() as never);
  expect(parseLayout(text, ids)?.dock).toEqual(popped());
});

test("a layout that cannot be restored as written reads as none", () => {
  const bad = dock();
  expect(parseLayout("{", ids)).toBeUndefined();
  expect(parseLayout(file({ version: 1 }), ids)).toBeUndefined();
  // The file of an Editor from before TOML.
  expect(
    parseLayout(JSON.stringify({ version: 2, panels: ids, dock: dock() }), ids),
  ).toBeUndefined();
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

const presets = ["perspective", "top", "front", "right"];

test("the viewport's split and focused cell read back as written; missing or not valid, they read as one cell, the first focused, and the Dock's layout still restores", () => {
  const text = serializeLayout(ids, dock() as never, {
    split: 4,
    focused: 2,
    presets: defaultViewportLayout.presets,
  });
  expect(parseLayout(text, ids)?.viewport).toEqual({ split: 4, focused: 2, presets });
  expect(parseLayout(file(), ids)?.viewport).toEqual({ split: 1, focused: 0, presets });
  for (const viewport of [
    { split: 3, focused: 0 },
    { split: 4, focused: 4 },
    { split: 2, focused: 2 },
    { split: 1, focused: 0.5 },
    "4",
    null,
  ]) {
    expect(parseLayout(file({ viewport }), ids)).toMatchObject({
      version: 2,
      panels: ids,
      dock: dock(),
      viewport: { split: 1, focused: 0, presets },
    });
  }
});

test("the Console's level toggles, folding and Clear on Play read back as written; missing or any of them not valid, all read as the defaults", () => {
  const written = {
    levels: { debug: true, info: false, warn: true, error: true },
    collapse: false,
    clearOnPlay: false,
  };
  const text = serializeLayout(ids, dock() as never, defaultViewportLayout, written);
  expect(parseLayout(text, ids)?.console).toEqual(written);
  expect(parseLayout(file(), ids)?.console).toEqual(defaultConsolePrefs);
  for (const console of [
    { ...written, levels: { debug: true, info: false, warn: true } },
    { ...written, levels: { ...written.levels, error: "yes" } },
    { ...written, collapse: 1 },
    { ...written, clearOnPlay: undefined },
    "all",
    null,
  ]) {
    const read = parseLayout(file({ console }), ids);
    expect(read?.console).toEqual(defaultConsolePrefs);
    expect(read?.dock).toEqual(dock());
  }
});

test("the Game view's size and scale read back as written; missing or either not valid, both read as free and fit", () => {
  for (const written of [
    { size: "1920x1080", scale: "2" },
    { size: "9:16", scale: "fit" },
    { size: "free", scale: "0.5" },
  ] as const) {
    const text = serializeLayout(
      ids,
      dock() as never,
      defaultViewportLayout,
      defaultConsolePrefs,
      written,
    );
    expect(parseLayout(text, ids)?.game).toEqual(written);
  }
  expect(parseLayout(file(), ids)?.game).toEqual(defaultGameSettings);
  for (const game of [
    { size: "1920x1080", scale: "3" },
    { size: "1920 x 1080", scale: "fit" },
    { size: "0x1080", scale: "fit" },
    { size: "16:0", scale: "fit" },
    { size: "123456x1", scale: "fit" },
    { size: "fixed", scale: "fit" },
    { size: 1920, scale: "fit" },
    { scale: "fit" },
    "free",
    null,
  ]) {
    const read = parseLayout(file({ game }), ids);
    expect(read?.game).toEqual(defaultGameSettings);
    expect(read?.dock).toEqual(dock());
  }
});

test("each cell's camera preset reads back as written; missing or not valid, the cells read as perspective, top, front and right", () => {
  const written = ["top", "perspective", "right", "right"] as const;
  const text = serializeLayout(ids, dock() as never, { split: 2, focused: 1, presets: written });
  expect(parseLayout(text, ids)?.viewport).toEqual({ split: 2, focused: 1, presets: written });
  for (const bad of [["top"], ["top", "top", "top", "left"], "top", null]) {
    expect(
      parseLayout(file({ viewport: { split: 2, focused: 1, presets: bad } }), ids)?.viewport,
    ).toEqual({
      split: 2,
      focused: 1,
      presets,
    });
  }
});

test("one cell shows the focused cell alone, two the first two side by side, four all of them", () => {
  expect(shownCells({ split: 1, focused: 2 })).toEqual([2]);
  expect(shownCells({ split: 2, focused: 1 })).toEqual([0, 1]);
  expect(shownCells({ split: 4, focused: 3 })).toEqual([0, 1, 2, 3]);
});

test("a split that no longer shows the focused cell focuses the first; one that does keeps the focus", () => {
  expect(splitTo({ ...defaultViewportLayout, split: 4, focused: 3 }, 2)).toEqual({
    ...defaultViewportLayout,
    split: 2,
    focused: 0,
  });
  expect(splitTo({ ...defaultViewportLayout, split: 4, focused: 1 }, 2)).toEqual({
    ...defaultViewportLayout,
    split: 2,
    focused: 1,
  });
  expect(splitTo({ ...defaultViewportLayout, split: 4, focused: 3 }, 1)).toEqual({
    ...defaultViewportLayout,
    split: 1,
    focused: 3,
  });
  expect(splitTo({ ...defaultViewportLayout, split: 1, focused: 2 }, 4)).toEqual({
    ...defaultViewportLayout,
    split: 4,
    focused: 2,
  });
});
