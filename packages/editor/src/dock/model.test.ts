import { expect, test } from "vitest";
import {
  activate,
  closePanel,
  type DockNode,
  dragBoundary,
  dropZone,
  groupOf,
  layoutText,
  movePanel,
  openPanel,
  parseApplied,
  parseLayout,
  presetLayout,
  toggleMaximize,
  zonePreview,
} from "./model.ts";

/** Each group's id, Panels and active Panel, and each node's size, as nested arrays. */
const shape = (node: DockNode): unknown =>
  node.kind === "group"
    ? `${node.id}[${node.panels.join(",")}]*${node.active}@${node.size}`
    : { [node.axis]: node.children.map(shape), size: node.size };

test.each([
  // window, Hierarchy, bottom group, Inspector (ADR table)
  [1280, 720, 240, 180, 300],
  [1600, 900, 260, 216, 320],
  [2560, 1440, 300, 320, 380],
])(
  "the default Layout of a %ix%i window: Hierarchy %i, bottom group %i, Inspector %i",
  (w, h, hierarchy, bottom, inspector) => {
    const layout = presetLayout("default", w, h - 48 - 24 - 4);
    expect(shape(layout.root)).toEqual({
      row: [
        `hierarchy[hierarchy]*hierarchy@${hierarchy}`,
        {
          column: ["viewport[viewport,game]*viewport@0", `assets[assets,console]*assets@${bottom}`],
          size: 0,
        },
        `inspector[inspector]*inspector@${inspector}`,
      ],
      size: 0,
    });
    expect(layout.maximized).toBeNull();
  },
);

test.each([
  // window, bottom group: Default clamp(180, 0.26 H, 320), Animate clamp(240, 0.34 H, 400), VFX clamp(280, 0.45 H, 640)
  [1280, 720, 180, 240, 288],
  [1600, 900, 216, 280, 372],
  [2560, 1440, 320, 400, 612],
])(
  "the presets of a %ix%i window differ only in the bottom group: Default %i, Animate %i, VFX %i tall",
  (w, h, base, animate, vfx) => {
    const dockHeight = h - 48 - 24 - 4;
    const middle = (bottom: string) => ({
      row: [
        expect.stringMatching(/^hierarchy\[hierarchy\]\*hierarchy@/),
        { column: ["viewport[viewport,game]*viewport@0", bottom], size: 0 },
        expect.stringMatching(/^inspector\[inspector\]\*inspector@/),
      ],
      size: 0,
    });
    expect(shape(presetLayout("default", w, dockHeight).root)).toEqual(
      middle(`assets[assets,console]*assets@${base}`),
    );
    expect(shape(presetLayout("animate", w, dockHeight).root)).toEqual(
      middle(`timeline[timeline,assets,console]*timeline@${animate}`),
    );
    expect(shape(presetLayout("vfx", w, dockHeight).root)).toEqual(
      middle(`vfx-graph[vfx-graph,assets,console]*vfx-graph@${vfx}`),
    );
    const sides = (id: "default" | "animate" | "vfx") => {
      const root = presetLayout(id, w, dockHeight).root;
      return root.kind === "split" ? [root.children[0], root.children[2]] : [];
    };
    expect(sides("animate")).toEqual(sides("default"));
    expect(sides("vfx")).toEqual(sides("default"));
  },
);

const at1600 = () => presetLayout("default", 1600, 832);

test("closing a Panel drops its tab; a group left empty goes, and a split left with one child becomes it", () => {
  let layout = closePanel(at1600(), "assets");
  expect(groupOf(layout, "console")).toMatchObject({ panels: ["console"], active: "console" });
  layout = closePanel(layout, "console");
  expect(shape(layout.root)).toEqual({
    row: [
      "hierarchy[hierarchy]*hierarchy@260",
      "viewport[viewport,game]*viewport@0",
      "inspector[inspector]*inspector@320",
    ],
    size: 0,
  });
});

test("activating a Panel shows it in its group", () => {
  expect(groupOf(activate(at1600(), "game"), "game")?.active).toBe("game");
});

test("moving a Panel into a tab strip puts it at the index and shows it", () => {
  const layout = movePanel(at1600(), "inspector", { kind: "tabs", group: "viewport", index: 1 });
  expect(groupOf(layout, "inspector")).toMatchObject({
    id: "viewport",
    panels: ["viewport", "inspector", "game"],
    active: "inspector",
  });
  expect(groupOf(layout, "hierarchy")).toBeDefined();
  // Within its own strip it only reorders.
  const reordered = movePanel(at1600(), "viewport", { kind: "tabs", group: "viewport", index: 2 });
  expect(groupOf(reordered, "game")?.panels).toEqual(["game", "viewport"]);
});

test("moving a Panel to a side of a group splits that group: across the axis a new split, along it a sibling", () => {
  // The bottom of Hierarchy, in a row: a new column split of 832 = 414 + 4 + 414.
  let layout = movePanel(at1600(), "console", {
    kind: "split",
    group: "hierarchy",
    side: "bottom",
    size: 414,
    span: 832,
  });
  expect(shape(layout.root)).toMatchObject({
    row: [
      { column: ["hierarchy[hierarchy]*hierarchy@414", "console[console]*console@414"], size: 260 },
      { column: ["viewport[viewport,game]*viewport@0", "assets[assets]*assets@216"] },
      "inspector[inspector]*inspector@320",
    ],
  });
  // The left of Inspector, in the row it already sits in: a sibling taking from it.
  layout = movePanel(at1600(), "game", {
    kind: "split",
    group: "inspector",
    side: "left",
    size: 158,
    span: 320,
  });
  expect(shape(layout.root)).toMatchObject({
    row: [
      "hierarchy[hierarchy]*hierarchy@260",
      { column: ["viewport[viewport]*viewport@0", "assets[assets,console]*assets@216"] },
      "game[game]*game@158",
      "inspector[inspector]*inspector@158",
    ],
  });
});

test("moving a Panel to an edge of the Dock adds a column or row the whole Dock long", () => {
  const layout = movePanel(at1600(), "console", { kind: "edge", side: "bottom", size: 200 });
  expect(shape(layout.root)).toMatchObject({
    column: [
      { row: [expect.anything(), expect.anything(), expect.anything()] },
      "console[console]*console@200",
    ],
  });
});

test("moving a group's only Panel to its own side, or a Panel to where it is, changes nothing", () => {
  const layout = at1600();
  const target = {
    kind: "split",
    group: "hierarchy",
    side: "right",
    size: 100,
    span: 260,
  } as const;
  expect(movePanel(layout, "hierarchy", target)).toBe(layout);
});

test("a dragged boundary moves by the delta until a side reaches its minimum; the flexing side only takes up the rest", () => {
  // Sizes 260 | 1004 | 320 with minimums 200, 320, 260; the middle flexes.
  expect(dragBoundary([260, 1004, 320], [200, 320, 260], 0, 40)).toEqual([300, 964, 320]);
  expect(dragBoundary([260, 1004, 320], [200, 320, 260], 0, -100)).toEqual([200, 1064, 320]);
  expect(dragBoundary([260, 1004, 320], [200, 320, 260], 1, 100)).toEqual([260, 1064, 260]);
  expect(dragBoundary([260, 400, 320], [200, 320, 260], 0, 500)).toEqual([340, 320, 320]);
});

test("a Panel opens at its home: with a group already there, else as a new group in that place", () => {
  const home = {
    hierarchy: "left",
    inspector: "right",
    "theme-editor": "right",
    timeline: "bottom",
  } as const;
  const homeOf = (id: string) => home[id as keyof typeof home] ?? "center";
  let layout = openPanel(at1600(), "theme-editor", homeOf);
  expect(groupOf(layout, "theme-editor")).toMatchObject({
    id: "inspector",
    active: "theme-editor",
  });
  layout = openPanel(closePanel(at1600(), "hierarchy"), "hierarchy", homeOf);
  expect(shape(layout.root)).toMatchObject({
    row: ["hierarchy[hierarchy]*hierarchy@260", expect.anything(), expect.anything()],
  });
  layout = openPanel(closePanel(closePanel(at1600(), "assets"), "console"), "timeline", homeOf);
  expect(shape(layout.root)).toMatchObject({
    row: [
      expect.anything(),
      { column: ["viewport[viewport,game]*viewport@0", "timeline[timeline]*timeline@216"] },
      expect.anything(),
    ],
  });
  // An open Panel is only shown.
  expect(groupOf(openPanel(at1600(), "game", homeOf), "game")?.active).toBe("game");
});

test("maximizing a group fills the Dock with it until toggled back or the group goes", () => {
  const layout = toggleMaximize(at1600(), "assets");
  expect(layout.maximized).toBe("assets");
  expect(toggleMaximize(layout, "assets").maximized).toBeNull();
  expect(closePanel(closePanel(layout, "assets"), "console").maximized).toBeNull();
});

test("a Layout written to layout.toml reads back the same, at format version 3", () => {
  const layout = toggleMaximize(
    movePanel(at1600(), "console", { kind: "edge", side: "right", size: 280 }),
    "viewport",
  );
  const text = layoutText(layout);
  expect(text).toMatch(/^version = 3$/m);
  expect(parseLayout(text, () => true)).toEqual(layout);
});

test("layout.toml keeps the preset or Named Layout the Layout was applied from and whether it changed since; Default unchanged when it has neither", () => {
  const applied = { base: { kind: "named", id: "My Layout" }, modified: true } as const;
  expect(parseApplied(layoutText(at1600(), applied))).toEqual(applied);
  expect(parseApplied(layoutText(at1600()))).toEqual({
    base: { kind: "preset", id: "default" },
    modified: false,
  });
  const unknown = layoutText(at1600(), {
    base: { kind: "preset", id: "retired" },
    modified: false,
  });
  expect(parseApplied(unknown)).toEqual({
    base: { kind: "preset", id: "default" },
    modified: true,
  });
});

test("a layout.toml that does not parse, is of another version or has no Viewport reads as nothing; unknown Panels are left out", () => {
  const known = (id: string) => id !== "retired";
  expect(parseLayout("version = ", known)).toBeUndefined();
  expect(
    parseLayout(layoutText(at1600()).replace("version = 3", "version = 2"), known),
  ).toBeUndefined();
  expect(parseLayout(layoutText(closePanel(at1600(), "viewport")), known)).toBeUndefined();
  const withRetired = layoutText(
    movePanel(at1600(), "hierarchy", { kind: "tabs", group: "inspector", index: 1 }),
  ).replace('"hierarchy"', '"retired"');
  const read = parseLayout(withRetired, known);
  expect(read && groupOf(read, "inspector")?.panels).toEqual(["inspector"]);
});

test("drop zones: each edge band is a quarter of the island, 40 to 120 px, the middle joins its tabs", () => {
  const rect = { x: 0, y: 0, width: 400, height: 1000 };
  expect(dropZone(rect, [50, 500])).toBe("left");
  expect(dropZone(rect, [150, 500])).toBe("center");
  expect(dropZone(rect, [395, 500])).toBe("right");
  expect(dropZone(rect, [200, 110])).toBe("top");
  expect(dropZone(rect, [200, 130])).toBe("center");
  expect(dropZone({ x: 0, y: 0, width: 100, height: 100 }, [39, 50])).toBe("left");
  expect(dropZone({ x: 0, y: 0, width: 100, height: 100 }, [41, 50])).toBe("center");
});

test("the preview of a side drop is the half of the island the new group takes", () => {
  const rect = { x: 10, y: 20, width: 400, height: 300 };
  expect(zonePreview(rect, "left", 4)).toEqual({ x: 10, y: 20, width: 198, height: 300 });
  expect(zonePreview(rect, "bottom", 4)).toEqual({ x: 10, y: 172, width: 400, height: 148 });
  expect(zonePreview(rect, "center", 4)).toEqual(rect);
});
