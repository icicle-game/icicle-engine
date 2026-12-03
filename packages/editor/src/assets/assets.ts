import {
  endsIn,
  InputModifier,
  importSettingsSuffix,
  type JsonValue,
  materialSuffix,
  type Nullable,
  type Optional,
  parseToml,
  type SchemaValue,
  sceneSuffix,
  schema,
  tomlText,
} from "@icicle-engine/core";
import {
  icon,
  type UiDrop,
  type UiNode,
  type UiStyle,
  type UiSurface,
  type UiText,
  virtualGrid,
  virtualList,
} from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import { type CommandContext, CommandError, type CommandRegistry } from "../commands/registry.ts";
import { commandLink, emptyState, iconButton, rowHover, textStyle } from "../controls/controls.ts";
import { createFilter } from "../controls/filter.ts";
import { createList } from "../controls/list.ts";
import { placeable } from "../dnd/drop-recipes.ts";
import { assetsOf, assetsPayload, filesOf } from "../dnd/payloads.ts";
import type { LayoutStore } from "../dock/dock.ts";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import { EDITED_APP, type Panel } from "../panels.ts";
import { baseName, fileOf, folderOf } from "../paths.ts";
import { NO_SELECTION, type Selection, selectionOf } from "../selection/selection.ts";
import type { AssetCatalogue, ShownAsset } from "./catalogue.ts";
import { type AssetEntry, type AssetOrder, entriesIn, typesIn } from "./entries.ts";
import { scriptText } from "./script.ts";
import { createThumbnails, thumbnailRef } from "./thumbnails.ts";

const PANEL = "assets";
const ITEMS = "assets-items";
const FILTER = "assets-filter";
const { Control: CTRL } = InputModifier;
/** Space between tiles, both ways. */
const GAP = 8;
/** A type's color along a tile or a row. */
const STRIPE = 3;
/** The side of a tile's type icon over its Thumbnail. */
const BADGE = 18;
/** The width of the list view's type column. */
const TYPE_COLUMN = 120;

export interface AssetsOptions {
  /** The edited App, whose Project's files it shows. */
  readonly main: AppSession;
  readonly assets: AssetCatalogue;
  /** The text of the Editor's language. */
  readonly messages: () => Messages;
  readonly surface: () => Optional<UiSurface>;
  readonly menus: Menus;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
  /** Hears each change of the Asset Selection, which the Inspector follows. */
  readonly changed?: Optional<(selection: Selection) => void>;
  /** Whether the edited App's Host answers the Host Method `method`. */
  readonly can?: Optional<(method: string) => boolean>;
  /** The Project's name, at the root of the breadcrumb. */
  readonly projectName?: Optional<() => Optional<string>>;
  /** Imports system files into `folder` through `host.import_files`; the Asset Paths of the copies. */
  readonly importFiles?: Optional<(paths: readonly string[], folder: string) => Promise<unknown>>;
  /** Where the Project keeps the folder shown, the view, the order and the Thumbnail size; none keeps them in memory. */
  readonly store?: Optional<LayoutStore>;
}

/** The Assets Panel, as the Editor App wires it in. */
export interface AssetBrowser extends Panel {
  /** Where imports go, from the Project root: the folder shown, or the assets' own outside the Project's directories. */
  folder(): string;
  /** The Asset Selection: the Asset Paths of the selected files and folders. */
  selected(): readonly string[];
  /** Browser state exposed via `editor.state`. */
  state(): {
    readonly folder: string;
    readonly view: "grid" | "list";
    readonly sort: AssetOrder;
  };
}

const pathArgs = schema.object({ path: schema.optional(schema.string()) });
const pathsArgs = schema.object({ paths: schema.array(schema.string()) });
const optionalPathsArgs = schema.object({ paths: schema.optional(schema.array(schema.string())) });
const renameArgs = schema.object({ path: schema.string(), name: schema.string() });
const filterArgs = schema.object({
  text: schema.optional(schema.string()),
  types: schema.optional(schema.array(schema.string())),
});
const refArgs = schema.object({ ref: schema.optional(schema.string()) });
const nameArgs = schema.object({ name: schema.optional(schema.string()) });
const createAssetArgs = schema.object({
  name: schema.optional(schema.string()),
  folder: schema.optional(schema.string()),
});
const scriptArgs = schema.object({ name: schema.string() });
/** A Script's name, which the Component in it has too. */
const SCRIPT_NAME = /^[A-Za-z][\w-]*$/;
const moveArgs = schema.object({ paths: schema.array(schema.string()), folder: schema.string() });
const importArgs = schema.object({
  paths: schema.array(schema.string()),
  folder: schema.optional(schema.string()),
});
/** The smallest and largest Thumbnail sizes Ctrl+wheel steps between. */
const THUMB = { min: 64, max: 160, step: 16 };

/**
 * The Assets Panel: the Project's files by folder as tiles or rows, with Thumbnails the edited App
 * draws, a breadcrumb, a filter by name and type, the Asset Selection, drags out to the Viewport, the Hierarchy and
 * fields, and the `assets.*` Editor Commands that open, make, rename, copy and delete files.
 */
export function createAssetBrowser(options: AssetsOptions): AssetBrowser {
  const { assets, messages, surface, rebuild, requestFrame } = options;
  let registry: Optional<CommandRegistry>;
  /** Folders made in the Panel that hold no file yet. */
  let made: string[] = [];
  /** The directories of the Project's assets and of its code, when its Host tells them. */
  let dirs: Optional<readonly [assets: string, code: string]>;
  let folder = "";
  const back: string[] = [];
  const forward: string[] = [];
  let view: "grid" | "list" = "grid";
  let thumb = THUMB.min;
  let sort: AssetOrder = "name";
  /** The kinds the files shown are narrowed to; none narrows nothing. */
  let types: ReadonlySet<string> = new Set();
  let selection: Selection = NO_SELECTION;
  const thumbnails = createThumbnails(options.main, assets, rebuild);

  let listed: Optional<{ readonly of: readonly unknown[]; readonly entries: AssetEntry[] }>;
  const entries = (): AssetEntry[] => {
    const of = [assets.paths, messages(), folder, filter.text, types, sort, made, dirs];
    if (!listed?.of.every((v, i) => v === of[i])) {
      const options = { text: filter.text, types, by: sort, made: [...made, ...(dirs ?? [])] };
      listed = { of, entries: entriesIn(assets, messages(), folder, options) };
    }
    return listed.entries;
  };
  const filtering = () => filter.text.trim() !== "" || types.size > 0;
  const clearFilter = () => {
    filter.text = "";
    types = new Set();
  };
  /** A file's name without its ending, which a rename keeps; a folder's whole. */
  const nameOf = (path: string) => baseName(isFolder(path) ? path : assets.split(path)[0]);
  /** A folder's name, or a file's with its type's. */
  const spoken = (m: Messages, e: AssetEntry) =>
    e.folder ? e.name : m.assets.typed({ name: e.name, type: assets.lookOf(e.kind).label(m) });
  const isFolder = (path: string) =>
    path === "" ||
    made.includes(path) ||
    fixed(path) ||
    assets.paths.some((p) => p.startsWith(`${path}/`));
  /** Whether `path` is one of the Project's directories, or a folder they are in, which stay where they are. */
  const fixed = (path: string) => dirs?.some((d) => `${d}/`.startsWith(`${path}/`)) ?? false;
  /** The Project's directory `path` is in or is; undefined outside them. */
  const dirOf = (path: string) => dirs?.find((d) => `${path}/`.startsWith(`${d}/`));
  /** Whether a file or folder at `from` can be in the folder `to`: in the same one of the Project's directories. */
  const movable = (from: string, to: string) =>
    !dirs || (!fixed(from) && dirOf(to) !== undefined && dirOf(to) === dirOf(from));
  /** The folder new files go in. */
  const home = () => (dirs && dirOf(folder) === undefined ? dirs[0] : folder);
  const taken = (path: string) => assets.paths.includes(path) || isFolder(path);
  /** `path`, or the first of `<stem>-2<ending>`, `-3`… that no file or folder takes; a copy of `a-2` is `a-3`. */
  const free = (path: string) => {
    const [stem, ending] = assets.split(path);
    const base = stem.replace(/-\d+$/, "");
    let next = path;
    for (let n = 2; taken(next); n++) next = `${base}-${n}${ending}`;
    return next;
  };
  const join = (dir: string, name: string) => (dir === "" ? name : `${dir}/${name}`);
  const can = (method: string) => options.can?.(method) ?? false;
  const save = () =>
    void options.store?.write(tomlText({ folder, view, sort, thumbnail: thumb })).catch(() => {});

  assets.onChanged(() => {
    made = made.filter((m) => !assets.paths.some((p) => p.startsWith(`${m}/`)));
    if (!isFolder(folder)) folder = "";
    rebuild();
  });

  function select(next: Selection) {
    selection = next;
    options.changed?.(next);
    rebuild();
  }
  const list = createList<string>({
    panel: PANEL,
    key: ITEMS,
    rows: () => entries().map((e) => e.path),
    get: () => selection,
    set: select,
    surface,
    rebuild,
    requestFrame,
    activate: (path) => run("assets.open", { path }),
    menus: options.menus,
    menu,
    rename: {
      label: (m) => m.assets.fileName,
      name: nameOf,
      commit: (path, name) => void registry?.run("assets.rename", { path, name }, "button", false),
    },
  });
  const filter = createFilter({
    panel: PANEL,
    key: FILTER,
    name: (m) => m.assets.filter,
    surface,
    rebuild,
    focusList: () => list.focus(),
    clear() {
      types = new Set();
    },
  });
  const run = (id: string, args?: JsonValue) => void registry?.run(id, args, "button", true);

  function go(to: string, from: "back" | "forward" | "new" = "new") {
    if (to === folder) return;
    const s = surface();
    const items = s?.tree.findKey(ITEMS);
    const focused = s?.state.focusedId;
    const held = items && (focused === items.id || focused?.startsWith(`${items.id}/`));
    const left = folder;
    if (from === "back") forward.push(folder);
    else back.push(folder);
    if (from === "new") forward.length = 0;
    folder = to;
    save();
    rebuild();
    if (!held) return;
    // The items shown go, and the focus with them: to the folder left on the way up, else to the first.
    s?.focus(items.id);
    const shown = entries();
    const next = shown.find((e) => `${left}/`.startsWith(`${e.path}/`)) ?? shown[0];
    if (next) list.focus(next.path);
  }

  /** Renames `path` in its tile, in the folder it is in and past a filter that hides it. */
  function startRename(path: string) {
    go(folderOf(path));
    if (!entries().some((e) => e.path === path)) clearFilter();
    list.startRename(path);
  }

  /** The Asset each of `chosen` drags as, with its kind: a model as its Scene. */
  function dragged(chosen: readonly AssetEntry[]) {
    const placed = chosen.map((e) =>
      e.folder ? e : (assets.assetOf(e.path) ?? { kind: e.kind, path: e.path }),
    );
    return assetsPayload(
      { paths: placed.map((p) => p.path), kinds: placed.map((p) => p.kind) },
      chosen[0]?.name ?? "",
    );
  }

  /** The text each copy command takes of the Asset at a path; none of one it cannot be copied of. */
  const copyText: Readonly<Record<string, (path: string) => Optional<string>>> = {
    "assets.copy-id": (path) => (isFolder(path) ? undefined : assets.idOf(path)),
    "assets.copy-reference"(path) {
      const asset = isFolder(path) ? undefined : assets.assetOf(path);
      return asset && assets.refOf(asset.kind, asset.path);
    },
    "assets.copy-path": (path) => path,
  };
  const copyReason = (id: string): Optional<(m: Messages) => string> => {
    if (selection.ids.length === 0) return (m) => m.assets.requiresAsset;
    if (selection.ids.every((path) => copyText[id]?.(path) !== undefined)) return undefined;
    return id === "assets.copy-id" ? (m) => m.assets.requiresId : (m) => m.assets.requiresType;
  };
  const copyEntries = (): MenuEntry[] =>
    Object.keys(copyText).map((command) => ({ command, disabledReason: copyReason(command) }));

  function menu(path: Nullable<string>): MenuEntry[] {
    const make: MenuEntry[] = [
      { command: "assets.new-folder" },
      {
        submenu: "new",
        title: (m) => m.assets.newMenu,
        items: [
          { command: "assets.new-material" },
          { command: "assets.new-scene" },
          { command: "assets.new-script" },
        ],
      },
    ];
    if (path === null)
      return [
        { command: "assets.import" },
        ...make,
        "-",
        {
          submenu: "sort",
          title: (m) => m.assets.sortBy,
          items: [{ command: "assets.sort-name" }, { command: "assets.sort-type" }],
        },
        "-",
        { command: "assets.reveal" },
      ];
    const placed = isFolder(path) ? undefined : assets.assetOf(path);
    return [
      { command: "assets.open", args: { path } },
      ...(placed && placeable(placed.kind)
        ? [{ command: "assets.place", args: { path: placed.path } }]
        : []),
      { command: "assets.reveal", args: { path } },
      "-",
      { command: "assets.rename" },
      { command: "assets.duplicate" },
      { command: "assets.delete" },
      "-",
      ...copyEntries(),
      "-",
      ...make,
    ];
  }
  /** The files `paths` drag: a sub-Asset as the file it is in, each once. */
  const filesIn = (paths: readonly string[]) => [...new Set(paths.map(fileOf))];

  /**
   * What a folder takes: dragged Assets move into it, and system files import into it; it refuses
   * Assets that are all in it already, and itself or a folder it is in.
   */
  function folderDrop(to: string): UiDrop {
    return {
      accept(payload) {
        if (filesOf(payload))
          return options.importFiles && (!dirs || dirOf(to) !== undefined) ? "copy" : undefined;
        const dragged = assetsOf(payload);
        if (!dragged) return undefined;
        const moving = filesIn(dragged.paths);
        if (moving.some((p) => to === p || to.startsWith(`${p}/`) || !movable(p, to)))
          return undefined;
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
    const target = s?.state.drag?.targetId;
    return target != null && s?.tree.findLayout(target)?.node.key === `asset:${path}`;
  }

  /** What every tile and row shares: its selection, pointer handlers, menu and drag. */
  function item({ t, msg }: BuildContext, e: AssetEntry, node: UiNode): UiNode {
    const target = e.folder && dropOn(e.path);
    const background = target ? t.color.accent.muted : list.background(t, e.path);
    return list.row(e.path, {
      ...node,
      key: `asset:${e.path}`,
      name: spoken(msg, e),
      ...(!e.folder && {
        tooltip: {
          title: e.name,
          description: assets.lookOf(e.kind).label(msg),
          data: [e.path, assets.idOf(e.path)].filter((line) => line !== undefined),
        },
      }),
      style: {
        ...node.style,
        radius: t.radius.sm,
        background,
        ...(target && { border: { width: t.stroke.hairline, color: t.color.accent.base } }),
      },
      variants: rowHover(t, background),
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
    });
  }

  /** A type's name, as a caption. */
  function typeText({ t, msg }: BuildContext, e: AssetEntry): UiText {
    const { label, own } = assets.lookOf(e.kind);
    const text = { content: label(msg), style: textStyle(t.type.caption), maxLines: 1 };
    return own ? verbatim(text) : text;
  }

  function tile(ctx: BuildContext, e: AssetEntry): UiNode {
    const { t } = ctx;
    const type = e.folder ? undefined : assets.lookOf(e.kind);
    const ref = e.folder ? undefined : thumbnailRef(e.kind, e.path);
    const image = ref === undefined ? undefined : thumbnails.get(ref);
    const selected = selection.ids.includes(e.path);
    const overlay = (node: UiNode): UiNode => ({
      ...node,
      style: { ...node.style, position: "absolute", left: 0, bottom: 0 },
    });
    return item(ctx, e, {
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
              : { ...icon(type?.icon ?? "folder", t.size.iconXl), key: "icon" },
            ...(type && image
              ? [
                  overlay({
                    key: "badge",
                    style: {
                      width: BADGE,
                      height: BADGE + STRIPE,
                      padding: [0, 0, STRIPE, 0],
                      alignItems: "center",
                      justifyContent: "center",
                      radius: [0, t.radius.sm, 0, 0],
                      background: t.color.surface.raised,
                      color: t.color.text.secondary,
                    },
                    children: [{ ...icon(type.icon, t.size.iconSm), key: "icon" }],
                  }),
                ]
              : []),
            ...(type
              ? [
                  overlay({
                    key: "stripe",
                    style: {
                      width: thumb,
                      height: STRIPE,
                      background: t.color.assetType[type.hue],
                    },
                  }),
                ]
              : []),
          ],
        },
        {
          key: "label",
          style: { width: "100%", flexDirection: "column", padding: [0, 2] },
          children: [
            list.renameBox(ctx, e.path, "caption", { width: "100%" }) ?? {
              key: "name",
              style: { color: selected ? t.color.text.primary : t.color.text.secondary },
              text: verbatim({
                content: e.name,
                style: textStyle(t.type.caption),
                align: "center",
                overflow: "ellipsis-middle",
                maxLines: 1,
              }),
            },
            ...(type
              ? [
                  {
                    key: "type",
                    style: { color: t.color.text.tertiary },
                    text: { ...typeText(ctx, e), align: "center" },
                  } satisfies UiNode,
                ]
              : []),
          ],
        },
      ],
    });
  }

  function row(ctx: BuildContext, e: AssetEntry): UiNode {
    const { t } = ctx;
    const type = e.folder ? undefined : assets.lookOf(e.kind);
    const selected = selection.ids.includes(e.path);
    return item(ctx, e, {
      role: "listitem",
      style: {
        position: "relative",
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8, 0, 10],
      },
      children: [
        ...(type
          ? [
              {
                key: "stripe",
                style: {
                  position: "absolute",
                  left: 0,
                  top: 3,
                  bottom: 3,
                  width: STRIPE,
                  radius: t.radius.xs,
                  background: t.color.assetType[type.hue],
                },
              } satisfies UiNode,
            ]
          : []),
        {
          ...icon(type?.icon ?? "folder", t.size.icon),
          key: "icon",
          style: {
            flexShrink: 0,
            color: selected ? t.color.text.primary : t.color.text.secondary,
          },
        },
        list.renameBox(ctx, e.path, "body", { flexGrow: 1 }) ?? {
          key: "name",
          style: { flexGrow: 1, flexShrink: 1, minWidth: 0, color: t.color.text.primary },
          text: verbatim({
            content: e.name,
            style: textStyle(t.type.body),
            overflow: "ellipsis-middle",
            maxLines: 1,
          }),
        },
        ...(type
          ? [
              {
                key: "type",
                style: {
                  width: TYPE_COLUMN,
                  flexShrink: 0,
                  color: t.color.text.secondary,
                },
                text: typeText(ctx, e),
              } satisfies UiNode,
            ]
          : []),
      ],
    });
  }

  /** The headers of the list view's columns, which order the rows. */
  function header(ctx: BuildContext): UiNode {
    const { t, msg } = ctx;
    const column = (by: AssetOrder, label: string, style: UiStyle): UiNode => {
      const tooltip = ctx.commandTooltip(`assets.sort-${by}`);
      return {
        key: `by-${by}`,
        role: "button",
        name: tooltip.title,
        states: { checked: sort === by },
        tooltip,
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: 4,
          minWidth: 0,
          color: sort === by ? t.color.text.secondary : t.color.text.tertiary,
          ...style,
        },
        variants: { hover: { color: t.color.text.primary } },
        children: [
          {
            key: "label",
            text: { content: label, style: textStyle(t.type.caption), maxLines: 1 },
          },
          ...(sort === by ? [{ ...icon("chevron-down", t.size.iconXs), key: "order" }] : []),
        ],
        onClick: () => run(`assets.sort-${by}`),
      };
    };
    return {
      key: "assets-header",
      style: {
        height: t.size.row,
        flexShrink: 0,
        flexDirection: "row",
        alignItems: "center",
        gap: 8,
        padding: [0, 8, 0, 10],
      },
      children: [
        column("name", msg.assets.name, { flexGrow: 1, flexShrink: 1, flexBasis: 0 }),
        column("type", msg.assets.type, { width: TYPE_COLUMN, flexShrink: 0 }),
      ],
    };
  }

  /** A button for each type there is under the folder, which narrow the files to theirs. */
  function chips(ctx: BuildContext): UiNode[] {
    const { t, msg } = ctx;
    const there = typesIn(assets, msg, folder);
    const kinds = [...there, ...[...types].filter((kind) => !there.includes(kind))];
    if (kinds.length < 2 && types.size === 0) return [];
    return [
      {
        key: "types",
        role: "group",
        name: msg.assets.types,
        style: {
          maxWidth: "100%",
          flexDirection: "row",
          alignItems: "center",
          flexWrap: "wrap",
          gap: 4,
        },
        children: kinds.map((kind): UiNode => {
          const type = assets.lookOf(kind);
          const on = types.has(kind);
          const content = type.label(msg);
          return {
            key: `type-${kind}`,
            role: "button",
            name: content,
            states: { checked: on },
            style: {
              height: t.size.controlSm,
              flexShrink: 0,
              flexDirection: "row",
              alignItems: "center",
              gap: 4,
              padding: [0, 8, 0, 6],
              radius: t.radius.full,
              border: {
                width: t.stroke.hairline,
                color: on ? t.color.accent.base : t.color.border.default,
              },
              background: on ? t.color.accent.muted : undefined,
              color: on ? t.color.text.primary : t.color.text.secondary,
            },
            variants: rowHover(t, on ? t.color.accent.muted : undefined),
            children: [
              { ...icon(type.icon, t.size.iconXs), key: "icon" },
              {
                key: "label",
                text: { content, style: textStyle(t.type.caption), verbatim: type.own },
              },
            ],
            onClick() {
              const next = new Set(types);
              if (!next.delete(kind)) next.add(kind);
              types = next;
              rebuild();
            },
          };
        }),
      },
    ];
  }

  const cellWidth = () => thumb + 24;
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
          text: {
            content: label,
            style: textStyle(ctx.t.type.body),
            maxLines: 1,
            verbatim: key !== "root" || options.projectName?.() !== undefined,
          },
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
        crumb("root", options.projectName?.() ?? msg.panels.assets, "", parts.length === 0),
        ...parts.flatMap((part, i) => [
          chevron(i),
          crumb(`crumb-${i}`, part, parts.slice(0, i + 1).join("/"), i === parts.length - 1),
        ]),
      ],
    };
  }

  function toolbar(ctx: BuildContext): UiNode {
    const { t } = ctx;
    return {
      key: "assets-toolbar",
      style: {
        minHeight: t.size.toolbar,
        flexShrink: 0,
        flexDirection: "row",
        flexWrap: "wrap",
        alignItems: "center",
        gap: 8,
        padding: [4, 8, 4, 12],
      },
      children: [
        crumbs(ctx),
        { key: "space", style: { flexGrow: 1 } },
        filter.node(ctx, { width: 200, flexGrow: 0 }),
        ...chips(ctx),
      ],
    };
  }

  /** The link of an empty folder that runs `id`, while the Host has `methods`. */
  const link = (ctx: BuildContext, id: string, title: string, methods: readonly string[]) =>
    methods.every(can) ? [commandLink(ctx, id, run, title)] : [];

  const browser: AssetBrowser = {
    build(ctx: BuildContext): UiNode {
      const { t, msg } = ctx;
      const shown = entries();
      const filtered = filtering();
      const links = () => [
        ...link(ctx, "assets.import", msg.assets.import, ["host.import_files", "host.pick_files"]),
        ...link(ctx, "assets.reveal", msg.assets.reveal, ["host.reveal"]),
      ];
      const items: UiNode =
        shown.length === 0
          ? list.node({
              ...emptyState(ctx, ITEMS, filtered ? msg.assets.noMatches : msg.assets.empty, {
                actions: filtered ? [] : links(),
              }),
              name: msg.panels.assets,
            })
          : list.node({
              ...(view === "grid"
                ? virtualGrid({
                    key: ITEMS,
                    count: shown.length,
                    cellWidth: cellWidth(),
                    cellHeight: thumb + 42,
                    gap: GAP,
                    cell: (i) => tile(ctx, shown[i] as AssetEntry),
                    style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
                  })
                : virtualList({
                    key: ITEMS,
                    count: shown.length,
                    rowHeight: t.size.row,
                    row: (i) => row(ctx, shown[i] as AssetEntry),
                    style: { flexGrow: 1, flexBasis: 0, minHeight: 0 },
                  })),
              name: msg.panels.assets,
              onWheel(w) {
                if (!(w.modifiers & CTRL) || w.dy === 0) return;
                w.stop();
                const step = w.dy < 0 ? THUMB.step : -THUMB.step;
                thumb = Math.max(THUMB.min, Math.min(THUMB.max, thumb + step));
                save();
                rebuild();
              },
            });
      return {
        key: PANEL,
        style: { position: "relative", flexGrow: 1, flexDirection: "column", minHeight: 0 },
        // The mouse's back and forward buttons.
        onPointerDown(e) {
          if (e.button === 3) run("assets.back");
          if (e.button === 4) run("assets.forward");
        },
        children: [
          toolbar(ctx),
          {
            key: "assets-body",
            style: {
              flexGrow: 1,
              flexBasis: 0,
              minHeight: 0,
              padding: [4, 12, 0, 12],
              flexDirection: "column",
            },
            children: [...(view === "list" && shown.length > 0 ? [header(ctx)] : []), items],
          },
        ],
      };
    },

    actions(ctx: BuildContext): readonly UiNode[] {
      return [
        iconButton(ctx.t, {
          key: "assets-view",
          icon: view === "grid" ? "view-grid" : "view-list",
          tooltip: ctx.commandTooltip("assets.toggle-view"),
          onClick: () => run("assets.toggle-view"),
        }),
      ];
    },

    folder: home,
    selected: () => selection.ids,
    state: () => ({ folder, view, sort }),

    async opened(): Promise<void> {
      made = [];
      dirs = undefined;
      folder = "";
      view = "grid";
      thumb = THUMB.min;
      sort = "name";
      back.length = 0;
      forward.length = 0;
      clearFilter();
      selection = NO_SELECTION;
      const project = await options.main.call("host.project").catch(() => undefined);
      dirs = project && [project.assets, project.code];
      const stored = await options.store?.read().catch(() => undefined);
      let kept: Record<string, unknown> = {};
      try {
        kept = stored === undefined ? {} : parseToml(stored);
      } catch {
        // A file that does not parse keeps the defaults.
      }
      if (typeof kept.folder === "string") folder = kept.folder;
      if (kept.view === "grid" || kept.view === "list") view = kept.view;
      if (kept.sort === "name" || kept.sort === "type") sort = kept.sort;
      const size = kept.thumbnail;
      if (typeof size === "number" && size >= THUMB.min && size <= THUMB.max)
        thumb = Math.round(size / THUMB.step) * THUMB.step;
      rebuild();
    },

    frame: () => list.frame(),

    register(commands: CommandRegistry): void {
      registry = commands;
      const needsAsset = () =>
        selection.ids.length === 0 ? (m: Messages) => m.assets.requiresAsset : undefined;
      const needsMovable = () =>
        needsAsset() ??
        (selection.ids.some(fixed) ? (m: Messages) => m.assets.requiresMovable : undefined);
      /** Whatever the edited App's files are now, after a command changed them. */
      const after = async <T>(done: T): Promise<T> => {
        await assets.relist();
        return done;
      };
      /**
       * Moves each of `chosen` to where `to` puts it, undoably, with the folders made in the Panel
       * that are in it; one holding no file moves only there. The Asset Selection follows.
       */
      const relocate = async (
        ctx: CommandContext,
        chosen: readonly string[],
        to: (from: string) => string,
      ) => {
        const move = async (m: { from: string; to: string }) => {
          const under = (p: string) => p === m.from || p.startsWith(`${m.from}/`);
          if (assets.paths.some(under)) await ctx.call(EDITED_APP, "asset.move", m);
          made = made.map((f) => (under(f) ? m.to + f.slice(m.from.length) : f));
          // The next one's name is free beside this one.
          await assets.relist();
        };
        const moves: { from: string; to: string }[] = [];
        const run = async (pairs: readonly { from: string; to: string }[]) => {
          for (const m of pairs) await move(m);
        };
        try {
          for (const from of chosen) {
            const m = { from, to: to(from) };
            await move(m);
            moves.push(m);
          }
        } finally {
          // One that fails leaves those before it moved, which Undo takes back.
          if (moves.length > 0) {
            ctx.group.record({
              undo: () => run(moves.map((m) => ({ from: m.to, to: m.from })).reverse()),
              redo: () => run(moves),
            });
          }
        }
        const swap = (id: string) => moves.find((m) => m.from === id)?.to ?? id;
        select(selectionOf(selection.ids.map(swap), selection.active && swap(selection.active)));
        return moves;
      };
      const openCode = async (ctx: CommandContext, path: string) => {
        if (!can("host.open_code")) {
          const text = (m: Messages) => m.commands.requiresCodeEditor;
          throw new CommandError(text(enUS), { kind: "info", text });
        }
        await ctx.call(EDITED_APP, "host.open_code", { path });
      };
      /**
       * Opens a file by its kind: code in the system's code editor, a Scene in place of the World, an effect in the VFX Graph, a
       * Material in the Inspector, which shows the selected Asset.
       */
      const openers: Readonly<Record<string, (ctx: CommandContext, path: string) => unknown>> = {
        "icicle.scene": (ctx, path) =>
          commands.run("scene.open", { path }, ctx.source, ctx.interactive),
        "icicle.vfx": (ctx, path) => commands.run("vfx.open", { path }, ctx.source, false),
        "icicle.script": openCode,
        "icicle.shader": openCode,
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
            clearFilter();
            go(path);
            return;
          }
          select(selectionOf([path]));
          await openers[assets.kindOf(path)]?.(ctx, path);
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
          if (args.text !== undefined) filter.text = args.text;
          if (args.types !== undefined) types = new Set(args.types);
          await filter.focus(commands, ctx.source);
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
      for (const by of ["name", "type"] as const) {
        commands.register({
          id: `assets.sort-${by}`,
          title: by === "name" ? (m) => m.assets.sortName : (m) => m.assets.sortType,
          icon: "sort",
          checked: () => sort === by,
          run() {
            sort = by;
            save();
            rebuild();
          },
        });
      }
      commands.register({
        id: "assets.rename",
        title: (m) => m.assets.rename,
        icon: "rename",
        params: renameArgs,
        // Asked from the Palette or a menu it renames the active one.
        enabled: (ctx) => (ctx.interactive ? needsMovable() : undefined),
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
          const ending = isFolder(path) ? "" : assets.split(path)[1];
          const bare =
            ending !== "" && name.endsWith(ending) ? name.slice(0, -ending.length) : name;
          if (bare.trim() === "") throw new Error(`"${name}" is no file name.`);
          const to = join(folderOf(path), bare + ending);
          const held = list.focused === path;
          if (to !== path) await relocate(ctx, [path], () => to);
          if (held) list.focus(to);
          return { path: to };
        },
      });
      commands.register({
        id: "assets.duplicate",
        title: (m) => m.assets.duplicate,
        icon: "duplicate",
        params: optionalPathsArgs,
        enabled: (ctx) => (ctx.interactive ? needsAsset() : undefined),
        async run(ctx, args: SchemaValue<typeof optionalPathsArgs> = {}) {
          const targets = (args.paths ?? selection.ids).filter((p) => !isFolder(p));
          if (targets.length === 0)
            throw new Error("Requires at least one asset path to duplicate.");
          const copies: string[] = [];
          for (const from of targets) {
            const to = free(from);
            await ctx.call(EDITED_APP, "asset.copy", { from, to });
            // The next copy's name is free beside this one.
            await assets.relist();
            copies.push(to);
          }
          select(selectionOf(copies));
          return { paths: copies };
        },
      });
      commands.register({
        id: "assets.delete",
        title: (m) => m.assets.delete,
        icon: "delete",
        params: optionalPathsArgs,
        enabled: (ctx) =>
          ctx.interactive
            ? needsMovable()
            : selection.ids.some(fixed)
              ? (m) => m.assets.requiresMovable
              : undefined,
        // Asking makes sure, as deleting cannot be undone.
        async ask(ctx) {
          const gone = selection.ids;
          const runs = await Promise.all(
            gone
              .filter((path) => !made.includes(path))
              .map((path) =>
                ctx.call(EDITED_APP, "asset.delete", { path, dryRun: true }).catch(() => undefined),
              ),
          );
          const deleted = new Set(runs.flatMap((r) => r?.deleted ?? []));
          const broken = new Set(
            runs.flatMap((r) => [
              ...(r?.broken.map((b) => b.file) ?? []),
              ...(r?.mentions.map((m) => m.file).filter((f) => assets.paths.includes(f)) ?? []),
            ]),
          );
          const left = [...broken].filter((file) => !deleted.has(file));
          const named = (m: Messages, path: string) => {
            if (isFolder(path)) return baseName(path);
            const file = endsIn(path, importSettingsSuffix)
              ? path.slice(0, -importSettingsSuffix.length)
              : path;
            if (!assets.paths.includes(file)) return m.assets.manifest;
            const type = assets.lookOf(assets.kindOf(file)).label(m);
            return m.assets.named({ name: assets.nameOf(file), type });
          };
          /** The first `n` of `paths` by name, and how many more there are. */
          const listed = (m: Messages, paths: readonly string[], n: number) => {
            const names = paths
              .slice(0, n)
              .map((path) => named(m, path))
              .reduce((first, next) => m.assets.listed({ first, next }));
            const left = paths.length - n;
            return { names, more: left > 0 ? m.assets.more({ n: left }) : "" };
          };
          const ok = await ctx.quickPick({
            placeholder: (m) => m.assets.deleteTitle(listed(m, gone, 3)),
            items: [
              {
                id: "delete",
                label: (m: Messages) => m.common.delete,
                tooltip: (m: Messages) => m.assets.deleteBody,
                ...(left.length > 0 && {
                  keys: (m: Messages) => m.assets.breaks(listed(m, left, 2)),
                }),
                value: true,
              },
              { id: "cancel", label: (m: Messages) => m.common.cancel, value: false },
            ],
          });
          return ok ? {} : undefined;
        },
        async run(ctx, args: SchemaValue<typeof optionalPathsArgs> = {}) {
          const gone = [...(args.paths ?? selection.ids)];
          if (gone.length === 0) throw new Error("Requires at least one asset path to delete.");
          if (gone.some(fixed)) throw new Error("Cannot delete a fixed Project directory.");
          const broken: { file: string; ref: string }[] = [];
          for (const path of gone) {
            if (made.includes(path)) made = made.filter((m) => m !== path);
            else broken.push(...(await ctx.call(EDITED_APP, "asset.delete", { path })).broken);
          }
          select(NO_SELECTION);
          ctx.status((m) => m.assets.deleted({ n: gone.length }));
          return after({ deleted: gone, broken });
        },
      });
      const copy = (
        id: string,
        title: (m: Messages) => string,
        receipt: (m: Messages) => string,
        of: (asset: ShownAsset, ref: string) => Optional<string>,
      ) =>
        commands.register({
          id,
          title,
          icon: "copy",
          params: refArgs,
          // With a reference it copies of that, whatever is selected.
          enabled: (ctx) =>
            ctx.source === "palette" || ctx.source === "key" ? copyReason(id) : undefined,
          run(ctx, { ref }: SchemaValue<typeof refArgs>) {
            const texts =
              ref === undefined
                ? selection.ids.map((path) => copyText[id]?.(path))
                : [of(assets.shown(ref), ref)];
            const text = texts.filter((t) => t !== undefined).join("\n");
            if (text === "") throw new Error("There is nothing to copy.");
            surface()?.copy(text);
            ctx.status(receipt);
            return { text };
          },
        });
      copy(
        "assets.copy-id",
        (m) => m.assets.copyId,
        (m) => m.assets.copiedId,
        (asset) => asset.id,
      );
      copy(
        "assets.copy-reference",
        (m) => m.assets.copyReference,
        (m) => m.assets.copiedReference,
        ({ kind, path }, ref) => (path === undefined ? ref : assets.refOf(kind, path)),
      );
      copy(
        "assets.copy-path",
        (m) => m.assets.copyPath,
        (m) => m.assets.copiedPath,
        (asset) => asset.path,
      );
      commands.register({
        id: "assets.reveal",
        title: (m) => m.assets.reveal,
        icon: "reveal",
        params: pathArgs,
        enabled: () => (can("host.reveal") ? undefined : (m) => m.commands.requiresFileManager),
        async run(ctx, args: SchemaValue<typeof pathArgs>) {
          const path = args.path ?? selection.active ?? folder;
          await ctx.call(EDITED_APP, "host.reveal", { path });
        },
      });
      commands.register({
        id: "assets.import",
        title: (m) => m.assets.import,
        icon: "add",
        params: importArgs,
        enabled: (ctx) => {
          if (!can("host.import_files")) return (m) => m.commands.requiresFileDialog;
          if (ctx.interactive && !can("host.pick_files"))
            return (m) => m.commands.requiresFileDialog;
          return undefined;
        },
        async ask(ctx) {
          const picked = await ctx.call(EDITED_APP, "host.pick_files", { multiple: true });
          return picked.paths.length === 0 ? undefined : { paths: picked.paths };
        },
        async run(_ctx, { paths: chosen, folder: to }: SchemaValue<typeof importArgs>) {
          await options.importFiles?.(chosen, to ?? home());
        },
      });
      commands.register({
        id: "assets.move",
        title: (m) => m.assets.move,
        icon: "folder",
        params: moveArgs,
        // Asked from the Palette or a menu it moves the Asset Selection.
        enabled: (ctx) => (ctx.interactive ? needsMovable() : undefined),
        ask(ctx) {
          const moving = filesIn(selection.ids);
          const inside = (f: string) => moving.some((p) => f === p || f.startsWith(`${p}/`));
          const folders = new Set([
            "",
            ...made,
            ...(dirs ?? []),
            ...assets.paths.flatMap((p) =>
              p
                .split("/")
                .slice(0, -1)
                .map((_, i, d) => d.slice(0, i + 1).join("/")),
            ),
          ]);
          return ctx.quickPick<SchemaValue<typeof moveArgs>>({
            placeholder: (m) => m.assets.searchFolders,
            items: [...folders]
              .filter(
                (f) =>
                  !inside(f) &&
                  moving.every((p) => movable(p, f)) &&
                  moving.some((p) => folderOf(p) !== f),
              )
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
          const moves = await relocate(ctx, chosen, (from) => free(join(to, baseName(from))));
          return { moved: moves };
        },
      });
      commands.register({
        id: "assets.new-folder",
        title: (m) => m.assets.newFolder,
        icon: "folder",
        params: nameArgs,
        run(_ctx, args: SchemaValue<typeof nameArgs>) {
          const path = free(join(home(), args.name ?? "new-folder"));
          go(folderOf(path));
          made = [...made, path];
          select(selectionOf([path]));
          if (args.name === undefined) startRename(path);
          return { path };
        },
      });
      /** Writes a new file at `wanted`, or a name free beside it, and shows it. */
      const write = async (
        ctx: CommandContext,
        wanted: string,
        content: { readonly json: JsonValue } | { readonly text: string },
      ) => {
        const path = free(wanted);
        await ctx.call(EDITED_APP, "asset.write", { path, ...content, create: true });
        await assets.relist();
        go(folderOf(path));
        select(selectionOf([path]));
        return path;
      };
      /** Writes a new file of an authored kind and renames it in place when interactive without an explicit name. */
      const create =
        (defaultStem: string, suffix: string, json: JsonValue) =>
        async (ctx: CommandContext, args: SchemaValue<typeof createAssetArgs> = {}) => {
          const name = args.name?.trim();
          const stem =
            name && name.length > 0
              ? endsIn(name, suffix)
                ? name
                : `${name}${suffix}`
              : `${defaultStem}${suffix}`;
          const path = await write(ctx, join(args.folder ?? home(), stem), { json });
          if (ctx.interactive && !name) startRename(path);
          return { path };
        };
      commands.register({
        id: "assets.new-material",
        title: (m) => m.assets.newMaterial,
        icon: "material",
        params: createAssetArgs,
        run: create("new-material", materialSuffix, { shadingModel: "icicle.pbr@1", params: {} }),
      });
      commands.register({
        id: "assets.new-scene",
        title: (m) => m.assets.newScene,
        icon: "scene",
        params: createAssetArgs,
        run: create("new-scene", sceneSuffix, { format: "icicle.scene@1", entities: [] }),
      });
      commands.register({
        id: "assets.new-script",
        title: (m) => m.assets.newScript,
        icon: "script",
        params: scriptArgs,
        // Its name is asked for first, as the Component in it has it too.
        async ask(ctx) {
          const name = await ctx.inputBox({
            placeholder: (m) => m.assets.scriptName,
            value: "new-script",
            validate: (text) =>
              SCRIPT_NAME.test(text) ? undefined : (m) => m.assets.scriptNameInvalid,
          });
          return name === undefined ? undefined : { name };
        },
        async run(ctx, { name }: SchemaValue<typeof scriptArgs>) {
          if (!SCRIPT_NAME.test(name)) throw new Error(`"${name}" is not a name of a Script.`);
          const to = dirs && dirOf(folder) !== dirs[1] ? dirs[1] : folder;
          const path = free(join(to, `${name}.ts`));
          const text = scriptText(assets.split(path)[0]);
          return { path: await write(ctx, path, { text }) };
        },
      });
      commands.register({
        id: "assets.quick-open",
        title: (m) => m.assets.quickOpen,
        icon: "search",
        params: pathArgs,
        ask: (ctx) =>
          ctx.quickPick({ placeholder: (m) => m.assets.searchAssets, items: assets.items() }),
        async run(ctx, { path }: SchemaValue<typeof pathArgs>) {
          if (path === undefined) return;
          // A Scene opens; anything else shows in its folder, selected.
          if (assets.kindOf(path) === "icicle.scene") {
            await commands.run("assets.open", { path }, ctx.source, ctx.interactive);
            return;
          }
          clearFilter();
          go(folderOf(path));
          select(selectionOf([path]));
          await commands.run("panel.focus.assets", undefined, ctx.source, false);
        },
      });
    },
  };
  return browser;
}
