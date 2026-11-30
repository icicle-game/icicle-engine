import {
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  parseToml,
  tomlText,
} from "@icicle-engine/core";

export type DockAxis = "row" | "column";

/** A Panel group, drawn as one island: its Panels as tabs, one of them showing. */
export interface DockGroup {
  readonly kind: "group";
  readonly id: string;
  readonly panels: readonly string[];
  readonly active: string;
  /** Logical pixels along the parent split's axis; the flexing child ignores it. */
  readonly size: number;
}

/** Children side by side (`row`) or stacked (`column`), 4 px apart. */
export interface DockSplit {
  readonly kind: "split";
  readonly axis: DockAxis;
  readonly children: readonly DockNode[];
  readonly size: number;
}

export type DockNode = DockGroup | DockSplit;

/** The Dock: a tree of groups with pixel sizes, the one holding the Viewport taking what is left. */
export interface DockLayout {
  readonly root: DockNode;
  /** The id of the group that fills the Dock, if any. */
  readonly maximized: Nullable<string>;
}

/** The Panel whose group flexes: it is never closed. */
export const FLEX_PANEL = "viewport";

/** Logical pixels between islands (`island.gap`, the same in every Density). */
export const GAP = 4;

const clamp = (lo: number, v: number, hi: number) => Math.min(hi, Math.max(lo, v));
/** A multiple of 4. */
const by4 = (v: number) => Math.round(v / 4) * 4;

const group = (id: string, panels: readonly string[], size = 0): DockGroup => ({
  kind: "group",
  id,
  panels,
  active: panels[0] as string,
  size,
});

/** The built-in Named Layouts: the same columns, the bottom group's Panels and height their own. */
export const LAYOUT_PRESETS = ["default", "animate", "vfx"] as const;
export type LayoutPreset = (typeof LAYOUT_PRESETS)[number];

/** Each preset's bottom group, its first Panel showing, and its height: least, share of the Dock, most. */
const BOTTOM: Readonly<Record<LayoutPreset, readonly [readonly string[], number, number, number]>> =
  {
    default: [["assets", "console"], 180, 0.26, 320],
    animate: [["timeline", "assets", "console"], 240, 0.34, 400],
    vfx: [["vfx-graph", "assets", "console"], 280, 0.45, 640],
  };

/** The Default Layout: the `default` preset. */
export const defaultLayout = (width: number, dockHeight: number): DockLayout =>
  presetLayout("default", width, dockHeight);

/**
 * The preset `id` for a window `width` wide over a Dock `dockHeight` tall: Hierarchy left and
 * Inspector right at full height, Viewport and Game over the preset's bottom group in the middle.
 */
export function presetLayout(id: LayoutPreset, width: number, dockHeight: number): DockLayout {
  const [bottom, min, share, max] = BOTTOM[id];
  return {
    root: {
      kind: "split",
      axis: "row",
      size: 0,
      children: [
        group("hierarchy", ["hierarchy"], by4(clamp(240, 0.1625 * width, 300))),
        {
          kind: "split",
          axis: "column",
          size: 0,
          children: [
            group("viewport", ["viewport", "game"]),
            group(bottom[0] as string, bottom, by4(clamp(min, share * dockHeight, max))),
          ],
        },
        group("inspector", ["inspector"], by4(clamp(300, 0.2 * width, 380))),
      ],
    },
    maximized: null,
  };
}

/** Every group, in tree order: left to right, top to bottom. */
export function groupsOf(node: DockNode): DockGroup[] {
  return node.kind === "group" ? [node] : node.children.flatMap(groupsOf);
}

/** The group showing `panel` as a tab. */
export function groupOf(layout: DockLayout, panel: string): Optional<DockGroup> {
  return groupsOf(layout.root).find((g) => g.panels.includes(panel));
}

/** Whether `node` is the one that flexes among its siblings: it holds the Viewport, else it is last. */
export function flexes(node: DockNode, siblings: readonly DockNode[]): boolean {
  const holder = siblings.find((s) => groupsOf(s).some((g) => g.panels.includes(FLEX_PANEL)));
  return node === (holder ?? siblings[siblings.length - 1]);
}

/** Rebuilds the tree bottom-up with `f` applied to every group; `f` answering nothing removes it. */
function mapGroups(
  node: DockNode,
  f: (g: DockGroup) => Optional<DockGroup | DockNode>,
): Optional<DockNode> {
  if (node.kind === "group") return f(node);
  const children = node.children.flatMap((c) => mapGroups(c, f) ?? []);
  if (children.length === 0) return undefined;
  // A split left with one child becomes that child, at the split's size.
  if (children.length === 1) return { ...(children[0] as DockNode), size: node.size };
  // A child that became a split along the same axis joins this one.
  const flat = children.flatMap((c) =>
    c.kind === "split" && c.axis === node.axis && !node.children.includes(c) ? c.children : [c],
  );
  return { ...node, children: flat };
}

function withRoot(layout: DockLayout, root: Optional<DockNode>): DockLayout {
  if (!root) return layout;
  const ids = new Set(groupsOf(root).map((g) => g.id));
  const maximized =
    layout.maximized !== null && ids.has(layout.maximized) ? layout.maximized : null;
  return { root, maximized };
}

export function activate(layout: DockLayout, panel: string): DockLayout {
  return withRoot(
    layout,
    mapGroups(layout.root, (g) => (g.panels.includes(panel) ? { ...g, active: panel } : g)),
  );
}

export function closePanel(layout: DockLayout, panel: string): DockLayout {
  return withRoot(
    layout,
    mapGroups(layout.root, (g) => closeIn(g, panel)),
  );
}

export type DockSide = "left" | "right" | "top" | "bottom";

/** Where a moved Panel goes. */
export type DockTarget =
  /** Into a group's tab strip before the tab at `index`. */
  | { readonly kind: "tabs"; readonly group: string; readonly index: number }
  /** A new group of `size` on `side` of `group`, which is `span` long along that axis. */
  | {
      readonly kind: "split";
      readonly group: string;
      readonly side: DockSide;
      readonly size: number;
      readonly span: number;
    }
  /** A new group of `size` along the whole `side` of the Dock. */
  | { readonly kind: "edge"; readonly side: DockSide; readonly size: number };

const axisOf = (side: DockSide): DockAxis =>
  side === "left" || side === "right" ? "row" : "column";
const first = (side: DockSide) => side === "left" || side === "top";

/** An id for a new group of `panel` that no group has. */
function freshId(layout: DockLayout, panel: string): string {
  const ids = new Set(groupsOf(layout.root).map((g) => g.id));
  let id = panel;
  for (let n = 2; ids.has(id); n++) id = `${panel}-${n}`;
  return id;
}

/** `panel` moved to `to`; the same Layout when that changes nothing. */
export function movePanel(layout: DockLayout, panel: string, to: DockTarget): DockLayout {
  const from = groupOf(layout, panel);
  if (!from) return layout;
  if (to.kind === "tabs") {
    return withRoot(
      layout,
      mapGroups(layout.root, (g) => {
        if (g.id !== to.group) return closeIn(g, panel);
        const panels = g.panels.filter((p) => p !== panel);
        // Within its own strip the tabs after it move up one.
        const shift = from === g && g.panels.indexOf(panel) < to.index ? 1 : 0;
        const index = Math.min(to.index - shift, panels.length);
        return {
          ...g,
          panels: [...panels.slice(0, index), panel, ...panels.slice(index)],
          active: panel,
        };
      }),
    );
  }
  if (to.kind === "split" && from.id === to.group && from.panels.length === 1) return layout;
  const added = group(freshId(layout, panel), [panel], to.size);
  const axis = axisOf(to.side);
  const without = closePanel(layout, panel);
  if (to.kind === "edge") {
    const root = without.root;
    const children = first(to.side) ? [added, root] : [root, added];
    return withRoot(without, { kind: "split", axis, size: 0, children: flatten(axis, children) });
  }
  return withRoot(
    without,
    mapGroups(without.root, (g) => {
      if (g.id !== to.group) return g;
      const rest = { ...g, size: Math.max(0, to.span - to.size - GAP) };
      return {
        kind: "split",
        axis,
        size: g.size,
        children: first(to.side) ? [added, rest] : [rest, added],
      };
    }),
  );
}

/** `g` without `panel`, the tab after it showing if `panel` was; nothing once empty. */
function closeIn(g: DockGroup, panel: string): Optional<DockGroup> {
  if (!g.panels.includes(panel)) return g;
  const at = g.panels.indexOf(panel);
  const panels = g.panels.filter((p) => p !== panel);
  if (panels.length === 0) return undefined;
  const active =
    g.active === panel ? (panels[Math.min(at, panels.length - 1)] as string) : g.active;
  return { ...g, panels, active };
}

/** Children of a new split along `axis`, a child split along the same axis spread into it. */
function flatten(axis: DockAxis, children: readonly DockNode[]): DockNode[] {
  return children.flatMap((c) => (c.kind === "split" && c.axis === axis ? c.children : [c]));
}

/**
 * The sizes of a split's children with the boundary after child `boundary` moved by `delta`,
 * stopping where either neighbor reaches its minimum.
 */
export function dragBoundary(
  sizes: readonly number[],
  mins: readonly number[],
  boundary: number,
  delta: number,
): number[] {
  const a = sizes[boundary] ?? 0;
  const b = sizes[boundary + 1] ?? 0;
  const d = clamp((mins[boundary] ?? 0) - a, delta, b - (mins[boundary + 1] ?? 0));
  return sizes.map((s, i) => (i === boundary ? a + d : i === boundary + 1 ? b - d : s));
}

/** The split at `path` (child indices from the root) with its children's sizes set. */
export function setSizes(
  layout: DockLayout,
  path: readonly number[],
  sizes: readonly number[],
): DockLayout {
  const set = (node: DockNode, depth: number): DockNode => {
    if (node.kind === "group") return node;
    if (depth === path.length) {
      return {
        ...node,
        children: node.children.map((c, i) => ({ ...c, size: sizes[i] ?? c.size })),
      };
    }
    const at = path[depth];
    return { ...node, children: node.children.map((c, i) => (i === at ? set(c, depth + 1) : c)) };
  };
  return { ...layout, root: set(layout.root, 0) };
}

/** Where a Panel lives when it opens: the left or right column, the bottom group, or the middle. */
export type PanelHome = "left" | "right" | "bottom" | "center";

/** New groups' sizes when a Panel opens where no group of its home is. */
const HOME_SIZE = { left: 260, right: 320, bottom: 216 } as const;

/** `panel` shown: in its group when open, else at its home. */
export function openPanel(
  layout: DockLayout,
  panel: string,
  homeOf: (panel: string) => PanelHome,
): DockLayout {
  if (groupOf(layout, panel)) return activate(layout, panel);
  const home = homeOf(panel);
  const there = groupsOf(layout.root).find((g) => g.panels.some((p) => homeOf(p) === home));
  const viewport = groupOf(layout, FLEX_PANEL) as DockGroup;
  const target: DockTarget = there
    ? { kind: "tabs", group: there.id, index: there.panels.length }
    : home === "center"
      ? { kind: "tabs", group: viewport.id, index: viewport.panels.length }
      : home === "bottom"
        ? { kind: "split", group: viewport.id, side: "bottom", size: HOME_SIZE.bottom, span: 0 }
        : { kind: "edge", side: home, size: HOME_SIZE[home] };
  // Placing it needs a group to take it from: it starts as a tab of the Viewport's group.
  const placed = withRoot(
    layout,
    mapGroups(layout.root, (g) => (g === viewport ? { ...g, panels: [...g.panels, panel] } : g)),
  );
  return movePanel(placed, panel, target);
}

export function toggleMaximize(layout: DockLayout, groupId: string): DockLayout {
  return { ...layout, maximized: layout.maximized === groupId ? null : groupId };
}

export const LAYOUT_VERSION = 3;

/** What the current Layout was applied from, and whether it changed since. */
export interface AppliedLayout {
  /** A preset by id, or one of the user's Named Layouts by name. */
  readonly base: { readonly kind: "preset" | "named"; readonly id: string };
  readonly modified: boolean;
}

const DEFAULT_APPLIED: AppliedLayout = {
  base: { kind: "preset", id: "default" },
  modified: false,
};

/** A Layout as a TOML table: the format version, the maximized group and the tree. */
export function layoutDoc(layout: DockLayout): JsonObject {
  return {
    version: LAYOUT_VERSION,
    ...(layout.maximized !== null && { maximized: layout.maximized }),
    root: layout.root as unknown as JsonObject,
  };
}

/** `layout.toml`: the Layout's table and what it was applied from. */
export function layoutText(layout: DockLayout, applied: AppliedLayout = DEFAULT_APPLIED): string {
  return tomlText({ ...layoutDoc(layout), ...(applied as unknown as JsonObject) });
}

const parsed = (text: string): Optional<JsonObject> => {
  try {
    return parseToml(text);
  } catch {
    return undefined;
  }
};

/** What a `layout.toml` says its Layout was applied from; an unknown preset reads as Default changed. */
export function parseApplied(text: string): AppliedLayout {
  const doc = parsed(text);
  const base = doc?.base as Optional<JsonObject>;
  const id = typeof base?.id === "string" ? base.id : "";
  const known =
    base?.kind === "preset"
      ? (LAYOUT_PRESETS as readonly string[]).includes(id)
      : base?.kind === "named" && id !== "";
  if (!known) return { ...DEFAULT_APPLIED, modified: base !== undefined };
  return {
    base: { kind: base?.kind as "preset" | "named", id },
    modified: doc?.modified === true,
  };
}

/** The Layout of a `layout.toml`, without Panels `known` does not know; nothing when it is unusable. */
export function parseLayout(text: string, known: (panel: string) => boolean): Optional<DockLayout> {
  const doc = parsed(text);
  return doc && layoutOf(doc, known);
}

/** The Layout of a Layout's table, without Panels `known` does not know; nothing when it is unusable. */
export function layoutOf(doc: JsonObject, known: (panel: string) => boolean): Optional<DockLayout> {
  if (doc.version !== LAYOUT_VERSION) return undefined;
  const seen = new Set<string>();
  const node = (value: Optional<JsonValue>): Optional<DockNode> => {
    if (typeof value !== "object" || value === null || Array.isArray(value)) return undefined;
    const v = value as JsonObject;
    const size = typeof v.size === "number" && v.size >= 0 ? v.size : 0;
    if (v.kind === "group" && typeof v.id === "string" && Array.isArray(v.panels)) {
      const panels = v.panels.filter(
        (p): p is string => typeof p === "string" && known(p) && !seen.has(p),
      );
      for (const p of panels) seen.add(p);
      if (panels.length === 0) return undefined;
      const active =
        typeof v.active === "string" && panels.includes(v.active) ? v.active : panels[0];
      return { kind: "group", id: v.id, panels, active: active as string, size };
    }
    if (
      v.kind === "split" &&
      (v.axis === "row" || v.axis === "column") &&
      Array.isArray(v.children)
    ) {
      const children = v.children.flatMap((c) => node(c) ?? []);
      if (children.length === 0) return undefined;
      if (children.length === 1) return { ...(children[0] as DockNode), size };
      return { kind: "split", axis: v.axis, children, size };
    }
    return undefined;
  };
  const root = node(doc.root);
  if (!root || !seen.has(FLEX_PANEL)) return undefined;
  const ids = groupsOf(root).map((g) => g.id);
  if (new Set(ids).size !== ids.length) return undefined;
  const maximized =
    typeof doc.maximized === "string" && ids.includes(doc.maximized) ? doc.maximized : null;
  return { root, maximized };
}

export interface DockRect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

export type DockZone = DockSide | "center";

/** The drop zone of an island `rect` at `at`: edge bands a quarter of its size, 40 to 120 px. */
export function dropZone(rect: DockRect, [x, y]: readonly [number, number]): DockZone {
  const bandX = clamp(40, rect.width / 4, 120);
  const bandY = clamp(40, rect.height / 4, 120);
  const edges: [DockSide, number][] = [
    ["left", (x - rect.x) / bandX],
    ["right", (rect.x + rect.width - x) / bandX],
    ["top", (y - rect.y) / bandY],
    ["bottom", (rect.y + rect.height - y) / bandY],
  ];
  // In a corner both bands hold: the nearer edge, measured in band widths, wins.
  const [side, depth] = edges.reduce((a, b) => (b[1] < a[1] ? b : a));
  return depth < 1 ? side : "center";
}

/** The size a new group takes on a side of an island `span` long: half, less the gap. */
export const halfOf = (span: number, gap: number): number => Math.floor((span - gap) / 2);

/** What a drop in `zone` of an island `rect` covers once it lands. */
export function zonePreview(rect: DockRect, zone: DockZone, gap: number): DockRect {
  if (zone === "center") return rect;
  const row = axisOf(zone) === "row";
  const size = halfOf(row ? rect.width : rect.height, gap);
  return {
    x: zone === "right" ? rect.x + rect.width - size : rect.x,
    y: zone === "bottom" ? rect.y + rect.height - size : rect.y,
    width: row ? size : rect.width,
    height: row ? rect.height : size,
  };
}
