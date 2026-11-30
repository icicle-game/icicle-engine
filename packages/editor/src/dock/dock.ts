import { type JsonValue, type Nullable, type Optional, schema } from "@icicle-engine/core";
import {
  type IconName,
  icon,
  type LaidOutUiNode,
  type UiColor,
  type UiDragPayload,
  type UiInputModality,
  type UiInteractionController,
  type UiKeyEvent,
  type UiNode,
  type UiTooltip,
  type UiTree,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { CommandRegistry } from "../commands/registry.ts";
import { tabOf, tabPayload } from "../dnd/payloads.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import { type PanelSpec, placeholder } from "../panels.ts";
import {
  type AppliedLayout,
  activate,
  closePanel,
  type DockAxis,
  type DockGroup,
  type DockLayout,
  type DockNode,
  type DockRect,
  type DockSide,
  type DockTarget,
  dragBoundary,
  dropZone,
  FLEX_PANEL,
  flexes,
  GAP,
  groupOf,
  groupsOf,
  halfOf,
  type LayoutPreset,
  layoutText,
  movePanel,
  openPanel,
  parseApplied,
  parseLayout,
  presetLayout,
  setSizes,
  toggleMaximize,
  zonePreview,
} from "./model.ts";

/** Where the Project's current Layout is kept: `.icicle/editor/layout.toml`. */
export interface LayoutStore {
  /** The file's text; nothing when there is none. */
  read(): Promise<Optional<string>>;
  write(text: string): Promise<void>;
}

export interface DockOptions {
  readonly panels: readonly PanelSpec[];
  readonly store?: Optional<LayoutStore>;
  /** The Editor's UI, once started. */
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  /** Builds the UI again from the current state. */
  readonly rebuild: () => void;
  /** Shows a receipt in the status bar. */
  readonly status: (receipt: (msg: Messages) => string) => void;
  /** Asks for another frame, such as to focus a Panel once its island is laid out. */
  readonly requestFrame: () => void;
  /** Opens the tabs' context menus and the tab strips' menus. */
  readonly menus: Pick<Menus, "open" | "button">;
}

const CLEAR: UiColor = [0, 0, 0, 0];
/** The sides `panel.move-to` docks a Panel on beside a group, and how its Quick Pick names each. */
const SIDES: readonly DockSide[] = ["left", "right", "top", "bottom"];
const BESIDE: Readonly<
  Record<DockSide, (m: Messages) => (args: { readonly group: string }) => string>
> = {
  left: (m) => m.dock.moveLeftOf,
  right: (m) => m.dock.moveRightOf,
  top: (m) => m.dock.moveAbove,
  bottom: (m) => m.dock.moveBelow,
};

/** Logical pixels from the Dock's edge in which a drop splits the whole Dock. */
const EDGE_BAND = 24;
/** Logical pixels an arrow key moves a focused splitter. */
const KEY_STEP = 8;
/** How long the Layout stays unchanged before it is written. */
const SAVE_DELAY_MS = 500;
/** How long the pointer rests on a splitter before its line shows. */
const SPLITTER_HOVER_MS = 150;

/** What a drop over the Dock does, and what it draws meanwhile, in window logical pixels. */
interface DockDrop {
  readonly target: DockTarget;
  readonly preview:
    | { readonly rect: readonly [number, number, number, number] }
    | { readonly line: readonly [number, number, number] };
}

const rectOf = (e: LaidOutUiNode): DockRect => ({
  x: e.x,
  y: e.y,
  width: e.width,
  height: e.height,
});
const within = (r: DockRect, [x, y]: readonly [number, number]) =>
  x >= r.x && y >= r.y && x < r.x + r.width && y < r.y + r.height;
const by4 = (v: number) => Math.round(v / 4) * 4;
const fill = (ui: UiNode): UiNode => ({
  ...ui,
  style: { ...ui.style, flexGrow: 1, flexBasis: 0, minWidth: 0 },
});

/**
 * The Dock: Panel groups drawn as islands with tab strips, the splitters between them, re-docking
 * by dragging a tab, maximizing a group, and the Layout kept in the Project's `layout.toml`.
 */
export function createDock(options: DockOptions) {
  const { panels, store } = options;
  const spec = (id: string) => panels.find((p) => p.id === id);
  const homeOf = (id: string) => spec(id)?.home ?? "center";
  let layout: Optional<DockLayout>;
  /** Made for a window of unknown size: replaced once the size is known, unless changed first. */
  let provisional = false;
  let saving: Optional<ReturnType<typeof setTimeout>>;
  /** What the last build drew from the input state. */
  let drawn = "";
  /** The Panel to focus once its island is laid out; at start the first one, by pointer so without a ring. */
  let pendingFocus: Optional<{
    readonly panel: string;
    readonly modality: UiInputModality;
    /** The start's focus, which gives way to one the user gave first. */
    readonly start?: Optional<boolean>;
  }>;
  let focusedOnce = false;
  /** The Layout and the split's length as a splitter drag began; the drag rebuilds the splitter. */
  /** The group under the pointer, which shows its maximize button. */
  let hovered: Nullable<string> = null;
  /** The splitter the pointer has rested on, which shows its line. */
  let restingOn: Nullable<string> = null;
  /**
   * How each group's tabs fit their strip: 0 all with titles, 1 the inactive ones only their
   * icons, 2 that and the ▾ menu; with the width they took at each, for when it widens again.
   */
  const fits = new Map<string, { tier: 0 | 1 | 2; tabs: string; readonly need: number[] }>();
  const tierOf = (g: DockGroup) => fits.get(g.id)?.tier ?? 0;
  /** The language of the last build, whose titles the widths in `fits` are of. */
  let builtLocale = "";
  /** Where each group's active tab sat in its strip at the last layout: x and width. */
  let marks: Readonly<Record<string, readonly [number, number]>> = {};
  let resizing: Optional<{
    readonly layout: DockLayout;
    readonly split: Extract<DockNode, { kind: "split" }>;
    readonly total: number;
  }>;

  /** The preset or Named Layout last applied, and its tree as applied; none once that is unknown. */
  let base: AppliedLayout["base"] = { kind: "preset", id: "default" };
  let applied: Optional<DockNode>;
  /** The Dock's height in a window this tall, as the last frame laid it out. */
  let heightOf = (windowHeight: number) => windowHeight;
  // Which tab of a group shows is not a change of the Layout.
  const arrangement = (node: DockNode) =>
    JSON.stringify(node, (key, value) => (key === "active" ? undefined : value));
  const appliedNow = (): AppliedLayout => ({
    base,
    modified: !layout || !applied || arrangement(layout.root) !== arrangement(applied),
  });

  /** Shows `next` and writes it once it settles; `same` writes it even when it is the one shown. */
  const change = (next: DockLayout, same = false) => {
    if (next === layout && !same) return;
    layout = next;
    provisional = false;
    options.rebuild();
    if (!store) return;
    clearTimeout(saving);
    saving = setTimeout(() => {
      if (layout) void store.write(layoutText(layout, appliedNow())).catch(() => {});
    }, SAVE_DELAY_MS);
  };

  /** A group's least size, width or height: what its Panels need, the most of them. */
  const groupMin = (g: DockGroup, axis: DockAxis): number =>
    Math.max(...g.panels.map((p) => spec(p)?.min[axis === "row" ? 0 : 1] ?? 0));
  const nodeMin = (node: DockNode, axis: DockAxis): number => {
    if (node.kind === "group") return groupMin(node, axis);
    const each = node.children.map((c) => nodeMin(c, axis));
    return node.axis === axis
      ? each.reduce((a, b) => a + b, 0) + GAP * (each.length - 1)
      : Math.max(...each);
  };

  const focusedPanel = (): Nullable<string> => {
    const s = options.surface();
    return s ? s.controller.focusedPanel(s.tree) : null;
  };
  const dragOver = () => {
    const s = options.surface();
    const drag = s?.controller.state.drag;
    if (!s || !drag || drag.targetId === null) return undefined;
    return s.tree.findLayout(drag.targetId)?.node.key === "dock"
      ? (drag.feedback as Optional<DockDrop["preview"]>)
      : undefined;
  };
  const find = (key: string) => options.surface()?.tree.findKey(key);

  /** Where a dragged `panel` lands at `at`, and what shows it; nothing where it cannot. */
  function dropAt(panel: string, at: readonly [number, number]): Optional<DockDrop> {
    const dockEntry = find("dock");
    if (!layout || !dockEntry || !spec(panel)) return undefined;
    const dock = rectOf(dockEntry);
    const [minW, minH] = spec(panel)?.min ?? [0, 0];
    const edges = [
      ["left", at[0] - dock.x],
      ["right", dock.x + dock.width - at[0]],
      ["top", at[1] - dock.y],
      ["bottom", dock.y + dock.height - at[1]],
    ] as const;
    const [side, depth] = edges.reduce((a, b) => (b[1] < a[1] ? b : a));
    if (depth < EDGE_BAND && layout.maximized === null) {
      const row = side === "left" || side === "right";
      const size = Math.max(row ? minW : minH, by4((row ? dock.width : dock.height) / 5));
      return {
        target: { kind: "edge", side, size },
        preview: {
          rect: [
            side === "right" ? dock.x + dock.width - size : dock.x,
            side === "bottom" ? dock.y + dock.height - size : dock.y,
            row ? size : dock.width,
            row ? dock.height : size,
          ],
        },
      };
    }
    const from = groupOf(layout, panel);
    for (const g of groupsOf(layout.root)) {
      const entry = find(`island-${g.id}`);
      if (!entry || !within(rectOf(entry), at)) continue;
      const r = rectOf(entry);
      const alone = from === g && g.panels.length === 1;
      const strip = options.surface()?.tree.findKey(`tabs-${g.id}`);
      if (strip && at[1] < strip.y + strip.height) {
        const tabs = g.panels.flatMap((p) => find(`tab-${p}`) ?? []);
        const index = tabs.filter((tab) => tab.x + tab.width / 2 < at[0]).length;
        const last = tabs[tabs.length - 1];
        const x =
          index < tabs.length ? (tabs[index] as LaidOutUiNode).x : last ? last.x + last.width : r.x;
        return {
          target: { kind: "tabs", group: g.id, index },
          preview: { line: [x - 1, strip.y + 4, strip.height - 8] },
        };
      }
      const zone = dropZone(r, at);
      if (zone === "center") {
        if (from === g || r.width < minW || r.height < minH) return undefined;
        return {
          target: { kind: "tabs", group: g.id, index: g.panels.length },
          preview: { rect: [r.x, r.y, r.width, r.height] },
        };
      }
      if (alone) return undefined;
      const row = zone === "left" || zone === "right";
      const span = row ? r.width : r.height;
      const size = halfOf(span, GAP);
      const rest = g.panels.filter((p) => p !== panel);
      const restMin = groupMin({ ...g, panels: rest }, row ? "row" : "column");
      if (size < (row ? minW : minH) || span - size - GAP < restMin) return undefined;
      const p = zonePreview(r, zone, GAP);
      return {
        target: { kind: "split", group: g.id, side: zone, size, span },
        preview: { rect: [p.x, p.y, p.width, p.height] },
      };
    }
    return undefined;
  }

  /** The laid-out sizes of a split's children along its axis. */
  function laidOutSizes(node: Extract<DockNode, { kind: "split" }>, total: number): number[] {
    const sizes = node.children.map((c) => (flexes(c, node.children) ? 0 : c.size));
    const fixed = sizes.reduce((a, b) => a + b, 0) + GAP * (sizes.length - 1);
    return node.children.map((c, i) =>
      flexes(c, node.children) ? total - fixed : (sizes[i] ?? 0),
    );
  }

  /** Moves the boundary after child `boundary` of the split at `path` by `delta`. */
  function resize(
    from: DockLayout,
    split: Extract<DockNode, { kind: "split" }>,
    path: readonly number[],
    boundary: number,
    total: number,
    delta: number,
  ) {
    const mins = split.children.map((c) => nodeMin(c, split.axis));
    const sizes = dragBoundary(laidOutSizes(split, total), mins, boundary, delta);
    change(setSizes(from, path, sizes));
  }

  function splitters(
    ctx: BuildContext,
    node: Extract<DockNode, { kind: "split" }>,
    path: readonly number[],
  ): UiNode[] {
    const { t } = ctx;
    const row = node.axis === "row";
    const n = node.children.length;
    const flexAt = node.children.findIndex((c) => flexes(c, node.children));
    const sizeOf = (i: number) => (node.children[i] as DockNode).size;
    return node.children.slice(0, -1).map((_, i) => {
      // Every child on one side of a boundary has a fixed size: it is placed from that side.
      let offset = GAP * i;
      for (let j = 0; j <= i; j++) offset += sizeOf(j);
      let fromEnd = GAP * (n - 2 - i);
      for (let j = i + 1; j < n; j++) fromEnd += sizeOf(j);
      const place =
        flexAt > i
          ? { [row ? "left" : "top"]: offset + 1 }
          : { [row ? "right" : "bottom"]: fromEnd + 1 };
      const total = (id: string) => {
        const parent = options.surface()?.tree.findLayout(id)?.parent;
        return parent ? (row ? parent.width : parent.height) : 0;
      };
      const hot = `${path.join(".")}/${i}`;
      return {
        key: `splitter-${i}`,
        role: "separator",
        focusable: true,
        hitSlop: 3,
        style: {
          position: "absolute",
          ...place,
          [row ? "top" : "left"]: 0,
          [row ? "width" : "height"]: GAP / 2,
          [row ? "height" : "width"]: "100%",
          cursor: row ? "ew-resize" : "ns-resize",
          background: restingOn === hot ? t.color.border.strong : CLEAR,
        },
        variants: {
          press: { background: t.color.accent.base },
          focusVisible: { background: t.color.accent.base },
        },
        // The line waits for the pointer to rest, so one crossing the gap does not flash it.
        hoverIntent: {
          delay: SPLITTER_HOVER_MS,
          onIntent() {
            restingOn = hot;
            options.rebuild();
          },
        },
        onPointerLeave() {
          if (restingOn !== hot) return;
          restingOn = null;
          options.rebuild();
        },
        onPointerDown(e) {
          if (layout) resizing = { layout, split: node, total: total(e.nodeId) };
        },
        onDrag(e) {
          if (!resizing) return;
          const delta = row ? e.x - e.startX : e.y - e.startY;
          resize(resizing.layout, resizing.split, path, i, resizing.total, delta);
        },
        onPointerUp() {
          resizing = undefined;
        },
        onKeyDown(e: UiKeyEvent) {
          const sign =
            e.key === (row ? "ArrowLeft" : "ArrowUp")
              ? -1
              : e.key === (row ? "ArrowRight" : "ArrowDown")
                ? 1
                : 0;
          if (sign === 0 || !layout) return;
          e.stop();
          resize(layout, node, path, i, total(e.nodeId), sign * KEY_STEP);
        },
      };
    });
  }

  /** A 24 x 24 icon button of a tab strip's actions. */
  function iconButton(
    { t }: BuildContext,
    key: string,
    tooltip: UiTooltip,
    glyph: IconName,
    handlers: Partial<Pick<UiNode, "onClick" | "onPointerDown" | "onPointerMove" | "onPointerUp">>,
    hidden = false,
  ): UiNode {
    return {
      key,
      role: "button",
      name: tooltip.title,
      tooltip,
      style: {
        width: t.size.control,
        height: t.size.control,
        radius: t.radius.sm,
        alignItems: "center",
        justifyContent: "center",
        color: hidden ? CLEAR : t.color.text.secondary,
      },
      variants: {
        hover: { background: t.color.state.hover, color: t.color.text.primary },
        press: { background: t.color.state.press, color: t.color.text.primary },
      },
      children: [{ ...icon(glyph, t.size.icon), key: "icon" }],
      ...handlers,
    };
  }

  /** A tab's context menu, and its group's ⋯ menu for the active one. */
  function panelMenu(panel: string): MenuEntry[] {
    const g = layout && groupOf(layout, panel);
    if (!layout || !g) return [];
    const others = g.panels.some((p) => p !== panel && spec(p)?.closable);
    return [
      {
        command: "dock.close-tab",
        args: { panel },
        ...(!spec(panel)?.closable && { disabledReason: (m: Messages) => m.dock.notClosable }),
      },
      {
        command: "dock.close-other-tabs",
        args: { panel },
        ...(!others && { disabledReason: (m: Messages) => m.dock.noOtherTabs }),
      },
      "-",
      { command: "dock.toggle-maximize", args: { panel } },
      {
        submenu: "move-to",
        title: (m) => m.dock.movePanel,
        items: groupsOf(layout.root)
          .filter((o) => o !== g)
          .map((o) => ({
            command: "panel.move-to",
            key: o.id,
            args: { panel, target: { group: o.id } },
            label: (spec(o.active) as PanelSpec).title,
          })),
      },
    ];
  }

  /**
   * The active tab's line, 8 px inside it: one node a strip, where the last layout put the active
   * tab, so its painted box springs from tab to tab; until a layout has measured the tab, a node
   * in the tab itself (`inTab`), so the first layout shows it.
   */
  function indicator({ t }: BuildContext, groupId: string, focused: boolean, inTab: boolean) {
    const mark = marks[groupId];
    if (inTab === (mark !== undefined)) return [];
    const line: UiNode = {
      key: "indicator",
      layoutTransition: true,
      pointerEvents: "none",
      style: {
        position: "absolute",
        bottom: 0,
        ...(mark ? { left: mark[0] + 8, width: Math.max(0, mark[1] - 16) } : { left: 8, right: 8 }),
        height: t.stroke.indicator,
        radius: t.stroke.indicator / 2,
        background: focused ? t.color.accent.base : t.color.text.tertiary,
      },
    };
    return [line];
  }

  function tab(ctx: BuildContext, g: DockGroup, panel: string, focused: boolean): UiNode {
    const { t, msg } = ctx;
    const p = spec(panel) as PanelSpec;
    const active = g.active === panel;
    const title = p.title(msg);
    const play = p.play?.() ?? "stopped";
    // Tabs too many for their strip: the inactive ones show only their icon.
    const iconOnly = !active && tierOf(g) > 0;
    return {
      key: `tab-${panel}`,
      role: "tab",
      name: play === "stopped" ? title : msg.dock.showsPlay({ panel: title }),
      states: { selected: active },
      ...(iconOnly && { tooltip: { title } }),
      style: {
        position: "relative",
        flexDirection: "row",
        alignItems: "center",
        flexShrink: 0,
        gap: 6,
        padding: [0, p.closable ? 8 : 12, 0, 12],
        // The close icon inherits this: shown on the active tab, and on the others while hovered.
        color: active ? t.color.text.tertiary : CLEAR,
      },
      variants: {
        hover: {
          color: t.color.text.tertiary,
          ...(!active && { background: t.color.state.hover }),
        },
      },
      children: [
        {
          ...icon(p.icon, t.size.icon),
          key: "icon",
          style: { color: active ? t.color.text.secondary : t.color.text.tertiary },
        },
        ...(iconOnly
          ? []
          : [
              {
                key: "title",
                text: {
                  content: title,
                  style: {
                    family: "ui",
                    size: t.type.body.fontSize,
                    lineHeight: t.type.body.lineHeight,
                    weight: active ? 500 : 400,
                  },
                },
                style: { color: active ? t.color.text.primary : t.color.text.secondary },
              },
            ]),
        ...(play === "stopped"
          ? []
          : [
              {
                key: "play",
                style: {
                  width: 6,
                  height: 6,
                  radius: 3,
                  // Neutral, as the Play color is kept to the Play control, the picture's edge and the status bar.
                  background: t.color.text.secondary,
                },
              },
            ]),
        ...(p.closable
          ? [
              {
                key: "close",
                role: "button" as const,
                name: msg.dock.closeTab,
                tooltip: ctx.commandTooltip("dock.close-tab"),
                style: {
                  width: 16,
                  height: 16,
                  radius: t.radius.sm,
                  alignItems: "center" as const,
                  justifyContent: "center" as const,
                },
                variants: {
                  hover: { background: t.color.state.hover, color: t.color.text.primary },
                },
                children: [{ ...icon("close", 12), key: "icon" }],
                onClick: () => close(panel),
              },
            ]
          : []),
        ...(active ? indicator(ctx, g.id, focused, true) : []),
      ],
      drag: { payload: () => tabPayload(panel, title) },
      onRightClick(e) {
        if (layout) change(activate(layout, panel));
        options.menus.open({
          entries: panelMenu(panel),
          anchor: [e.x, e.y],
          placement: "bottom-start",
          offset: 2,
          keyboard: e.keyboard === true,
          source: "context-menu",
        });
      },
      hoverIntent: {
        delay: t.motion.delay.dragSwitch,
        duringDrag: true,
        onIntent: () => layout && change(activate(layout, panel)),
      },
      onClick(e) {
        if (e.button === 1) return close(panel);
        if (e.clickCount === 2) return maximize(g.id);
        if (layout) change(activate(layout, panel));
      },
    };
  }

  function island(ctx: BuildContext, g: DockGroup, focus: Nullable<string>): UiNode {
    const { t, msg } = ctx;
    const shown = spec(g.active) as PanelSpec;
    const bare = shown.bare === true;
    const focused = focus === g.active;
    const maximized = layout?.maximized === g.id;
    const actionTitle = maximized ? msg.dock.restore : msg.dock.maximize;
    return {
      key: `island-${g.id}`,
      role: "group",
      name: shown.title(msg),
      panel: g.active,
      onPointerEnter() {
        hovered = g.id;
        options.rebuild();
      },
      onPointerLeave() {
        if (hovered !== g.id) return;
        hovered = null;
        options.rebuild();
      },
      style: {
        flexDirection: "column",
        radius: t.size.island.radius,
        overflow: "clip",
        ...(!bare && { background: t.color.surface.panel }),
      },
      children: [
        {
          key: `tabs-${g.id}`,
          role: "tablist",
          style: { flexDirection: "row", height: t.size.tab, flexShrink: 0 },
          children: [
            {
              key: "strip",
              style: {
                position: "relative",
                flexDirection: "row",
                flexGrow: 1,
                flexShrink: 1,
                minWidth: 0,
                overflow: "clip",
              },
              children: [
                ...g.panels.map((p) => tab(ctx, g, p, focused)),
                ...indicator(ctx, g.id, focused, false),
              ],
            },
            {
              key: "actions",
              style: { flexDirection: "row", alignItems: "center", gap: 4, padding: [0, 4] },
              children: [
                ...(shown.actions?.(ctx) ?? []),
                ...(tierOf(g) === 2
                  ? [
                      iconButton(ctx, "tabs-menu", { title: msg.dock.moreTabs }, "chevron-down", {
                        ...options.menus.button(() => ({
                          entries: g.panels.map((p) => ({
                            command: `panel.focus.${p}`,
                            checked: () => g.active === p,
                          })),
                          placement: "bottom-end",
                          offset: 4,
                          source: "menu",
                        })),
                      }),
                    ]
                  : []),
                iconButton(
                  ctx,
                  "maximize",
                  { ...ctx.commandTooltip("dock.toggle-maximize"), title: actionTitle },
                  maximized ? "restore-panel" : "maximize-panel",
                  { onClick: () => maximize(g.id) },
                  // Shown on the focused or hovered group; it keeps its place so the tabs never jump.
                  !(focused || maximized || hovered === g.id),
                ),
                iconButton(ctx, "more", { title: msg.dock.moreActions }, "more", {
                  ...options.menus.button(() => ({
                    entries: panelMenu(g.active),
                    placement: "bottom-end",
                    offset: 4,
                    source: "menu",
                  })),
                }),
              ],
            },
          ],
        },
        {
          key: `body-${g.active}`,
          style: {
            flexGrow: 1,
            flexBasis: 0,
            minHeight: 0,
            flexDirection: "column",
            ...(bare && {
              radius: t.size.island.radius,
              overflow: "clip" as const,
              background: t.color.surface.panel,
            }),
          },
          children: [(shown.build ?? placeholder)(ctx)],
        },
      ],
    };
  }

  function nodeUi(
    ctx: BuildContext,
    node: DockNode,
    path: readonly number[],
    focus: Nullable<string>,
  ): UiNode {
    if (node.kind === "group") return island(ctx, node, focus);
    const row = node.axis === "row";
    // A maximized group fills the Dock; the rest stay in the tree, hidden, so ids and focus hold.
    const max = layout?.maximized ?? null;
    const holds = (n: DockNode) => groupsOf(n).some((g) => g.id === max);
    return {
      key: `split-${groupsOf(node)[0]?.id}`,
      style: { flexDirection: node.axis, gap: GAP, position: "relative" },
      children: [
        ...node.children.map((child, i) => {
          const ui = nodeUi(ctx, child, [...path, i], focus);
          if (max !== null) return holds(child) ? fill(ui) : { ...ui, visible: false };
          const sizing = flexes(child, node.children)
            ? { flexGrow: 1, flexBasis: 0, [row ? "minWidth" : "minHeight"]: 0 }
            : { flexShrink: 0, [row ? "width" : "height"]: child.size };
          return { ...ui, style: { ...ui.style, ...sizing } };
        }),
        ...(max === null ? splitters(ctx, node, path) : []),
      ],
    };
  }

  function maximize(groupId: string) {
    if (layout) change(toggleMaximize(layout, groupId));
  }
  function close(panel: string) {
    if (layout && spec(panel)?.closable) change(closePanel(layout, panel));
  }
  /** The group of the focused Panel, else the Viewport's. */
  const focusedGroup = () =>
    layout && (groupOf(layout, focusedPanel() ?? FLEX_PANEL) ?? groupOf(layout, FLEX_PANEL));

  return {
    get layout(): Optional<DockLayout> {
      return layout;
    },

    /** Brings an open Panel to the front of its group and puts the focus in it, with no ring. */
    show(panel: string): void {
      if (!layout || !groupOf(layout, panel)) return;
      change(activate(layout, panel));
      pendingFocus = { panel, modality: "pointer" };
    },

    /** What the current Layout was applied from, and whether it changed since. */
    get applied(): AppliedLayout {
      return appliedNow();
    },

    /** Shows `next` as applied from `to`; a preset without `next` is made for the window's size. */
    apply(to: AppliedLayout["base"], next?: DockLayout): void {
      base = to;
      const s = options.surface();
      const known = s !== undefined && s.tree.width > 0;
      const shown =
        next ??
        presetLayout(
          to.id as LayoutPreset,
          known ? s.tree.width : 1600,
          heightOf(known ? s.tree.height : 900),
        );
      applied = shown.root;
      change(shown, true);
      provisional = next === undefined && !known;
    },

    /** Keeps the Layout shown, as changed since `to`. */
    rebase(to: AppliedLayout["base"]): void {
      base = to;
      applied = undefined;
      if (layout) change(layout, true);
    },

    /**
     * Reads the Project's Layout in place of the one shown; one that cannot be read shows Default,
     * with a receipt.
     */
    async load(): Promise<void> {
      // A save still waiting belongs to the Layout this one replaces.
      clearTimeout(saving);
      layout = undefined;
      focusedOnce = false;
      provisional = false;
      base = { kind: "preset", id: "default" };
      applied = undefined;
      const text = await store?.read().catch(() => undefined);
      if (text === undefined) return;
      layout = parseLayout(text, (id) => spec(id) !== undefined);
      if (!layout) {
        options.status((m) => m.dock.layoutUnreadable);
        return;
      }
      const stored = parseApplied(text);
      base = stored.base;
      applied = stored.modified ? undefined : layout.root;
    },

    /**
     * Once a frame, after input and before the UI is laid out: makes the Default Layout for the
     * window's size, and rebuilds when the focus or a drag over the Dock changed what it draws.
     */
    frame(dockHeight: (windowHeight: number) => number): void {
      heightOf = dockHeight;
      const s = options.surface();
      if (!s) return;
      if (!layout || (provisional && s.tree.width > 0)) {
        ensure(s.tree, dockHeight);
        options.rebuild();
      }
      if (!focusedOnce && layout) {
        focusedOnce = true;
        const first = groupsOf(layout.root)[0];
        if (first) pendingFocus ??= { panel: first.active, modality: "pointer", start: true };
      }
      // The start's focus gives way to one the user already gave.
      if (pendingFocus?.start && s.controller.state.focusedId !== null) {
        pendingFocus = undefined;
      }
      if (pendingFocus !== undefined && !focusIn(s, pendingFocus.panel, pendingFocus.modality)) {
        options.requestFrame();
      }
      const groups = layout ? groupsOf(layout.root) : [];
      for (const g of groups) {
        const tabs = s.tree.findKey(`tabs-${g.id}`);
        const strip = tabs && s.tree.findLayout(`${tabs.id}/strip`);
        const first = find(`tab-${g.panels[0]}`);
        const last = find(`tab-${g.panels[g.panels.length - 1]}`);
        if (!strip || !first || !last) continue;
        // The widths are kept per set of tabs and language: a change of either fits them anew.
        const key = `${g.panels.join(",")}|${g.active}|${builtLocale}`;
        const fit = fits.get(g.id);
        if (fit?.tabs !== key) {
          // The layout shown is still of the tabs before; the next one measures the new tabs.
          fits.set(g.id, { tier: 0, tabs: key, need: [] });
          continue;
        }
        const used = last.x + last.width - first.x;
        fit.need[fit.tier] = used;
        // The ▾ button and its gap take room from the strip at the last tier.
        const room = (tier: number) =>
          strip.width + 0.5 + (fit.tier === 2 && tier < 2 ? last.height + 4 : 0);
        if (used > room(fit.tier) && fit.tier < 2) fit.tier = (fit.tier + 1) as 1 | 2;
        else if (fit.tier > 0 && (fit.need[fit.tier - 1] ?? Infinity) <= room(fit.tier - 1))
          fit.tier = (fit.tier - 1) as 0 | 1;
      }
      const tiers = groups.map((g) => tierOf(g));
      marks = Object.fromEntries(
        groups.flatMap((g) => {
          const tabs = s.tree.findKey(`tabs-${g.id}`);
          const strip = tabs && s.tree.findLayout(`${tabs.id}/strip`);
          const active = strip && s.tree.findLayout(`${strip.id}/tab-${g.active}`);
          return active ? [[g.id, [active.x - strip.x, active.width] as const]] : [];
        }),
      );
      const state = JSON.stringify([focusedPanel(), dragOver() ?? null, tiers, marks]);
      if (state !== drawn) {
        drawn = state;
        options.rebuild();
      }
    },

    /** The Dock, and over everything the drop preview of a tab being dragged. */
    build(ctx: BuildContext): { readonly dock: UiNode; readonly overlay: readonly UiNode[] } {
      const { t } = ctx;
      builtLocale = ctx.locale;
      const s = options.surface();
      if (!layout && s) {
        ensure(s.tree, (h) => h - t.size.header - t.size.statusBar - t.size.island.gap);
      }
      const focus = focusedPanel();
      const preview = dragOver();
      const dock: UiNode = {
        key: "dock",
        style: {
          flexGrow: 1,
          flexBasis: 0,
          minHeight: 0,
          flexDirection: "row",
          margin: [0, t.size.island.gap],
        },
        drop: {
          accept(payload: UiDragPayload, at) {
            const tab = tabOf(payload);
            const drop = tab && dropAt(tab.panel, at);
            return drop && { effect: "move", feedback: drop.preview as unknown as JsonValue };
          },
          onDrop(payload, at) {
            const tab = tabOf(payload);
            const drop = tab && dropAt(tab.panel, at);
            if (tab && drop && layout) change(movePanel(layout, tab.panel, drop.target));
          },
        },
        children: layout ? [fill(nodeUi(ctx, layout.root, [], focus))] : [],
      };
      const overlay: UiNode[] = [];
      if (preview && "rect" in preview) {
        const [x, y, width, height] = preview.rect;
        overlay.push({
          key: "drop-preview",
          pointerEvents: "none",
          layoutTransition: true,
          style: {
            position: "absolute",
            left: x,
            top: y,
            width,
            height,
            radius: t.size.island.radius,
            background: t.color.accent.muted,
            border: { width: t.stroke.hairline, color: t.color.accent.base },
          },
        });
      } else if (preview && "line" in preview) {
        const [x, y, height] = preview.line;
        overlay.push({
          key: "drop-line",
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: x,
            top: y,
            width: t.stroke.indicator,
            height,
            background: t.color.accent.base,
          },
        });
      }
      return { dock, overlay };
    },

    /** Registers the Dock's Editor Commands. */
    register(registry: CommandRegistry): void {
      const panelArg = schema.object({ panel: schema.optional(schema.string()) });
      const knownPanel = (panel: Optional<string>) => {
        if (panel !== undefined && !spec(panel)) throw new Error(`No Panel "${panel}".`);
        return panel;
      };
      registry.register({
        id: "dock.toggle-maximize",
        title: (m) => m.dock.toggleMaximize,
        params: panelArg,
        run(_ctx, { panel }: { panel?: Optional<string> }) {
          const g =
            knownPanel(panel) === undefined
              ? focusedGroup()
              : layout && groupOf(layout, panel as string);
          if (!g) throw new Error(`The Panel "${panel}" is not open.`);
          maximize(g.id);
        },
      });
      registry.register({
        id: "dock.close-tab",
        title: (m) => m.dock.closeTab,
        params: panelArg,
        run(_ctx, { panel }: { panel?: Optional<string> }) {
          const id = knownPanel(panel) ?? focusedGroup()?.active;
          if (id === undefined || !layout || !groupOf(layout, id)) {
            throw new Error(`The Panel "${id}" is not open.`);
          }
          if (!spec(id)?.closable) throw new Error(`The Panel "${id}" cannot be closed.`);
          close(id);
        },
      });
      registry.register({
        id: "dock.close-other-tabs",
        title: (m) => m.dock.closeOtherTabs,
        params: panelArg,
        run(_ctx, { panel }: { panel?: Optional<string> }) {
          const id = knownPanel(panel) ?? focusedGroup()?.active;
          const g = id === undefined || !layout ? undefined : groupOf(layout, id);
          if (!g || !layout) throw new Error(`The Panel "${id}" is not open.`);
          let next = activate(layout, id as string);
          for (const p of g.panels) if (p !== id && spec(p)?.closable) next = closePanel(next, p);
          change(next);
        },
      });
      type MoveArgs = { panel: string; target: { group: string; edge?: Optional<DockSide> } };
      registry.register({
        id: "panel.move-to",
        title: (m) => m.dock.movePanelTo,
        params: schema.object({
          panel: schema.string(),
          target: schema.object({
            group: schema.string(),
            edge: schema.optional(schema.enum("left", "right", "top", "bottom")),
          }),
        }),
        enabled: () => (focusedGroup() ? undefined : (m) => m.dock.requiresPanel),
        // Where the focused Panel goes: into another group's tabs, or beside a group.
        ask(ctx) {
          const from = focusedGroup();
          if (!from || !layout) return Promise.resolve(undefined);
          const panel = from.active;
          const name = (g: DockGroup) => (spec(g.active) as PanelSpec).title;
          const items = groupsOf(layout.root).flatMap((g) => [
            ...(g === from
              ? []
              : [
                  {
                    id: g.id,
                    label: (m: Messages) => m.dock.moveInto({ group: name(g)(m) }),
                    value: { panel, target: { group: g.id } },
                  },
                ]),
            ...(g === from && g.panels.length === 1
              ? []
              : SIDES.map((edge) => ({
                  id: `${g.id}:${edge}`,
                  label: (m: Messages) => BESIDE[edge](m)({ group: name(g)(m) }),
                  value: { panel, target: { group: g.id, edge } },
                }))),
          ]);
          return ctx.quickPick<MoveArgs>({ placeholder: (m) => m.dock.moveWhere, items });
        },
        run(_ctx, { panel, target }: MoveArgs) {
          knownPanel(panel);
          const from = layout && groupOf(layout, panel);
          const to = layout && groupsOf(layout.root).find((g) => g.id === target.group);
          if (!layout || !from) throw new Error(`The Panel "${panel}" is not open.`);
          if (!to) throw new Error(`No group "${target.group}" in the Layout.`);
          const { edge } = target;
          if (edge === undefined) {
            if (to === from)
              throw new Error(`The Panel "${panel}" is in the group "${to.id}" already.`);
            change(
              movePanel(layout, panel, { kind: "tabs", group: to.id, index: to.panels.length }),
            );
            return;
          }
          if (to === from && from.panels.length === 1) {
            throw new Error(`The Panel "${panel}" is alone in its group, so it cannot split it.`);
          }
          const island = find(`island-${to.id}`);
          if (!island) throw new Error(`The group "${to.id}" is not laid out yet.`);
          const span = edge === "left" || edge === "right" ? island.width : island.height;
          const size = halfOf(span, GAP);
          change(movePanel(layout, panel, { kind: "split", group: to.id, side: edge, size, span }));
        },
      });
      /** Shows the tab `by` places on from the active one in the focused group, round its ends. */
      const cycle = (by: number) => (): undefined => {
        const g = focusedGroup();
        if (!g || !layout) return;
        const at = g.panels.indexOf(g.active) + by;
        const next = g.panels[(at + g.panels.length) % g.panels.length] as string;
        change(activate(layout, next));
        pendingFocus = { panel: next, modality: "keyboard" };
      };
      registry.register({ id: "dock.next-tab", title: (m) => m.dock.nextTab, run: cycle(1) });
      registry.register({
        id: "dock.previous-tab",
        title: (m) => m.dock.previousTab,
        run: cycle(-1),
      });
      for (const p of panels) {
        registry.register({
          id: `panel.focus.${p.id}`,
          title: p.title,
          checked: () => layout !== undefined && groupOf(layout, p.id) !== undefined,
          run() {
            if (!layout) return;
            change(openPanel(layout, p.id, homeOf));
            pendingFocus = { panel: p.id, modality: "keyboard" };
          },
        });
      }
    },

    dispose(): void {
      clearTimeout(saving);
    },
  };

  /**
   * The preset applied, else Default, for the window's size; before its first frame the size is
   * unknown, and the first-launch window stands in.
   */
  function ensure(tree: UiTree, dockHeight: (windowHeight: number) => number) {
    const known = tree.width > 0;
    if (base.kind !== "preset") base = { kind: "preset", id: "default" };
    layout = presetLayout(
      base.id as LayoutPreset,
      known ? tree.width : 1600,
      dockHeight(known ? tree.height : 900),
    );
    applied = layout.root;
    provisional = !known;
  }

  /** Puts the keyboard focus in `panel` once its island is laid out. */
  function focusIn(
    s: { readonly tree: UiTree; readonly controller: UiInteractionController },
    panel: string,
    modality: UiInputModality,
  ): boolean {
    const g = layout && groupOf(layout, panel);
    const island = g && s.tree.findKey(`island-${g.id}`);
    if (!island || island.node.panel !== panel) return false;
    const inside = s.tree.paintList.find(
      (e) => e.id.startsWith(`${island.id}/`) && e.node.defaultFocus === true,
    );
    const target = inside ?? s.tree.findKey(`tab-${panel}`);
    if (!target) return false;
    s.controller.focus(s.tree, target.id, modality);
    pendingFocus = undefined;
    return true;
  }
}

export type Dock = ReturnType<typeof createDock>;
