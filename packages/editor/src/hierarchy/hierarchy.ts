import {
  type Applied,
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  parseToml,
  type SchemaValue,
  schema,
  tomlText,
} from "@icicle-engine/core";
import {
  composite,
  icon,
  type UiInteractionController,
  type UiNode,
  type UiTree,
  virtualList,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry, SelectionStore } from "../commands/registry.ts";
import { hierarchyDnd, insertionLine } from "../dnd/hierarchy.ts";
import type { DropPointer, DropRow, HierarchyDrop } from "../dnd/hierarchy-drop.ts";
import { entitiesOf } from "../dnd/payloads.ts";
import type { LayoutStore } from "../dock/dock.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import type { EntityIndex } from "../selection/entities.ts";
import { createListSelection } from "../selection/list.ts";
import { entityRef, NO_SELECTION, type Selection, selectionOf } from "../selection/selection.ts";
import type { UndoStack } from "../undo.ts";
import { type HierarchyRow, hierarchyRows, rowKey, shortName } from "./rows.ts";

const TREE = "hierarchy-tree";
const FILTER = "hierarchy-filter";
const RENAME = "hierarchy-rename";
const PANEL = "hierarchy";
/** Logical pixels from a row's left edge to where its depth-0 content starts: its inset and padding. */
const INSET = 4 + 8;
const SHIFT = 1;
const CTRL = 2;
const ALT = 4;

export interface HierarchyOptions {
  readonly selection: SelectionStore;
  /** The shown App's Entities as last read. */
  readonly index: () => Optional<EntityIndex>;
  /** Calls a method of the shown App: the edited App, or the Play App while playing. */
  readonly call: (method: string, params: Record<string, unknown>) => Promise<unknown>;
  /** Whether it shows the Play App, where Assets do not drop: a placement writes main. */
  readonly playing: () => boolean;
  /** Where the Project keeps which rows are open; none keeps it in memory. */
  readonly store?: Optional<LayoutStore>;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly menus: Menus;
  /** What a drop of Assets on the rows groups its placements in. */
  readonly undo: UndoStack;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
}

/** The Hierarchy Panel, as the Editor App wires it in. */
export interface Hierarchy {
  /** Reads which rows the Project keeps open. */
  load(): Promise<void>;
  /** The Panel's content: the toolbar over the tree, or over what stands for none. */
  build(ctx: BuildContext): UiNode;
  /** The Panel's actions on its tab strip. */
  actions(ctx: BuildContext): readonly UiNode[];
  /**
   * When the Hierarchy filters and has the focus, the Scene Ids of the rows it shows, which
   * Select All and Invert Selection take in place of every Entity.
   */
  shown(): Optional<readonly string[]>;
  /**
   * Once a frame, after the UI is laid out: reveals an Entity made Active elsewhere, focuses the
   * field or row asked for and resends Render Hiding.
   */
  frame(): void;
  /** Registers the Hierarchy's and the Entities' Editor Commands. */
  register(commands: CommandRegistry): void;
}

const filterArgs = schema.object({ text: schema.optional(schema.string()) });
const entitiesArgs = schema.object({ entities: schema.optional(schema.array(schema.string())) });
const renameArgs = schema.object({ entity: schema.string(), name: schema.string() });

/**
 * The Hierarchy Panel: the shown App's Entities as a tree of rows, folded and unfolded, filtered
 * by name and Component type, selecting with the shared Selection, renamed in place, and the
 * `entity.*` Editor Commands that change them.
 */
export function createHierarchy(options: HierarchyOptions): Hierarchy {
  const { selection, surface, rebuild, requestFrame } = options;
  let registry: Optional<CommandRegistry>;
  /** The keys of the rows whose children show. */
  const open = new Set<string>();
  let openVersion = 0;
  /** The keys of the rows Render Hiding keeps out of the Viewport. */
  const hidden = new Set<string>();
  let text = "";
  let hovered: Optional<string>;
  /** The Scene Id being renamed in place. */
  let renaming: Optional<string>;
  let focusRename = false;
  let focusFilter = false;
  let focusTree = false;
  /** The derived Components, such as GlobalTransform, which the type filter leaves out; once read. */
  let derived: Optional<ReadonlySet<string>>;
  let readingSchema = false;
  /** The Entity whose row to focus once it is laid out. */
  let focusRow: Optional<number>;
  /** The Active Entity last seen, so one made Active elsewhere is revealed. */
  let revealed: Nullable<string> = null;
  /** The row to scroll to the middle once it is laid out. */
  let centre: Optional<string>;
  let lastHidden = "";
  let view: Optional<{
    readonly index: EntityIndex;
    readonly version: number;
    readonly text: string;
    readonly rows: readonly HierarchyRow[];
  }>;

  /** The rows shown, as of the last Entity index read. */
  function rows(): readonly HierarchyRow[] {
    const index = options.index();
    if (!index) return [];
    if (view?.index === index && view.version === openVersion && view.text === text)
      return view.rows;
    view = {
      index,
      version: openVersion,
      text,
      rows: hierarchyRows(index, (k) => open.has(k), text),
    };
    return view.rows;
  }

  function save() {
    openVersion++;
    const expanded = [...open].filter((k) => !k.startsWith("#")).sort();
    void options.store?.write(tomlText({ expanded })).catch(() => {});
  }
  function setOpen(keys: readonly string[], to: boolean) {
    let changed = false;
    for (const key of keys) {
      if (open.has(key) === to) continue;
      if (to) open.add(key);
      else open.delete(key);
      changed = true;
    }
    if (!changed) return;
    save();
    rebuild();
  }
  /** `entity` and the keys of every Entity below it. */
  const subtree = (index: EntityIndex, entity: number): string[] => [
    rowKey(index, entity),
    ...index.childrenOf(entity).flatMap((c) => subtree(index, c)),
  ];

  function select(next: Selection) {
    const chosen = selectionOf(next.ids, next.active);
    revealed = chosen.active;
    void registry?.run(
      "selection.set",
      { entities: [...chosen.ids], ...(chosen.active !== null && { active: chosen.active }) },
      "button",
      false,
    );
  }
  const list = createListSelection<string>({
    rows: () => rows().map((r) => r.key),
    get: () => selection.current,
    set: select,
  });
  const run = (id: string, args?: JsonValue) => void registry?.run(id, args, "button", true);

  let indent = 16;
  /** The drop and dragged rows last drawn, so a frame that changes them builds again. */
  let drawnDrop = "";
  const dropRow = (r: HierarchyRow): DropRow => {
    const index = options.index();
    return {
      id: r.key,
      depth: r.depth,
      expanded: r.fold !== "closed",
      instance: index?.componentsOf(r.entity).includes("icicle.SceneInstance") ?? false,
      derived: index !== undefined && index.promoted(r.entity) !== r.entity,
    };
  };
  /** Where window point `at` is over the rows, the blank below the last one included. */
  function pointerAt([x, y]: readonly [number, number]): Optional<DropPointer> {
    const s = surface();
    const tree = s?.tree.findKey(TREE);
    if (!s || !tree) return undefined;
    const top = y - tree.y + (s.tree.scrollPosition(tree.id)[1] ?? 0);
    const count = rows().length;
    const row = Math.min(count, Math.max(0, Math.floor(top / rowHeight)));
    return { row, fy: top / rowHeight - row, x: x - (tree.x + INSET), indent };
  }
  const held = (code: string) => surface()?.controller.state.pressedKeys.has(code) === true;
  const dnd = hierarchyDnd({
    rows: () => rows().map(dropRow),
    ref: (id) => (id.startsWith("#") ? Number(id.slice(1)) : id),
    pointer: pointerAt,
    selection: () => rows().flatMap((r) => (selection.current.ids.includes(r.key) ? [r.key] : [])),
    select: (ids) => select(selectionOf(ids)),
    shift: () => held("ShiftLeft") || held("ShiftRight"),
    copy: () => held("ControlLeft") || held("ControlRight"),
    run: async (id, args) =>
      registry?.run(id, args, "drop", false) ?? {
        ok: false,
        code: "editor.unknown_command",
        message: id,
      },
    undo: options.undo,
    assets: () => !options.playing(),
  });
  /** The drop a drag over the rows would make, and the Entities it drags. */
  function dropOver(): {
    readonly drop: Optional<HierarchyDrop>;
    readonly dragged: ReadonlySet<string>;
  } {
    const s = surface();
    const drag = s?.controller.state.drag;
    if (!s || !drag) return { drop: undefined, dragged: new Set() };
    const over = drag.targetId !== null && drag.targetId === s.tree.findKey(TREE)?.id;
    return {
      drop: over ? (drag.feedback as unknown as HierarchyDrop) : undefined,
      dragged: new Set(entitiesOf(drag.payload)?.sceneIds),
    };
  }

  /**
   * Opens the ancestors of `sceneId`'s Entity and scrolls its row to the middle once laid out;
   * false while the index does not know it yet.
   */
  function reveal(sceneId: string): boolean {
    const index = options.index();
    const entity = index?.entityOf(sceneId);
    if (!index || entity === undefined) return false;
    const up: string[] = [];
    for (let a = index.parentOf(entity); a !== undefined; a = index.parentOf(a))
      up.push(rowKey(index, a));
    setOpen(up, true);
    centre = sceneId;
    requestFrame();
    return true;
  }

  /** Starts renaming the Active Entity in its row. */
  function startRename(sceneId: string) {
    renaming = sceneId;
    focusRename = true;
    reveal(sceneId);
    rebuild();
  }
  function endRename(name: Optional<string>) {
    const was = renaming;
    if (was === undefined) return;
    renaming = undefined;
    focusRow = options.index()?.entityOf(was);
    if (name !== undefined && name !== was && name !== "")
      void registry?.run("entity.rename", { entity: was, name }, "button", false);
    rebuild();
    requestFrame();
  }

  function menu(row: Optional<HierarchyRow>): MenuEntry[] {
    const create: MenuEntry = {
      submenu: "create",
      title: (m) => m.menus.create,
      items: [{ command: "entity.create-empty" }, { command: "entity.create-child" }],
    };
    if (!row) return [create];
    return [
      create,
      "-",
      { command: "entity.rename" },
      { command: "entity.duplicate" },
      { command: "entity.delete" },
      "-",
      { command: "hierarchy.toggle-hidden", args: { entities: [row.key] } },
      { command: "viewport.frame-selection" },
    ];
  }

  function rowNode(
    ctx: BuildContext,
    r: HierarchyRow,
    focused: boolean,
    drop: { readonly into: boolean; readonly dragged: boolean },
  ): UiNode {
    const { t, msg } = ctx;
    const selected = selection.current.ids.includes(r.key);
    const background = selected
      ? focused
        ? t.color.selection.focused
        : t.color.selection.unfocused
      : undefined;
    const name = r.sceneId ?? msg.hierarchy.unnamed({ entity: r.entity });
    const isHidden = hidden.has(r.key);
    const eye = isHidden || selected || hovered === r.key;
    const caption = {
      family: "ui",
      size: t.type.body.fontSize,
      lineHeight: t.type.body.lineHeight,
    };
    const label: UiNode =
      renaming !== undefined && renaming === r.sceneId
        ? {
            key: RENAME,
            role: "textbox",
            name: msg.hierarchy.rename,
            textInput: {
              value: r.sceneId ?? "",
              selectionColor: t.color.selection.focused,
              style: caption,
              onSubmit: (value) => endRename(value),
            },
            style: {
              flexGrow: 1,
              minWidth: 0,
              height: t.size.control - 4,
              padding: [0, 4],
              radius: t.radius.sm,
              background: t.color.surface.input,
              border: { width: t.stroke.hairline, color: t.color.focus.ring },
              color: t.color.text.primary,
            },
            onBlur: () => endRename(undefined),
          }
        : {
            key: "name",
            style: {
              flexGrow: 1,
              flexShrink: 1,
              minWidth: 0,
              color: r.context || r.sceneId === undefined ? t.color.text.tertiary : undefined,
            },
            text: verbatim({ content: name, style: caption }),
          };
    return {
      key: `row-${r.entity}`,
      role: "treeitem",
      name,
      states: { selected, ...(r.fold !== "none" && { expanded: r.fold === "open" }) },
      ...(r.sceneId === undefined && {
        tooltip: { title: name, description: msg.hierarchy.noSceneId },
      }),
      style: { padding: [0, 4] },
      children: [
        {
          key: "body",
          style: {
            flexGrow: 1,
            flexDirection: "row",
            alignItems: "center",
            gap: 4,
            padding: [0, 8, 0, 8 + r.depth * t.size.indent],
            radius: t.radius.sm,
            background,
            color: drop.dragged ? t.color.text.tertiary : t.color.text.primary,
            ...(drop.into && {
              background: t.color.accent.muted,
              border: { width: t.stroke.hairline, color: t.color.accent.base },
            }),
          },
          variants: {
            hover: {
              background: background
                ? composite(t.color.state.hover, background)
                : t.color.state.hover,
            },
          },
          children: [
            {
              key: "chevron",
              style: {
                width: 16,
                height: 16,
                flexShrink: 0,
                alignItems: "center",
                justifyContent: "center",
                color: t.color.text.tertiary,
              },
              children:
                r.fold === "none"
                  ? []
                  : [
                      {
                        ...icon(
                          r.fold === "open" ? "chevron-down" : "chevron-right",
                          t.size.iconSm,
                        ),
                        key: "icon",
                      },
                    ],
              ...(r.fold !== "none" && {
                onPointerDown: (e) => e.stop(),
                onClick: (e) => {
                  e.stop();
                  toggle(r, (e.modifiers & SHIFT) !== 0);
                },
              }),
            },
            {
              ...icon(r.icon, t.size.icon),
              key: "kind",
              style: {
                flexShrink: 0,
                margin: [0, 4, 0, 0],
                color: selected ? t.color.text.primary : t.color.text.secondary,
              },
            },
            label,
            ...(eye
              ? [
                  {
                    key: "eye",
                    role: "button",
                    name: msg.commands.hierarchyToggleHidden,
                    states: { checked: isHidden },
                    tooltip: ctx.commandTooltip("hierarchy.toggle-hidden"),
                    style: {
                      width: 20,
                      height: 20,
                      flexShrink: 0,
                      alignItems: "center",
                      justifyContent: "center",
                      radius: t.radius.sm,
                      color: isHidden ? t.color.text.tertiary : t.color.text.secondary,
                    },
                    variants: { hover: { color: t.color.text.primary } },
                    children: [
                      { ...icon(isHidden ? "hidden" : "visible", t.size.iconSm), key: "icon" },
                    ],
                    onPointerDown: (e) => e.stop(),
                    onClick: (e) => {
                      e.stop();
                      run("hierarchy.toggle-hidden", { entities: [r.key] });
                    },
                  } satisfies UiNode,
                ]
              : []),
          ],
        },
      ],
      onPointerDown(e) {
        if (e.button === 0) list.press(r.key, e.modifiers);
      },
      onClick(e) {
        list.release(r.key, false);
        if (e.clickCount === 2) run("viewport.frame-selection");
      },
      onRightClick(e) {
        if (!selected) {
          list.press(r.key, 0);
          list.release(r.key, false);
        }
        options.menus.open({
          entries: menu(r),
          anchor: [e.x, e.y],
          placement: "bottom-start",
          offset: 2,
          keyboard: e.keyboard === true,
          source: "context-menu",
        });
      },
      onPointerEnter() {
        hovered = r.key;
        rebuild();
      },
      onPointerLeave() {
        if (hovered === r.key) hovered = undefined;
        rebuild();
      },
      ...(r.sceneId !== undefined && { drag: dnd.rowDrag(dropRow(r), r.sceneId) }),
      ...(r.fold === "closed" && {
        hoverIntent: {
          delay: t.motion.delay.dragExpand,
          duringDrag: true,
          onIntent: () => setOpen([r.key], true),
        },
      }),
    };
  }

  /** The insertion line of `drop`, from the indent of its depth to the rows' right edge. */
  function line({ t }: BuildContext, drop: Extract<HierarchyDrop, { kind: "line" }>): UiNode {
    const s = surface();
    const tree = s?.tree.findKey(TREE);
    const panel = s?.tree.findKey("hierarchy");
    if (!s || !tree || !panel) return { key: "insertion-line" };
    const scroll = s.tree.scrollPosition(tree.id)[1] ?? 0;
    const x = tree.x - panel.x + INSET + drop.depth * indent;
    const y = tree.y - panel.y + drop.boundary * rowHeight - scroll;
    return insertionLine(t, x, y, tree.x - panel.x + tree.width - 4 - x);
  }

  /** Opens or folds `r`, with every row below it when `deep`. */
  function toggle(r: HierarchyRow, deep: boolean) {
    const index = options.index();
    if (!index) return;
    setOpen(deep ? subtree(index, r.entity) : [r.key], r.fold !== "open");
  }

  /** Arrow keys, Home, End, the page keys, Space and Enter on the row the focus is on. */
  function key(e: { readonly key: string; readonly modifiers: number; stop(): void }): void {
    const s = surface();
    const focused = s?.controller.state.focusedId;
    const at = focused == null ? undefined : s?.tree.virtualIndexOf(focused);
    const shown = rows();
    const r = at === undefined ? undefined : shown[at];
    if (!s || at === undefined || !r || e.modifiers & ALT) return;
    const go = (to: number) => {
      const id = shown[to]?.key;
      if (id === undefined) return;
      list.press(id, 0);
      list.release(id, false);
      s.controller.focusIndex(s.tree, treeId(s.tree), to);
    };
    const deep = (e.modifiers & SHIFT) !== 0;
    if (e.key === "ArrowRight" && !(e.modifiers & CTRL)) {
      if (r.fold === "closed" || (deep && r.fold === "open"))
        toggle({ ...r, fold: "closed" }, deep);
      else if (r.fold === "open") go(at + 1);
    } else if (e.key === "ArrowLeft" && !(e.modifiers & CTRL)) {
      if (r.fold === "open" || (deep && r.fold === "closed")) toggle({ ...r, fold: "open" }, deep);
      else {
        const up = shown.findLastIndex((p, i) => i < at && p.depth < r.depth);
        if (up >= 0) go(up);
      }
    } else if (e.key === "Enter" && e.modifiers === 0) {
      run("viewport.frame-selection");
    } else {
      const page = Math.max(1, Math.floor((s.tree.findKey(TREE)?.height ?? 0) / rowHeight) - 1);
      const to = list.key(e, at, page);
      if (to === undefined) return;
      s.controller.focusIndex(s.tree, treeId(s.tree), to);
    }
    e.stop();
  }
  const treeId = (tree: UiTree) => tree.findKey(TREE)?.id ?? "";
  let rowHeight = 24;

  function toolbar(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const index = options.index();
    const types = index
      ? [
          ...new Set(
            index.order.flatMap((e) =>
              index
                .componentsOf(e)
                .filter((c) => !derived?.has(c))
                .map(shortName),
            ),
          ),
        ].sort()
      : [];
    return {
      key: "hierarchy-toolbar",
      role: "toolbar",
      name: msg.hierarchy.filter,
      style: {
        height: t.size.toolbar,
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8],
      },
      children: [
        {
          key: "filter-box",
          style: {
            flexGrow: 1,
            flexShrink: 1,
            minWidth: 60,
            height: t.size.control,
            flexDirection: "row",
            alignItems: "center",
            gap: 4,
            padding: [0, 8, 0, 6],
            radius: t.radius.sm,
            background: t.color.surface.input,
            border: { width: t.stroke.hairline, color: t.color.border.default },
          },
          children: [
            {
              ...icon("search", t.size.iconSm),
              key: "icon",
              style: { flexShrink: 0, color: t.color.text.tertiary },
            },
            {
              key: FILTER,
              role: "textbox",
              name: msg.hierarchy.filter,
              textInput: {
                value: text,
                placeholder: msg.hierarchy.filter,
                style: {
                  family: "ui",
                  size: t.type.body.fontSize,
                  lineHeight: t.type.body.lineHeight,
                },
                onChange(value) {
                  text = value;
                  rebuild();
                },
                onEscape() {
                  text = "";
                  focusTree = true;
                  rebuild();
                  requestFrame();
                },
              },
              style: { flexGrow: 1, minWidth: 0, color: t.color.text.primary },
            },
          ],
        },
        {
          key: "filter-type",
          role: "button",
          name: msg.hierarchy.filterType,
          states: { checked: /(^|\s)t:/.test(text) },
          tooltip: { title: msg.hierarchy.filterType },
          style: {
            width: t.size.control,
            height: t.size.control,
            flexShrink: 0,
            radius: t.radius.sm,
            alignItems: "center",
            justifyContent: "center",
            color: /(^|\s)t:/.test(text) ? t.color.accent.base : t.color.text.secondary,
          },
          variants: {
            hover: { background: t.color.state.hover, color: t.color.text.primary },
            press: { background: t.color.state.press, color: t.color.text.primary },
          },
          children: [{ ...icon("filter", t.size.icon), key: "icon" }],
          ...options.menus.button(() => ({
            entries: types.map((type) => {
              const word = `t:${type}`;
              const words = text.split(/\s+/).filter((w) => w !== "");
              const on = words.includes(word);
              return {
                command: "hierarchy.filter",
                key: type,
                label: () => type,
                checked: () => on,
                args: { text: (on ? words.filter((w) => w !== word) : [...words, word]).join(" ") },
              };
            }),
            placement: "bottom-end",
            offset: 4,
            source: "menu",
          })),
        },
      ],
    };
  }

  function empty(ctx: BuildContext, message: string, create: boolean): UiNode {
    const { t, msg } = ctx;
    const action = (key: string, title: string, command: string): UiNode => ({
      key,
      role: "button",
      name: title,
      tooltip: ctx.commandTooltip(command),
      style: {
        height: t.size.control,
        padding: [0, 8],
        radius: t.radius.sm,
        alignItems: "center",
        justifyContent: "center",
        background: t.color.surface.raised,
        color: t.color.text.primary,
      },
      variants: {
        hover: { background: composite(t.color.state.hover, t.color.surface.raised) },
      },
      text: {
        content: title,
        style: { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight },
      },
      onClick: () => run(command),
    });
    return {
      key: "hierarchy-empty",
      style: {
        flexGrow: 1,
        alignItems: "center",
        justifyContent: "center",
        gap: 8,
        padding: t.size.pad.panel,
        color: t.color.text.tertiary,
      },
      children: [
        {
          key: "message",
          text: {
            content: message,
            style: { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight },
          },
        },
        ...(create
          ? [
              action("create", msg.commands.entityCreateEmpty, "entity.create-empty"),
              action("add-from-assets", msg.common.addFromAssets, "panel.focus.assets"),
            ]
          : []),
      ],
    };
  }

  /** Resends Render Hiding when the hidden rows or the Entities below them change. */
  function syncHidden(index: EntityIndex) {
    const entities = [...hidden].flatMap((key) => {
      const e = key.startsWith("#") ? Number(key.slice(1)) : index.entityOf(key);
      if (e === undefined) return [];
      const below = (x: number): number[] => [x, ...index.childrenOf(x).flatMap(below)];
      return below(e);
    });
    // The Play App starts with nothing hidden, so Play sends it the rows hidden in main.
    const sent = JSON.stringify([options.playing(), entities]);
    if (sent === lastHidden) return;
    lastHidden = sent;
    void options.call("render.set_hidden", { entities }).catch(() => {});
  }

  /** The top-most of the selected Entities, each with whatever is below it, in Hierarchy order. */
  function topMost(ids: readonly string[]): string[] {
    const index = options.index();
    if (!index) return [...ids];
    const chosen = new Set(ids.flatMap((id) => index.entityOf(id) ?? []));
    return index.order.flatMap((e) => {
      if (!chosen.has(e)) return [];
      for (let a = index.parentOf(e); a !== undefined; a = index.parentOf(a))
        if (chosen.has(a)) return [];
      return [rowKey(index, e)];
    });
  }

  const hierarchy: Hierarchy = {
    async load(): Promise<void> {
      derived = undefined;
      open.clear();
      openVersion++;
      const stored = await options.store?.read().catch(() => undefined);
      if (stored === undefined) return;
      let expanded: unknown;
      try {
        expanded = parseToml(stored).expanded;
      } catch {
        return;
      }
      if (!Array.isArray(expanded)) return;
      for (const key of expanded) if (typeof key === "string") open.add(key);
      openVersion++;
    },

    build(ctx: BuildContext): UiNode {
      const { t, msg } = ctx;
      rowHeight = t.size.row;
      indent = t.size.indent;
      const shown = rows();
      const { drop, dragged } = dropOver();
      const s = surface();
      const focused = s !== undefined && s.controller.focusedPanel(s.tree) === PANEL;
      const filtered = text.trim() !== "";
      const body: UiNode =
        options.index() === undefined
          ? { key: "hierarchy-empty", style: { flexGrow: 1 } }
          : shown.length === 0
            ? empty(ctx, filtered ? msg.hierarchy.noMatches : msg.hierarchy.empty, !filtered)
            : {
                ...virtualList({
                  key: TREE,
                  count: shown.length,
                  rowHeight: t.size.row,
                  row: (i) => {
                    const r = shown[i] as HierarchyRow;
                    return rowNode(ctx, r, focused, {
                      into: drop?.kind === "into" && drop.row === i,
                      dragged: r.sceneId !== undefined && dragged.has(r.sceneId),
                    });
                  },
                  style: { flexGrow: 1, flexBasis: 0, minHeight: 0, padding: [0, 0, 8, 0] },
                }),
                role: "tree",
                name: msg.panels.hierarchy,
                focusable: true,
                defaultFocus: true,
                onKeyDown: key,
                drop: dnd.listDrop,
                onPointerDown(e) {
                  if (e.targetId === e.nodeId && e.button === 0) list.press(null, e.modifiers);
                },
                onRightClick(e) {
                  if (e.targetId !== e.nodeId) return;
                  options.menus.open({
                    entries: menu(undefined),
                    anchor: [e.x, e.y],
                    placement: "bottom-start",
                    offset: 2,
                    keyboard: e.keyboard === true,
                    source: "context-menu",
                  });
                },
              };
      return {
        key: "hierarchy",
        style: { position: "relative", flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [toolbar(ctx), body, ...(drop?.kind === "line" ? [line(ctx, drop)] : [])],
      };
    },

    actions(ctx: BuildContext): readonly UiNode[] {
      const { t, msg } = ctx;
      return [
        {
          key: "hierarchy-create",
          role: "button",
          name: msg.commands.entityCreateEmpty,
          tooltip: ctx.commandTooltip("entity.create-empty"),
          style: {
            width: t.size.control,
            height: t.size.control,
            radius: t.radius.sm,
            alignItems: "center",
            justifyContent: "center",
            color: t.color.text.secondary,
          },
          variants: {
            hover: { background: t.color.state.hover, color: t.color.text.primary },
            press: { background: t.color.state.press, color: t.color.text.primary },
          },
          children: [{ ...icon("add", t.size.icon), key: "icon" }],
          onClick: () => run("entity.create-empty"),
        },
      ];
    },

    shown(): Optional<readonly string[]> {
      const s = surface();
      if (text.trim() === "" || !s || s.controller.focusedPanel(s.tree) !== PANEL) return undefined;
      return rows().flatMap((r) => (r.sceneId === undefined ? [] : [r.sceneId]));
    },

    frame(): void {
      const s = surface();
      const index = options.index();
      if (!s || !index) return;
      // A drag over the rows draws its insertion line, its target row and its dimmed sources.
      const { drop, dragged } = dropOver();
      const dropState = JSON.stringify([drop ?? null, [...dragged]]);
      if (dropState !== drawnDrop) {
        drawnDrop = dropState;
        rebuild();
      }
      const active = selection.current.active;
      // An Entity just spawned is revealed once the index has read it.
      if (active !== revealed && (active === null || reveal(active))) revealed = active;
      const tree = s.tree.findKey(TREE);
      const shown = rows();
      if (centre !== undefined && tree) {
        const at = shown.findIndex((r) => r.key === centre);
        centre = undefined;
        if (at >= 0) {
          const [x, y] = s.tree.scrollPosition(tree.id);
          const top = at * rowHeight;
          if (top < y || top + rowHeight > y + tree.height) {
            const middle = top + rowHeight / 2 - tree.height / 2;
            s.tree.scrollTo(
              tree.id,
              x,
              Math.max(0, Math.min(tree.scrollHeight - tree.height, middle)),
            );
            requestFrame();
          }
        }
      }
      if (focusTree && tree) {
        s.controller.focus(s.tree, tree.id);
        focusTree = false;
      }
      if (derived === undefined && !readingSchema) {
        readingSchema = true;
        void options
          .call("registry.schema", {})
          .then((read) => {
            const components = (read as { components: Record<string, JsonObject> }).components;
            derived = new Set(
              Object.keys(components).filter(
                (c) => (components[c]?.["x-icicle"] as Optional<JsonObject>)?.derived === true,
              ),
            );
          })
          .catch(() => {})
          .finally(() => {
            readingSchema = false;
          });
      }
      if (focusFilter) {
        const box = s.tree.findKey(FILTER);
        if (box) {
          s.controller.focus(s.tree, box.id);
          focusFilter = false;
        }
      }
      if (focusRename) {
        const field = s.tree.findKey(RENAME);
        if (field) {
          s.controller.focus(s.tree, field.id);
          focusRename = false;
        } else requestFrame();
      }
      if (focusRow !== undefined && tree) {
        const at = shown.findIndex((r) => r.entity === focusRow);
        focusRow = undefined;
        if (at >= 0) s.controller.focusIndex(s.tree, tree.id, at);
      }
      syncHidden(index);
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      const needsSelection = (ctx: CommandContext) =>
        ctx.selection.current.ids.length === 0
          ? (m: Messages) => m.commands.requiresSelection
          : undefined;
      commands.register({
        id: "hierarchy.filter",
        title: (m) => m.commands.hierarchyFilter,
        params: filterArgs,
        async run(ctx, args: SchemaValue<typeof filterArgs>) {
          if (args.text !== undefined) text = args.text;
          await commands.run("panel.focus.hierarchy", undefined, ctx.source, false);
          focusFilter = true;
          rebuild();
          requestFrame();
        },
      });
      commands.register({
        id: "hierarchy.toggle-hidden",
        title: (m) => m.commands.hierarchyToggleHidden,
        icon: "hidden",
        params: entitiesArgs,
        run(ctx, args: SchemaValue<typeof entitiesArgs>) {
          const keys = args.entities ?? ctx.selection.current.ids;
          const hide = keys.some((k) => !hidden.has(k));
          for (const k of keys) {
            if (hide) hidden.add(k);
            else hidden.delete(k);
          }
          rebuild();
          requestFrame();
          return { hidden: [...hidden] };
        },
      });
      commands.register({
        id: "entity.delete",
        title: (m) => m.commands.entityDelete,
        icon: "delete",
        enabled: needsSelection,
        async run(ctx) {
          const ops = topMost(ctx.selection.current.ids).map((id) => ({
            op: "despawn",
            entity: entityRef(id),
          }));
          await ctx.call(ctx.world, "world.apply", { ops });
          ctx.selection.set(NO_SELECTION);
        },
      });
      commands.register({
        id: "entity.duplicate",
        title: (m) => m.commands.entityDuplicate,
        enabled: needsSelection,
        async run(ctx) {
          const copies: string[] = [];
          for (const entity of topMost(ctx.selection.current.ids)) {
            const copy = (await ctx.call(ctx.world, "world.duplicate", {
              entity: entityRef(entity),
            })) as {
              sceneId?: Optional<string>;
            };
            if (copy.sceneId !== undefined) copies.push(copy.sceneId);
          }
          ctx.selection.set(selectionOf(copies));
          return { entities: copies };
        },
      });
      commands.register({
        id: "entity.create-child",
        title: (m) => m.commands.entityCreateChild,
        icon: "entity",
        enabled: needsSelection,
        async run(ctx) {
          const parent = ctx.selection.current.active as string;
          const sceneId = `entity-${crypto.randomUUID().slice(0, 8)}`;
          const applied = (await ctx.call(ctx.world, "world.apply", {
            ops: [
              {
                op: "spawn",
                sceneId,
                components: { "icicle.Transform": {}, "icicle.ChildOf": { parent } },
              },
            ],
          })) as Applied;
          setOpen([parent], true);
          ctx.selection.set(selectionOf([sceneId]));
          return { entity: applied.results[0]?.entity ?? null, sceneId };
        },
      });
      commands.register({
        id: "entity.rename",
        title: (m) => m.commands.entityRename,
        params: renameArgs,
        // Asking renames the Active Entity in its row, whose Enter runs the command with args.
        async ask(ctx) {
          const active = ctx.selection.current.active;
          if (active === null) return undefined;
          await commands.run("panel.focus.hierarchy", undefined, ctx.source, false);
          startRename(active);
          return undefined;
        },
        async run(ctx, { entity, name }: SchemaValue<typeof renameArgs>) {
          await ctx.call(ctx.world, "world.apply", {
            ops: [{ op: "insert", entity, components: { "icicle.SceneId": name } }],
          });
          for (const set of [open, hidden]) {
            if (set.delete(entity)) set.add(name);
          }
          const { ids, active } = ctx.selection.current;
          if (ids.includes(entity)) {
            const swap = (id: string) => (id === entity ? name : id);
            ctx.selection.set(selectionOf(ids.map(swap), active === null ? null : swap(active)));
          }
          if (open.has(name)) save();
        },
      });
    },
  };
  return hierarchy;
}
