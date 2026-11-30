import {
  InputModifier,
  type JsonValue,
  type Optional,
  parseToml,
  type SchemaValue,
  schema,
  tomlText,
} from "@icicle-engine/core";
import {
  composite,
  icon,
  type UiDrop,
  type UiInteractionController,
  type UiNode,
  type UiTree,
  virtualGrid,
  virtualList,
} from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandContext, CommandRegistry, QuickPickItem } from "../commands/registry.ts";
import { placedAsset } from "../dnd/drop-recipes.ts";
import { assetsOf, assetsPayload, filesOf } from "../dnd/payloads.ts";
import type { LayoutStore } from "../dock/dock.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import { EDITED_APP } from "../panels.ts";
import { createListSelection } from "../selection/list.ts";
import { NO_SELECTION, type Selection, selectionOf } from "../selection/selection.ts";
import {
  type AssetEntry,
  assetKind,
  assetLook,
  entriesIn,
  folderOf,
  type KindTable,
  projectFiles,
} from "./entries.ts";
import { createThumbnails, thumbnailRef } from "./thumbnails.ts";

const PANEL = "assets";
const ITEMS = "assets-items";
const FILTER = "assets-filter";
const RENAME = "assets-rename";
const { Control: CTRL, Alt: ALT } = InputModifier;
/** Space between tiles, both ways. */
const GAP = 8;

export interface AssetsOptions {
  /** The edited App, whose Project's files it shows. */
  readonly main: AppSession;
  readonly surface: () => Optional<{
    readonly tree: UiTree;
    readonly controller: UiInteractionController;
  }>;
  readonly menus: Menus;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
  /** Hears each change of the Asset Selection, which the Inspector follows. */
  readonly changed?: Optional<(selection: Selection) => void>;
  /** Whether the edited App's Host answers the Host Method `method`. */
  readonly can?: Optional<(method: string) => boolean>;
  /** Imports system files into `folder` through `host.import_files`; the Asset Paths of the copies. */
  readonly importFiles?: Optional<(paths: readonly string[], folder: string) => Promise<unknown>>;
  /** Where the Project keeps the folder shown, the view and the Thumbnail size; none keeps them in memory. */
  readonly store?: Optional<LayoutStore>;
  /** Told of the Asset Paths `asset.file_changes` gave, such as for other Thumbnails to draw again. */
  readonly filesChanged?: Optional<(paths: readonly string[]) => void>;
}

/** The Assets Panel, as the Editor App wires it in. */
export interface AssetBrowser {
  build(ctx: BuildContext): UiNode;
  actions(ctx: BuildContext): readonly UiNode[];
  /** The folder shown, relative to the asset root: where imports go. */
  folder(): string;
  /** The Asset Selection: the Asset Paths of the selected files and folders. */
  selected(): readonly string[];
  /** Reads the Project's files again when the edited App tells of changed ones, or first. */
  pull(): Promise<void>;
  /** Forgets the Project shown, for another one: its files, folder, history and selection. */
  reset(): void;
  /** Reads the folder shown, the view and the Thumbnail size the Project kept. */
  load(): Promise<void>;
  /** Once a frame, after the UI is laid out: focuses the field or item asked for. */
  frame(): void;
  /** Go to Asset's choices: the Project's files by path. */
  quickOpen(): QuickPickItem<{ readonly path: string }>[];
  register(commands: CommandRegistry): void;
}

const pathArgs = schema.object({ path: schema.optional(schema.string()) });
const pathsArgs = schema.object({ paths: schema.array(schema.string()) });
const renameArgs = schema.object({ path: schema.string(), name: schema.string() });
const filterArgs = schema.object({ text: schema.optional(schema.string()) });
const nameArgs = schema.object({ name: schema.optional(schema.string()) });
const moveArgs = schema.object({ paths: schema.array(schema.string()), folder: schema.string() });
const importArgs = schema.object({ paths: schema.array(schema.string()) });
/** The smallest and largest Thumbnail sizes Ctrl+wheel steps between. */
const THUMB = { min: 64, max: 160, step: 16 };

/** `path` without its last `.ending`, and the ending. */
function split(path: string): [string, string] {
  const dot = path.lastIndexOf(".");
  return dot > path.lastIndexOf("/") + 1 ? [path.slice(0, dot), path.slice(dot)] : [path, ""];
}

/**
 * The Assets Panel: the Project's files by folder as tiles or rows, with Thumbnails the edited App
 * draws, a breadcrumb, a filter, the Asset Selection, drags out to the Viewport, the Hierarchy and
 * fields, and the `assets.*` Editor Commands that open, make, rename, copy and delete files.
 */
export function createAssetBrowser(options: AssetsOptions): AssetBrowser {
  const { surface, rebuild, requestFrame } = options;
  const { call } = options.main;
  let registry: Optional<CommandRegistry>;
  let paths: readonly string[] = [];
  let table: KindTable = { kinds: [], importers: [] };
  let cursor: Optional<number>;
  let pulling: Optional<Promise<void>>;
  /** Counts the Apps that were replaced, so what a pull read of one is dropped. */
  let era = 0;
  options.main.onReplaced(() => {
    era++;
    cursor = undefined;
  });
  /** Folders made in the Panel that hold no file yet. */
  let made: string[] = [];
  let folder = "";
  const back: string[] = [];
  const forward: string[] = [];
  let text = "";
  let view: "grid" | "list" = "grid";
  let thumb = THUMB.min;
  let selection: Selection = NO_SELECTION;
  let renaming: Optional<string>;
  let focusRename = false;
  let focusFilter = false;
  const thumbnails = createThumbnails(options.main, rebuild);

  const entries = (): AssetEntry[] => entriesIn(paths, folder, text, table, made);
  const isFolder = (path: string) =>
    path === "" || made.includes(path) || paths.some((p) => p.startsWith(`${path}/`));
  const taken = (path: string) => paths.includes(path) || isFolder(path);
  /** `path`, or the first of `<stem>-2<ending>`, `-3`… that no file or folder takes; a copy of `a-2` is `a-3`. */
  const free = (path: string) => {
    const [stem, ending] = split(path);
    const base = stem.replace(/-\d+$/, "");
    let next = path;
    for (let n = 2; taken(next); n++) next = `${base}-${n}${ending}`;
    return next;
  };
  const join = (dir: string, name: string) => (dir === "" ? name : `${dir}/${name}`);
  const can = (method: string) => options.can?.(method) ?? false;
  const save = () =>
    void options.store?.write(tomlText({ folder, view, thumbnail: thumb })).catch(() => {});

  async function relist(): Promise<void> {
    const listed = (await call("asset.list", {})) as { paths: string[] };
    paths = listed.paths;
    made = made.filter((m) => !paths.some((p) => p.startsWith(`${m}/`)));
    if (!isFolder(folder)) folder = "";
    rebuild();
  }
  async function readTable(): Promise<void> {
    const [kinds, importers] = (await Promise.all([
      call("asset.kinds", {}),
      call("asset.importers", {}),
    ])) as [Pick<KindTable, "kinds">, Pick<KindTable, "importers">];
    table = { kinds: kinds.kinds, importers: importers.importers };
  }

  function select(next: Selection) {
    selection = next;
    options.changed?.(next);
    rebuild();
  }
  const list = createListSelection<string>({
    rows: () => entries().map((e) => e.path),
    get: () => selection,
    set: select,
  });
  const run = (id: string, args?: JsonValue) => void registry?.run(id, args, "button", true);

  function go(to: string, from: "back" | "forward" | "new" = "new") {
    if (to === folder) return;
    if (from === "back") forward.push(folder);
    else back.push(folder);
    if (from === "new") forward.length = 0;
    folder = to;
    save();
    rebuild();
  }

  function startRename(path: string) {
    renaming = path;
    focusRename = true;
    rebuild();
    requestFrame();
  }
  function endRename(name: Optional<string>) {
    const was = renaming;
    if (was === undefined) return;
    renaming = undefined;
    const now = was.slice(was.lastIndexOf("/") + 1);
    if (name !== undefined && name !== "" && name !== now)
      void registry?.run("assets.rename", { path: was, name }, "button", false);
    rebuild();
  }

  /** The Asset each of `chosen` drags as, with its kind: a model as its Scene. */
  function dragged(chosen: readonly AssetEntry[]) {
    const placed = chosen.map((e) =>
      e.folder ? e : (placedAsset(e.path, table) ?? { kind: e.kind, path: e.path }),
    );
    return assetsPayload({ paths: placed.map((p) => p.path), kinds: placed.map((p) => p.kind) });
  }

  function menu(entry: Optional<AssetEntry>): MenuEntry[] {
    const make: MenuEntry[] = [
      { command: "assets.new-folder" },
      {
        submenu: "new",
        title: (m) => m.assets.newMenu,
        items: [{ command: "assets.new-material" }, { command: "assets.new-scene" }],
      },
    ];
    if (!entry) return [{ command: "assets.import" }, ...make, "-", { command: "assets.reveal" }];
    const placed = entry.folder ? undefined : placedAsset(entry.path, table);
    return [
      { command: "assets.open", args: { path: entry.path } },
      ...(placed ? [{ command: "assets.place", args: { path: placed.path } }] : []),
      { command: "assets.reveal", args: { path: entry.path } },
      "-",
      { command: "assets.rename" },
      { command: "assets.duplicate" },
      { command: "assets.delete" },
      "-",
      { command: "assets.copy-path" },
      "-",
      ...make,
    ];
  }
  const openMenu = (
    entries: MenuEntry[],
    p: { x: number; y: number; keyboard?: Optional<boolean> },
  ) =>
    options.menus.open({
      entries,
      anchor: [p.x, p.y],
      placement: "bottom-start",
      offset: 2,
      keyboard: p.keyboard === true,
      source: "context-menu",
    });

  const caption = ({ t }: BuildContext) => ({
    family: "ui",
    size: t.type.caption.fontSize,
    lineHeight: t.type.caption.lineHeight,
  });
  const body = ({ t }: BuildContext) => ({
    family: "ui",
    size: t.type.body.fontSize,
    lineHeight: t.type.body.lineHeight,
  });

  function renameBox(ctx: BuildContext, e: AssetEntry, center: boolean): UiNode {
    const { t, msg } = ctx;
    return {
      key: RENAME,
      role: "textbox",
      name: msg.assets.fileName,
      textInput: {
        value: e.name,
        selectionColor: t.color.selection.focused,
        style: center ? caption(ctx) : body(ctx),
        onSubmit: (value) => endRename(value),
      },
      style: {
        ...(center ? { width: "100%" } : { flexGrow: 1 }),
        minWidth: 0,
        padding: [0, 4],
        radius: t.radius.sm,
        background: t.color.surface.input,
        border: { width: t.stroke.hairline, color: t.color.focus.ring },
        color: t.color.text.primary,
      },
      onBlur: () => endRename(undefined),
    };
  }

  /** The files `paths` drag: a sub-Asset as the file it is in, each once. */
  const filesIn = (paths: readonly string[]) => [
    ...new Set(paths.map((p) => p.split("#", 1)[0] as string)),
  ];

  /**
   * What a folder takes: dragged Assets move into it, and system files import into it; it refuses
   * Assets that are all in it already, and itself or a folder it is in.
   */
  function folderDrop(to: string): UiDrop {
    return {
      accept(payload) {
        if (filesOf(payload)) return options.importFiles ? "copy" : undefined;
        const assets = assetsOf(payload);
        if (!assets) return undefined;
        const moving = filesIn(assets.paths);
        if (moving.some((p) => to === p || to.startsWith(`${p}/`))) return undefined;
        return moving.some((p) => folderOf(p) !== to) ? "move" : undefined;
      },
      onDrop(payload) {
        const files = filesOf(payload);
        if (files) {
          void options.importFiles?.(files.paths, to);
          return;
        }
        const paths = filesIn(assetsOf(payload)?.paths ?? []).filter((p) => folderOf(p) !== to);
        run("assets.move", { paths, folder: to });
      },
    };
  }

  /** Whether a drag over the Panel targets the item `path`. */
  function dropOn(path: string): boolean {
    const s = surface();
    const target = s?.controller.state.drag?.targetId;
    return target != null && s?.tree.findLayout(target)?.node.key === `asset:${path}`;
  }

  /** What every tile and row shares: its selection, pointer handlers, menu and drag. */
  function item(ctx: BuildContext, e: AssetEntry, focused: boolean, node: UiNode): UiNode {
    const { t } = ctx;
    const selected = selection.ids.includes(e.path);
    const target = e.folder && dropOn(e.path);
    const background = target
      ? t.color.accent.muted
      : selected
        ? focused
          ? t.color.selection.focused
          : t.color.selection.unfocused
        : undefined;
    return {
      ...node,
      key: `asset:${e.path}`,
      name: e.name,
      states: { selected },
      style: {
        ...node.style,
        radius: t.radius.sm,
        background,
        ...(target && { border: { width: t.stroke.hairline, color: t.color.accent.base } }),
      },
      variants: {
        hover: {
          background: background ? composite(t.color.state.hover, background) : t.color.state.hover,
        },
      },
      onPointerDown(p) {
        if (p.button === 0) list.press(e.path, p.modifiers);
      },
      onClick(p) {
        list.release(e.path, false);
        if (p.clickCount === 2) run("assets.open", { path: e.path });
      },
      onRightClick(p) {
        if (!selected) {
          list.press(e.path, 0);
          list.release(e.path, false);
        }
        openMenu(menu(e), p);
      },
      ...(e.folder && { drop: folderDrop(e.path) }),
      drag: {
        payload() {
          const shown = entries();
          if (selection.ids.includes(e.path))
            return dragged(shown.filter((s) => selection.ids.includes(s.path)));
          select(selectionOf([e.path]));
          return dragged([e]);
        },
      },
    };
  }

  function tile(ctx: BuildContext, e: AssetEntry, focused: boolean): UiNode {
    const { t } = ctx;
    const look = e.folder ? { icon: "folder" as const, stripe: undefined } : assetLook(e.kind);
    const ref = e.folder ? undefined : thumbnailRef(e.kind, e.path);
    const image = ref === undefined ? undefined : thumbnails.get(ref);
    const selected = selection.ids.includes(e.path);
    const label = e.folder ? e.name : split(e.name)[0];
    return item(ctx, e, focused, {
      role: "gridcell",
      style: { flexDirection: "column", alignItems: "center", gap: 4, padding: [4, 0, 2, 0] },
      children: [
        {
          key: "thumb",
          style: {
            position: "relative",
            width: thumb,
            height: thumb,
            flexShrink: 0,
            alignItems: "center",
            justifyContent: "center",
            radius: t.radius.sm,
            overflow: "clip",
            background: t.color.surface.raised,
            color: t.color.text.tertiary,
          },
          children: [
            image
              ? {
                  key: "image",
                  image: { source: image, fit: "contain" },
                  style: { width: thumb - 8, height: thumb - 8 },
                }
              : { ...icon(look.icon, t.size.iconXl), key: "icon" },
            ...(look.stripe === undefined
              ? []
              : [
                  {
                    key: "stripe",
                    style: {
                      position: "absolute" as const,
                      left: 0,
                      right: 0,
                      bottom: 0,
                      height: 2,
                      background: t.color.assetType[look.stripe],
                    },
                  },
                ]),
          ],
        },
        renaming === e.path
          ? renameBox(ctx, e, true)
          : {
              key: "name",
              style: {
                width: "100%",
                padding: [0, 2],
                color: selected ? t.color.text.primary : t.color.text.secondary,
              },
              text: verbatim({
                content: label,
                style: caption(ctx),
                align: "center",
                overflow: "ellipsis-middle",
                maxLines: 1,
              }),
            },
      ],
    });
  }

  function row(ctx: BuildContext, e: AssetEntry, focused: boolean): UiNode {
    const { t } = ctx;
    const look = e.folder ? { icon: "folder" as const } : assetLook(e.kind);
    const selected = selection.ids.includes(e.path);
    return item(ctx, e, focused, {
      role: "listitem",
      style: { flexDirection: "row", alignItems: "center", gap: 8, padding: [0, 8] },
      children: [
        {
          ...icon(look.icon, t.size.icon),
          key: "icon",
          style: {
            flexShrink: 0,
            color: selected ? t.color.text.primary : t.color.text.secondary,
          },
        },
        renaming === e.path
          ? renameBox(ctx, e, false)
          : {
              key: "name",
              style: { flexGrow: 1, flexShrink: 1, minWidth: 0, color: t.color.text.primary },
              text: verbatim({ content: e.name, style: body(ctx), maxLines: 1 }),
            },
        {
          key: "kind",
          style: { flexShrink: 0, color: t.color.text.tertiary },
          text: verbatim({ content: e.kind, style: caption(ctx) }),
        },
      ],
    });
  }

  const cellWidth = () => thumb + 24;
  /** The tiles in a row of the grid as last laid out. */
  function columns(): number {
    const width = surface()?.tree.findKey(ITEMS)?.width ?? 0;
    return Math.max(1, Math.floor((width + GAP) / (cellWidth() + GAP)));
  }

  /** Arrow keys move in the grid or the list; Home, End, the page keys and Space as in any list. */
  function key(e: { readonly key: string; readonly modifiers: number; stop(): void }): void {
    const s = surface();
    const focused = s?.controller.state.focusedId;
    const at = focused == null ? undefined : s?.tree.virtualIndexOf(focused);
    if (!s || at === undefined || e.modifiers & ALT) return;
    const grid = view === "grid";
    const across = e.key === "ArrowLeft" || e.key === "ArrowRight";
    const down = e.key === "ArrowUp" || e.key === "ArrowDown";
    if (across && !grid) return;
    // In the grid, Left and Right step one tile and Up and Down a row, as list moves by one and a page.
    const moved = grid
      ? ({
          ArrowLeft: "ArrowUp",
          ArrowRight: "ArrowDown",
          ArrowUp: "PageUp",
          ArrowDown: "PageDown",
        }[e.key] ?? e.key)
      : e.key;
    const box = s.tree.findKey(ITEMS);
    const rows = Math.max(1, Math.floor((box?.height ?? 0) / (grid ? thumb + 26 + GAP : 24)) - 1);
    const page = grid ? (down ? columns() : rows * columns()) : rows;
    const to = list.key({ key: moved, modifiers: e.modifiers }, at, page);
    if (to === undefined) return;
    s.controller.focusIndex(s.tree, box?.id ?? "", to);
    e.stop();
  }

  function crumbs(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const parts = folder === "" ? [] : folder.split("/");
    const crumb = (key: string, label: string, to: string, last: boolean): UiNode => ({
      key,
      role: "button",
      name: label,
      style: {
        flexShrink: last ? 1 : 0,
        minWidth: 0,
        padding: [0, 2],
        radius: t.radius.sm,
        color: last ? t.color.text.primary : t.color.text.secondary,
      },
      variants: { hover: { color: t.color.text.primary } },
      children: [
        {
          key: "label",
          text: { content: label, style: body(ctx), maxLines: 1, verbatim: key !== "root" },
        },
      ],
      onClick: () => go(to),
    });
    const chevron = (i: number): UiNode => ({
      ...icon("chevron-right", t.size.iconSm),
      key: `chevron-${i}`,
      style: { flexShrink: 0, color: t.color.text.tertiary },
    });
    return {
      key: "breadcrumb",
      role: "group",
      name: msg.panels.assets,
      style: { flexShrink: 1, minWidth: 0, flexDirection: "row", alignItems: "center", gap: 2 },
      children: [
        {
          ...icon("folder", t.size.icon),
          key: "icon",
          style: { flexShrink: 0, margin: [0, 4, 0, 0], color: t.color.text.tertiary },
        },
        crumb("root", msg.panels.assets, "", parts.length === 0),
        ...parts.flatMap((part, i) => [
          chevron(i),
          crumb(`crumb-${i}`, part, parts.slice(0, i + 1).join("/"), i === parts.length - 1),
        ]),
      ],
    };
  }

  function toolbar(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    return {
      key: "assets-toolbar",
      style: {
        height: t.size.toolbar,
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8, 0, 12],
      },
      children: [
        crumbs(ctx),
        { key: "space", style: { flexGrow: 1 } },
        {
          key: "filter-box",
          style: {
            width: 200,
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
              name: msg.assets.filter,
              textInput: {
                value: text,
                placeholder: msg.assets.filter,
                style: body(ctx),
                onChange(value) {
                  text = value;
                  rebuild();
                },
              },
              style: { flexGrow: 1, minWidth: 0, color: t.color.text.primary },
            },
          ],
        },
      ],
    };
  }

  /** A link of the empty folder that runs `id`, shown only while the Host has `methods`. */
  function link(
    ctx: BuildContext,
    id: string,
    title: string,
    methods: readonly string[],
  ): UiNode[] {
    const { t } = ctx;
    if (!methods.every(can)) return [];
    return [
      {
        key: id,
        role: "button",
        name: title,
        tooltip: ctx.commandTooltip(id),
        style: {
          padding: [0, 2],
          radius: t.radius.sm,
          color: t.color.accent.base,
          cursor: "pointer",
        },
        variants: { hover: { color: t.color.text.primary } },
        text: { content: title, style: body(ctx) },
        onClick: () => run(id),
      },
    ];
  }

  /** The folder's empty state; an empty folder, not a filter that matches nothing, offers links. */
  function empty(ctx: BuildContext, message: string, links: boolean): UiNode {
    const { t, msg } = ctx;
    return {
      key: "assets-empty",
      style: {
        flexGrow: 1,
        alignItems: "center",
        justifyContent: "center",
        gap: 8,
        padding: t.size.pad.panel,
        color: t.color.text.tertiary,
      },
      onRightClick: (p) => openMenu(menu(undefined), p),
      children: [
        { key: "message", text: { content: message, style: body(ctx) } },
        ...(links
          ? [
              {
                key: "links",
                style: { flexDirection: "row" as const, alignItems: "center" as const, gap: 12 },
                children: [
                  ...link(ctx, "assets.import", msg.assets.import, [
                    "host.import_files",
                    "host.pick_files",
                  ]),
                  ...link(ctx, "assets.reveal", msg.assets.reveal, ["host.reveal"]),
                ],
              },
            ]
          : []),
      ],
    };
  }

  const browser: AssetBrowser = {
    build(ctx: BuildContext): UiNode {
      const { t, msg } = ctx;
      const shown = entries();
      const s = surface();
      const focused = s !== undefined && s.controller.focusedPanel(s.tree) === PANEL;
      const grid = view === "grid";
      const items: UiNode =
        shown.length === 0
          ? text.trim() === ""
            ? empty(ctx, msg.assets.empty, true)
            : empty(ctx, msg.assets.noMatches, false)
          : {
              ...(grid
                ? virtualGrid({
                    key: ITEMS,
                    count: shown.length,
                    cellWidth: cellWidth(),
                    cellHeight: thumb + 26,
                    gap: GAP,
                    cell: (i) => tile(ctx, shown[i] as AssetEntry, focused),
                    style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
                  })
                : virtualList({
                    key: ITEMS,
                    count: shown.length,
                    rowHeight: t.size.row,
                    row: (i) => row(ctx, shown[i] as AssetEntry, focused),
                    style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
                  })),
              name: msg.panels.assets,
              focusable: true,
              defaultFocus: true,
              onKeyDown: key,
              onPointerDown(p) {
                if (p.targetId === p.nodeId && p.button === 0) list.press(null, p.modifiers);
              },
              onRightClick(p) {
                if (p.targetId === p.nodeId) openMenu(menu(undefined), p);
              },
              onWheel(w) {
                if (!(w.modifiers & CTRL) || w.dy === 0) return;
                w.stop();
                const step = w.dy < 0 ? THUMB.step : -THUMB.step;
                thumb = Math.max(THUMB.min, Math.min(THUMB.max, thumb + step));
                save();
                rebuild();
              },
            };
      return {
        key: PANEL,
        style: { position: "relative", flexGrow: 1, flexDirection: "column", minHeight: 0 },
        children: [
          toolbar(ctx),
          {
            key: "assets-body",
            style: { flexGrow: 1, flexBasis: 0, minHeight: 0, padding: [4, 12, 0, 12] },
            children: [items],
          },
        ],
      };
    },

    actions(ctx: BuildContext): readonly UiNode[] {
      const { t, msg } = ctx;
      return [
        {
          key: "assets-view",
          role: "button",
          name: view === "grid" ? msg.assets.gridView : msg.assets.listView,
          tooltip: ctx.commandTooltip("assets.toggle-view"),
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
          children: [
            { ...icon(view === "grid" ? "view-grid" : "view-list", t.size.icon), key: "icon" },
          ],
          onClick: () => run("assets.toggle-view"),
        },
      ];
    },

    folder: () => folder,
    selected: () => selection.ids,

    pull(): Promise<void> {
      pulling ??= (async () => {
        const at = era;
        if (cursor === undefined) await readTable();
        const changed = (await call(
          "asset.file_changes",
          cursor === undefined ? {} : { since: cursor },
        )) as { paths: string[]; cursor: number };
        if (at !== era) return;
        const first = cursor === undefined;
        cursor = changed.cursor;
        thumbnails.forget(changed.paths);
        if (changed.paths.length > 0) options.filesChanged?.(changed.paths);
        if (first || changed.paths.length > 0) await relist();
      })().finally(() => {
        pulling = undefined;
      });
      return pulling;
    },

    reset(): void {
      paths = [];
      made = [];
      folder = "";
      view = "grid";
      thumb = THUMB.min;
      back.length = 0;
      forward.length = 0;
      text = "";
      selection = NO_SELECTION;
      rebuild();
    },

    async load(): Promise<void> {
      const stored = await options.store?.read().catch(() => undefined);
      let kept: Record<string, unknown> = {};
      try {
        kept = stored === undefined ? {} : parseToml(stored);
      } catch {
        // A file that does not parse keeps the defaults.
      }
      if (typeof kept.folder === "string") folder = kept.folder;
      if (kept.view === "grid" || kept.view === "list") view = kept.view;
      const size = kept.thumbnail;
      if (typeof size === "number" && size >= THUMB.min && size <= THUMB.max)
        thumb = Math.round(size / THUMB.step) * THUMB.step;
      rebuild();
    },

    frame(): void {
      const s = surface();
      if (!s) return;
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
    },

    quickOpen() {
      return projectFiles(paths).map((path) => ({
        id: path,
        label: path,
        icon: assetLook(assetKind(path, table)).icon,
        value: { path },
      }));
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      const needsAsset = () =>
        selection.ids.length === 0 ? (m: Messages) => m.assets.requiresAsset : undefined;
      /** Whatever the edited App's files are now, after a command changed them. */
      const after = async <T>(done: T): Promise<T> => {
        await relist();
        return done;
      };
      /**
       * Opens a file by its kind: a Scene in place of the World, an effect in the VFX Graph, a
       * Material in the Inspector, which shows the selected Asset.
       */
      const openers: Readonly<Record<string, (ctx: CommandContext, path: string) => unknown>> = {
        "icicle.scene": (ctx, path) =>
          commands.run("scene.open", { path }, ctx.source, ctx.interactive),
        "icicle.vfx": (ctx, path) => commands.run("vfx.open", { path }, ctx.source, false),
        "icicle.material": (ctx) =>
          commands.run("panel.focus.inspector", undefined, ctx.source, false),
      };
      commands.register({
        id: "assets.open",
        title: (m) => m.assets.open,
        icon: "folder-open",
        params: pathArgs,
        async run(ctx, args: SchemaValue<typeof pathArgs>) {
          const path = args.path ?? selection.active;
          if (path === undefined || path === null) return;
          if (isFolder(path)) {
            text = "";
            go(path);
            return;
          }
          select(selectionOf([path]));
          await openers[assetKind(path, table)]?.(ctx, path);
        },
      });
      commands.register({
        id: "assets.select",
        title: (m) => m.assets.select,
        palette: false,
        params: pathsArgs,
        run(_ctx, { paths: chosen }: SchemaValue<typeof pathsArgs>) {
          select(selectionOf(chosen));
        },
      });
      commands.register({
        id: "assets.parent-folder",
        title: (m) => m.assets.parentFolder,
        icon: "up",
        enabled: () => (folder === "" ? (m) => m.assets.requiresFolder : undefined),
        run() {
          go(folderOf(folder));
        },
      });
      commands.register({
        id: "assets.back",
        title: (m) => m.assets.back,
        icon: "back",
        enabled: () => (back.length === 0 ? (m) => m.assets.requiresHistory : undefined),
        run() {
          go(back.pop() as string, "back");
        },
      });
      commands.register({
        id: "assets.forward",
        title: (m) => m.assets.forward,
        icon: "forward",
        enabled: () => (forward.length === 0 ? (m) => m.assets.requiresHistory : undefined),
        run() {
          go(forward.pop() as string, "forward");
        },
      });
      commands.register({
        id: "assets.filter",
        title: (m) => m.assets.filterAssets,
        icon: "filter",
        params: filterArgs,
        async run(ctx, args: SchemaValue<typeof filterArgs>) {
          if (args.text !== undefined) text = args.text;
          await commands.run("panel.focus.assets", undefined, ctx.source, false);
          focusFilter = true;
          rebuild();
          requestFrame();
        },
      });
      commands.register({
        id: "assets.toggle-view",
        title: (m) => m.assets.toggleView,
        icon: "view-list",
        run() {
          view = view === "grid" ? "list" : "grid";
          save();
          rebuild();
        },
      });
      commands.register({
        id: "assets.rename",
        title: (m) => m.assets.rename,
        icon: "rename",
        params: renameArgs,
        // Asking renames the active file or folder in its tile, whose Enter runs the command with args.
        async ask(ctx) {
          const active = selection.active;
          if (active === null) return undefined;
          await commands.run("panel.focus.assets", undefined, ctx.source, false);
          startRename(active);
          return undefined;
        },
        async run(ctx, { path, name }: SchemaValue<typeof renameArgs>) {
          if (name.includes("/")) throw new Error(`"${name}" is a file name, without folders.`);
          const to = join(folderOf(path), name);
          if (made.includes(path)) made = made.map((m) => (m === path ? to : m));
          else await ctx.call(EDITED_APP, "asset.move", { from: path, to });
          const swap = (id: string) => (id === path ? to : id);
          select(selectionOf(selection.ids.map(swap), selection.active && swap(selection.active)));
          return after({ path: to });
        },
      });
      commands.register({
        id: "assets.duplicate",
        title: (m) => m.assets.duplicate,
        icon: "duplicate",
        enabled: needsAsset,
        async run(ctx) {
          const copies: string[] = [];
          for (const from of selection.ids.filter((p) => !isFolder(p))) {
            const to = free(from);
            await ctx.call(EDITED_APP, "asset.copy", { from, to });
            paths = [...paths, to];
            copies.push(to);
          }
          select(selectionOf(copies));
          return after({ paths: copies });
        },
      });
      commands.register({
        id: "assets.delete",
        title: (m) => m.assets.delete,
        icon: "delete",
        enabled: needsAsset,
        // Asking makes sure, as deleting cannot be undone.
        async ask(ctx) {
          const gone = selection.ids;
          const name = gone[0]?.slice(gone[0].lastIndexOf("/") + 1) ?? "";
          const ok = await ctx.quickPick({
            placeholder: (m) => m.assets.deleteTitle({ n: gone.length, name }),
            items: [
              {
                id: "delete",
                label: (m: Messages) => m.common.delete,
                tooltip: (m: Messages) => m.assets.deleteBody,
                value: true,
              },
              { id: "cancel", label: (m: Messages) => m.common.cancel, value: false },
            ],
          });
          return ok ? {} : undefined;
        },
        async run(ctx) {
          const gone = [...selection.ids];
          for (const path of gone) {
            if (made.includes(path)) made = made.filter((m) => m !== path);
            else await ctx.call(EDITED_APP, "asset.delete", { path });
          }
          select(NO_SELECTION);
          ctx.status((m) => m.assets.deleted({ n: gone.length }));
          return after({ deleted: gone });
        },
      });
      commands.register({
        id: "assets.copy-path",
        title: (m) => m.assets.copyPath,
        icon: "copy",
        enabled: needsAsset,
        run(ctx) {
          surface()?.controller.copy(selection.ids.join("\n"));
          ctx.status((m) => m.assets.copiedPath);
        },
      });
      commands.register({
        id: "assets.reveal",
        title: (m) => m.assets.reveal,
        icon: "reveal",
        params: pathArgs,
        enabled: () => (can("host.reveal") ? undefined : (m) => m.commands.requiresFileManager),
        async run(ctx, args: SchemaValue<typeof pathArgs>) {
          const path = args.path ?? selection.active ?? folder;
          const manifest = (await ctx.call(EDITED_APP, "host.project", {})) as { assets: string };
          const root = manifest.assets.replace(/^\.\/?|\/+$/g, "");
          const shown = [root, path].filter((p) => p !== "").join("/");
          await ctx.call(EDITED_APP, "host.reveal", { path: shown });
        },
      });
      commands.register({
        id: "assets.import",
        title: (m) => m.assets.import,
        icon: "add",
        params: importArgs,
        enabled: () =>
          can("host.import_files") && can("host.pick_files")
            ? undefined
            : (m) => m.commands.requiresFileDialog,
        async ask(ctx) {
          const picked = (await ctx.call(EDITED_APP, "host.pick_files", { multiple: true })) as {
            paths: string[];
          };
          return picked.paths.length === 0 ? undefined : { paths: picked.paths };
        },
        async run(_ctx, { paths: chosen }: SchemaValue<typeof importArgs>) {
          await options.importFiles?.(chosen, folder);
        },
      });
      commands.register({
        id: "assets.move",
        title: (m) => m.assets.move,
        icon: "folder",
        params: moveArgs,
        // Asked from the Palette or a menu it moves the Asset Selection.
        enabled: (ctx) => (ctx.interactive ? needsAsset() : undefined),
        ask(ctx) {
          const moving = filesIn(selection.ids);
          const inside = (f: string) => moving.some((p) => f === p || f.startsWith(`${p}/`));
          const folders = new Set([
            "",
            ...made,
            ...paths.flatMap((p) =>
              p
                .split("/")
                .slice(0, -1)
                .map((_, i, d) => d.slice(0, i + 1).join("/")),
            ),
          ]);
          return ctx.quickPick<SchemaValue<typeof moveArgs>>({
            placeholder: (m) => m.assets.searchFolders,
            items: [...folders]
              .filter((f) => !inside(f) && moving.some((p) => folderOf(p) !== f))
              .sort()
              .map((f) => ({
                id: f,
                label: f === "" ? (m) => m.panels.assets : f,
                icon: "folder" as const,
                value: { paths: moving, folder: f },
              })),
          });
        },
        async run(ctx, { paths: chosen, folder: to }: SchemaValue<typeof moveArgs>) {
          /** Moves a file or folder; folders made in the Panel move with it, and one holding no file moves only there. */
          const move = async (m: { from: string; to: string }) => {
            const under = (p: string) => p === m.from || p.startsWith(`${m.from}/`);
            const onDisk = paths.some(under);
            made = made.map((f) => (under(f) ? m.to + f.slice(m.from.length) : f));
            if (onDisk) await ctx.call(EDITED_APP, "asset.move", m);
          };
          const moves: { from: string; to: string }[] = [];
          for (const from of chosen) {
            const at = free(join(to, from.slice(from.lastIndexOf("/") + 1)));
            await move({ from, to: at });
            moves.push({ from, to: at });
          }
          const back = async (pairs: readonly { from: string; to: string }[]) => {
            for (const m of pairs) await move(m);
            await relist();
          };
          ctx.undo.record({
            undo: () => back(moves.map((m) => ({ from: m.to, to: m.from })).reverse()),
            redo: () => back(moves),
          });
          const swap = (id: string) => moves.find((m) => m.from === id)?.to ?? id;
          select(selectionOf(selection.ids.map(swap), selection.active && swap(selection.active)));
          return after({ moved: moves });
        },
      });
      commands.register({
        id: "assets.new-folder",
        title: (m) => m.assets.newFolder,
        icon: "folder",
        params: nameArgs,
        run(_ctx, args: SchemaValue<typeof nameArgs>) {
          const path = free(join(folder, args.name ?? "new-folder"));
          made = [...made, path];
          select(selectionOf([path]));
          if (args.name === undefined) startRename(path);
          return { path };
        },
      });
      /** Writes a new file of an authored kind in the folder shown and renames it in place. */
      const create = (stem: string, json: JsonValue) => async (ctx: CommandContext) => {
        const path = free(join(folder, stem));
        await ctx.call(EDITED_APP, "asset.write", { path, json, create: true });
        await relist();
        select(selectionOf([path]));
        if (ctx.interactive) startRename(path);
        return { path };
      };
      commands.register({
        id: "assets.new-material",
        title: (m) => m.assets.newMaterial,
        icon: "material",
        run: create("new-material.imaterial", { shadingModel: "icicle.pbr@1", params: {} }),
      });
      commands.register({
        id: "assets.new-scene",
        title: (m) => m.assets.newScene,
        icon: "scene",
        run: create("new-scene.iscene", { format: "icicle.scene@1", entities: [] }),
      });
      commands.register({
        id: "assets.quick-open",
        title: (m) => m.assets.quickOpen,
        icon: "search",
        params: pathArgs,
        ask: (ctx) =>
          ctx.quickPick({ placeholder: (m) => m.assets.searchAssets, items: browser.quickOpen() }),
        async run(ctx, { path }: SchemaValue<typeof pathArgs>) {
          if (path === undefined) return;
          // A Scene opens; anything else shows in its folder, selected.
          if (assetKind(path, table) === "icicle.scene") {
            await commands.run("assets.open", { path }, ctx.source, ctx.interactive);
            return;
          }
          text = "";
          go(folderOf(path));
          select(selectionOf([path]));
          await commands.run("panel.focus.assets", undefined, ctx.source, false);
        },
      });
    },
  };
  return browser;
}
