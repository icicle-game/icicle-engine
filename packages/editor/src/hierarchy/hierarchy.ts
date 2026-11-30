import {
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  parseToml,
  type SchemaValue,
  schema,
  tomlText,
} from "@icicle-engine/core";
import { icon, type UiKeyEvent, type UiNode, type UiSurface, virtualList } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry, SelectionStore } from "../commands/registry.ts";
import { commandLink, emptyState, iconButton, rowHover, textStyle } from "../controls/controls.ts";
import { createFilter } from "../controls/filter.ts";
import { createList } from "../controls/list.ts";
import { hierarchyDnd, insertionLine } from "../dnd/hierarchy.ts";
import type { DropPointer, DropRow, HierarchyDrop } from "../dnd/hierarchy-drop.ts";
import { entitiesOf } from "../dnd/payloads.ts";
import type { LayoutStore } from "../dock/dock.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import type { EntityIndex } from "../selection/entities.ts";
import { entityNumber, selectionId } from "../selection/ids.ts";
import { NO_SELECTION, type Selection, selectionOf } from "../selection/selection.ts";
import { type HierarchyRow, hierarchyRows, shortName } from "./rows.ts";

const TREE = "hierarchy-tree";
const FILTER = "hierarchy-filter";
const PANEL = "hierarchy";
/** Logical pixels from a row's left edge to where its depth-0 content starts: its inset and padding. */
const INSET = 4 + 8;
const SHIFT = 1;
const CTRL = 2;

export interface HierarchyOptions {
  readonly selection: SelectionStore;
  /** The edited App, which a drop of Assets on the rows writes, so none drops while playing. */
  readonly main: AppSession;
  /** The shown App: the edited App, or the Play App while playing. */
  readonly world: () => AppSession;
  /** Where the Project keeps which rows are open; none keeps it in memory. */
  readonly store?: Optional<LayoutStore>;
  readonly surface: () => Optional<UiSurface>;
  readonly menus: Menus;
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
   * Once a frame: reveals an Entity made Active elsewhere, focuses what was asked for and resends
   * Render Hiding.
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
  const { selection, surface, rebuild, requestFrame, main, world } = options;
  /** The shown App's Entities as last read; read again, which rebuilds the UI, once they changed. */
  const entities = (): Optional<EntityIndex> => {
    void world()
      .index()
      .catch(() => {});
    return world().lastIndex;
  };
  let registry: Optional<CommandRegistry>;
  /** The keys of the rows whose children show. */
  const open = new Set<string>();
  let openVersion = 0;
  /** The keys of the rows Render Hiding keeps out of the Viewport. */
  const hidden = new Set<string>();
  // The number of an Entity without a Scene Id is another Entity's in another App.
  main.onReplaced(() => {
    for (const key of hidden) if (entityNumber(key) !== undefined) hidden.delete(key);
  });
  let hovered: Optional<string>;
  /** The derived Components, such as GlobalTransform, which the type filter leaves out; once read. */
  let derived: Optional<ReadonlySet<string>>;
  /** The read of the schema `derived` is from. */
  let schemaRead: Optional<Promise<unknown>>;
  /** The Active Entity last seen, so one made Active elsewhere is revealed. */
  let revealed: Nullable<string> = null;
  let view: Optional<{
    readonly index: EntityIndex;
    readonly version: number;
    readonly text: string;
    readonly rows: readonly HierarchyRow[];
  }>;

  /** The rows shown, as of the last Entity index read. */
  function rows(): readonly HierarchyRow[] {
    const index = entities();
    if (!index) return [];
    if (view?.index === index && view.version === openVersion && view.text === filter.text)
      return view.rows;
    view = {
      index,
      version: openVersion,
      text: filter.text,
      rows: hierarchyRows(index, (k) => open.has(k), filter.text),
    };
    return view.rows;
  }

  function save() {
    openVersion++;
    const expanded = [...open].filter((k) => entityNumber(k) === undefined).sort();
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
    index.idOf(entity),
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
  const list = createList<string>({
    panel: PANEL,
    key: TREE,
    rows: () => rows().map((r) => r.key),
    get: () => selection.current,
    set: select,
    surface,
    rebuild,
    requestFrame,
    activate: () => run("viewport.frame-selection"),
    menus: options.menus,
    menu,
    rename: {
      label: (m) => m.hierarchy.rename,
      name: (id) => (entityNumber(id) === undefined ? id : ""),
      commit: (entity, name) =>
        void registry?.run("entity.rename", { entity, name }, "button", false),
    },
  });
  const filter = createFilter({
    panel: PANEL,
    key: FILTER,
    name: (m) => m.hierarchy.filter,
    surface,
    rebuild,
    focusList: () => list.focus(),
  });
  const run = (id: string, args?: JsonValue) => void registry?.run(id, args, "button", true);

  let indent = 16;
  /** The drop and dragged rows last drawn, so a frame that changes them builds again. */
  let drawnDrop = "";
  const dropRow = (r: HierarchyRow): DropRow => {
    const index = entities();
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
  const held = (code: string) => surface()?.state.pressedKeys.has(code) === true;
  const dnd = hierarchyDnd({
    rows: () => rows().map(dropRow),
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
    undo: main.undo,
    assets: () => world() === main,
  });
  /** The drop a drag over the rows would make, and the Entities it drags. */
  function dropOver(): {
    readonly drop: Optional<HierarchyDrop>;
    readonly dragged: ReadonlySet<string>;
  } {
    const s = surface();
    const drag = s?.state.drag;
    if (!s || !drag) return { drop: undefined, dragged: new Set() };
    const over = drag.targetId !== null && drag.targetId === s.tree.findKey(TREE)?.id;
    return {
      drop: over ? (drag.feedback as unknown as HierarchyDrop) : undefined,
      dragged: new Set(entitiesOf(drag.payload)?.sceneIds),
    };
  }

  /**
   * Opens the ancestors of `sceneId`'s Entity and reveals its row; false while the index does not
   * know it yet.
   */
  function reveal(sceneId: string): boolean {
    const index = entities();
    const entity = index?.entityOf(sceneId);
    if (!index || entity === undefined) return false;
    const up: string[] = [];
    for (let a = index.parentOf(entity); a !== undefined; a = index.parentOf(a))
      up.push(index.idOf(a));
    setOpen(up, true);
    list.reveal(sceneId);
    return true;
  }

  /** Renames `id` in its row, past a filter that hides it. */
  function startRename(id: string) {
    reveal(id);
    if (!rows().some((r) => r.key === id)) filter.text = "";
    list.startRename(id);
  }

  function menu(row: Nullable<string>): MenuEntry[] {
    const create: MenuEntry = {
      submenu: "create",
      title: (m) => m.menus.create,
      items: [{ command: "entity.create-empty" }, { command: "entity.create-child" }],
    };
    if (row === null) return [create];
    return [
      create,
      "-",
      { command: "entity.rename" },
      { command: "entity.duplicate" },
      { command: "entity.delete" },
      "-",
      { command: "hierarchy.toggle-hidden", args: { entities: [row] } },
      { command: "viewport.frame-selection" },
    ];
  }

  function rowNode(
    ctx: BuildContext,
    r: HierarchyRow,
    drop: { readonly into: boolean; readonly dragged: boolean },
  ): UiNode {
    const { t, msg } = ctx;
    const background = list.background(t, r.key);
    const selected = background !== undefined;
    const name = r.sceneId ?? msg.hierarchy.unnamed({ entity: r.entity });
    const isHidden = hidden.has(r.key);
    const eye = isHidden || selected || hovered === r.key;
    const label: UiNode = list.renameBox(ctx, r.key, "body", {
      flexGrow: 1,
      height: t.size.control - 4,
    }) ?? {
      key: "name",
      style: {
        flexGrow: 1,
        flexShrink: 1,
        minWidth: 0,
        color: r.context || r.sceneId === undefined ? t.color.text.tertiary : undefined,
      },
      text: verbatim({ content: name, style: textStyle(t.type.body) }),
    };
    return list.row(r.key, {
      key: `row-${r.entity}`,
      role: "treeitem",
      name,
      states: { ...(r.fold !== "none" && { expanded: r.fold === "open" }) },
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
          variants: rowHover(t, background),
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
                    ...iconButton(t, {
                      key: "eye",
                      icon: isHidden ? "hidden" : "visible",
                      tooltip: ctx.commandTooltip("hierarchy.toggle-hidden"),
                      size: t.size.controlSm,
                      ...(isHidden && { color: t.color.text.tertiary }),
                      onPointerDown: (e) => e.stop(),
                      onClick(e) {
                        e.stop();
                        run("hierarchy.toggle-hidden", { entities: [r.key] });
                      },
                    }),
                    states: { checked: isHidden },
                  },
                ]
              : []),
          ],
        },
      ],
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
    });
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
    const index = entities();
    if (!index) return;
    setOpen(deep ? subtree(index, r.entity) : [r.key], r.fold !== "open");
  }

  /** Right and Left open and fold the row at `at` or move to its child and parent; Enter frames it. */
  function key(e: UiKeyEvent, _id: string, at: number): boolean {
    const shown = rows();
    const r = shown[at];
    const go = (to: Optional<HierarchyRow>) => to && list.go(to.key);
    const deep = (e.modifiers & SHIFT) !== 0;
    if (r && e.key === "ArrowRight" && !(e.modifiers & CTRL)) {
      if (r.fold === "closed" || (deep && r.fold === "open"))
        toggle({ ...r, fold: "closed" }, deep);
      else if (r.fold === "open") go(shown[at + 1]);
    } else if (r && e.key === "ArrowLeft" && !(e.modifiers & CTRL)) {
      if (r.fold === "open" || (deep && r.fold === "closed")) toggle({ ...r, fold: "open" }, deep);
      else go(shown.findLast((p, i) => i < at && p.depth < r.depth));
    } else if (e.key === "Enter" && e.modifiers === 0) run("viewport.frame-selection");
    else return false;
    return true;
  }
  let rowHeight = 24;

  function toolbar(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const index = entities();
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
        filter.node(ctx),
        iconButton(t, {
          key: "filter-type",
          icon: "filter",
          tooltip: { title: msg.hierarchy.filterType },
          on: /(^|\s)t:/.test(filter.text),
          ...options.menus.button(() =>
            types.map((type) => {
              const word = `t:${type}`;
              const words = filter.text.split(/\s+/).filter((w) => w !== "");
              const on = words.includes(word);
              return {
                command: "hierarchy.filter",
                key: type,
                label: () => type,
                checked: () => on,
                args: { text: (on ? words.filter((w) => w !== word) : [...words, word]).join(" ") },
              };
            }),
          ),
        }),
      ],
    };
  }

  /** Sends Render Hiding as the hidden rows or the Entities below them change; a Play App gets main's. */
  function syncHidden(index: EntityIndex) {
    const hides = [...hidden].flatMap((key) => {
      const e = index.entityOf(key);
      if (e === undefined) return [];
      const below = (x: number): number[] => [x, ...index.childrenOf(x).flatMap(below)];
      return below(e);
    });
    world().sync("hidden", "render.set_hidden", { entities: hides });
  }

  /** The top-most of the selected Entities, each with whatever is below it, in Hierarchy order. */
  function topMost(ids: readonly string[]): string[] {
    const index = entities();
    if (!index) return [...ids];
    const chosen = new Set(ids.flatMap((id) => index.entityOf(id) ?? []));
    return index.order.flatMap((e) => {
      if (!chosen.has(e)) return [];
      for (let a = index.parentOf(e); a !== undefined; a = index.parentOf(a))
        if (chosen.has(a)) return [];
      return [index.idOf(e)];
    });
  }

  const hierarchy: Hierarchy = {
    async load(): Promise<void> {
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
      const filtered = filter.text.trim() !== "";
      const links = () => [
        commandLink(ctx, "entity.create-empty", run),
        commandLink(ctx, "panel.focus.assets", run, msg.common.addFromAssets),
      ];
      const body: UiNode =
        entities() === undefined
          ? { key: "hierarchy-empty", style: { flexGrow: 1 } }
          : shown.length === 0
            ? emptyState(
                ctx,
                "hierarchy-empty",
                filtered ? msg.hierarchy.noMatches : msg.hierarchy.empty,
                { actions: filtered ? [] : links() },
              )
            : list.node(
                {
                  ...virtualList({
                    key: TREE,
                    count: shown.length,
                    rowHeight: t.size.row,
                    row: (i) => {
                      const r = shown[i] as HierarchyRow;
                      return rowNode(ctx, r, {
                        into: drop?.kind === "into" && drop.row === i,
                        dragged: dragged.has(r.key),
                      });
                    },
                    style: { flexGrow: 1, flexBasis: 0, minHeight: 0, padding: [0, 0, 8, 0] },
                  }),
                  role: "tree",
                  name: msg.panels.hierarchy,
                  drop: dnd.listDrop,
                },
                key,
              );
      return {
        key: "hierarchy",
        style: { position: "relative", flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [toolbar(ctx), body, ...(drop?.kind === "line" ? [line(ctx, drop)] : [])],
      };
    },

    actions(ctx: BuildContext): readonly UiNode[] {
      return [
        iconButton(ctx.t, {
          key: "hierarchy-create",
          icon: "add",
          tooltip: ctx.commandTooltip("entity.create-empty"),
          onClick: () => run("entity.create-empty"),
        }),
      ];
    },

    shown(): Optional<readonly string[]> {
      const s = surface();
      if (filter.text.trim() === "" || !s || s.focusedPanel() !== PANEL) return undefined;
      return rows().flatMap((r) => (r.sceneId === undefined ? [] : [r.sceneId]));
    },

    frame(): void {
      const s = surface();
      const index = entities();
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
      list.frame();
      const read = world().once("registry.schema");
      if (read !== schemaRead) {
        schemaRead = read;
        void read.then(
          ({ components }) => {
            if (read !== schemaRead) return;
            derived = new Set(
              Object.keys(components).filter(
                (c) =>
                  ((components[c] as JsonObject)["x-icicle"] as Optional<JsonObject>)?.derived ===
                  true,
              ),
            );
          },
          () => {
            if (read === schemaRead) schemaRead = undefined;
          },
        );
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
          if (args.text !== undefined) filter.text = args.text;
          await filter.focus(commands, ctx.source);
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
          const ops = topMost(ctx.selection.current.ids).map((entity) => ({
            op: "despawn" as const,
            entity,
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
            const copy = await ctx.call(ctx.world, "world.duplicate", { entity });
            copies.push(selectionId(copy.entity, copy.sceneId));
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
          const applied = await ctx.call(ctx.world, "world.apply", {
            ops: [
              { op: "spawn", sceneId, components: { "icicle.Transform": {} } },
              { op: "reparent", entity: sceneId, parent },
            ],
          });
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
