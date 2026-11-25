import {
  IcicleError,
  importSettingsSuffix,
  type JsonObject,
} from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import {
  type Accessor,
  createEffect,
  createMemo,
  createSignal,
  createUniqueId,
  For,
  onCleanup,
  onSettled,
  Show,
  useContext,
} from "solid-js";
import type { Session } from "./app-sessions.ts";
import {
  type AssetBrowser,
  type AssetTarget,
  assetPathType,
  assetView,
  type BrokenRef,
  type DeleteResult,
  type Folder,
  folderTree,
  forbiddenChars,
  nameProblem,
  namesIn,
} from "./asset-browser.ts";
import { droppedAsset, fileAsset } from "./asset-drop.ts";
import { PanelWindow } from "./dock.tsx";
import { type Dragged, dragged } from "./drag.ts";
import {
  assetBackgroundMenu,
  assetFileMenu,
  assetFolderMenu,
  assetSubAssetMenu,
  moveAsset,
} from "./editor-commands.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { fieldEditor, fieldPatch, mergePatch } from "./field-editor.ts";
import { m } from "./i18n/i18n.ts";
import { MaterialPanel } from "./material-panel.tsx";
import { type CommandUi, ContextMenu, type MenuAt } from "./menu.tsx";
import { Field } from "./panels.tsx";
import {
  Box,
  ChevronRight,
  Circle,
  Clapperboard,
  File as FileIcon,
  Folder as FolderIcon,
  Image as ImageIcon,
  LayoutGrid,
  List,
  TriangleAlert,
} from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button, IconButton } from "./ui/button.tsx";
import { EmptyLine } from "./ui/empty-state.tsx";
import { SearchBox } from "./ui/search-box.tsx";

const css = `
.dockview-theme-icicle .icicle-panel[data-panel=assets] { padding: 0; overflow: hidden; }
.icicle-assets { display: grid; height: 100%; grid-template: minmax(0, 1fr) / minmax(0, 1fr) minmax(240px, 36%); }
.icicle-assets[data-arrange=stacked] { grid-template: minmax(0, 1fr) minmax(0, 1fr) / minmax(0, 1fr); }
.icicle-assets-files { display: flex; flex-direction: column; min-width: 0; min-height: 0; }
.icicle-assets-bar { display: flex; align-items: center; gap: var(--space-4); padding: var(--space-4) var(--space-8); }
.icicle-assets-bar .icicle-search { width: 160px; flex: 0 1 auto; }
.icicle-assets-bar nav { display: flex; align-items: center; flex: 1; min-width: 0; overflow: hidden; color: var(--text-secondary); }
.icicle-assets-bar nav > svg { flex: none; width: var(--size-icon-sm); height: var(--size-icon-sm); color: var(--text-muted); }
.icicle-assets-bar nav > button {
  border: 0; background: none; color: inherit; padding: 0 var(--space-4); height: var(--size-control);
  border-radius: var(--radius-control); white-space: nowrap; display: flex; align-items: center;
}
.icicle-assets-bar nav > button:hover { background: var(--row-bg-hover); color: var(--text-primary); }
.icicle-assets-bar nav > button:last-child { color: var(--text-primary); }
.icicle-assets [data-files] { flex: 1; min-height: 0; overflow: auto; padding: 0 var(--space-4) var(--space-4); }
.icicle-assets [data-files] > ul { padding: 0; }
.icicle-assets li > button { display: flex; align-items: center; gap: var(--space-6); width: 100%; min-width: 0; text-align: start; }
.icicle-assets li > button > [data-name] { overflow: hidden; text-overflow: ellipsis; }
.icicle-assets [data-unapplied] { flex: none; width: 6px; height: 6px; border-radius: 50%; background: var(--accent-fg); }
.icicle-assets li > [data-renaming] { display: flex; align-items: flex-start; gap: var(--space-6); min-width: 0; }
.icicle-assets-rename { display: flex; flex-direction: column; flex: 1; min-width: 0; }
.icicle-assets-rename > [role=alert] { color: var(--error-fg); font-size: var(--font-xs); line-height: var(--line-xs); }
.icicle-assets [data-display=grid] li > [data-renaming] { flex-direction: column; align-items: center; }
.icicle-assets-details [data-deleting] ul { margin: var(--space-2) 0; padding-inline-start: var(--space-12); word-break: break-all; }
.icicle-assets-details [data-deleting] p { margin: 0; }
.icicle-assets [data-cut] { opacity: 0.5; }
.icicle-assets [data-broken] {
  flex: none; align-self: flex-end; width: 6px; height: 6px; border-radius: 50%;
  margin-inline-start: calc(-1 * var(--space-6) - 4px); background: var(--warning-fg);
}
.icicle-assets-bar [data-broken-refs] { color: var(--warning-fg); }
.icicle-assets [data-broken-list] { padding: 0; }
.icicle-assets [data-broken-list] button { display: block; width: 100%; text-align: start; word-break: break-all; }
.icicle-assets [data-drop-target] { outline: 2px solid var(--focus-ring); outline-offset: -2px; }
.icicle-assets [data-thumbnail] {
  flex: none; display: grid; place-items: center; width: 20px; height: 20px;
  object-fit: contain; image-rendering: pixelated; color: var(--icon-default);
}
.icicle-assets [data-thumbnail] > svg { width: var(--size-icon); height: var(--size-icon); }
.icicle-assets [data-display=grid] > ul { display: grid; grid-template-columns: repeat(auto-fill, minmax(80px, 1fr)); gap: var(--space-4); }
.icicle-assets [data-display=grid] li > button { flex-direction: column; gap: var(--space-4); padding: var(--space-6) var(--space-4); }
.icicle-assets [data-display=grid] li > button > [data-name] { width: 100%; text-align: center; font-size: var(--font-xs); line-height: var(--line-xs); }
.icicle-assets [data-display=grid] [data-thumbnail] { width: 56px; height: 48px; border-radius: var(--radius-control); background: var(--bg-input); }
.icicle-assets [data-display=grid] [data-thumbnail] > svg { width: var(--size-icon-lg); height: var(--size-icon-lg); stroke-width: 1.5; }
.icicle-assets-details { overflow: auto; min-width: 0; padding: var(--space-8) var(--space-12); border-inline-start: 1px solid var(--border-subtle); }
.icicle-assets[data-arrange=stacked] .icicle-assets-details { border-inline-start: 0; border-top: 1px solid var(--border-subtle); }
.icicle-assets-details h3 { margin: 0; font-weight: var(--weight-semibold); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.icicle-assets-details h3 + p { margin: 0 0 var(--space-8); color: var(--text-muted); font-size: var(--font-xs); line-height: var(--line-xs); word-break: break-all; }
.icicle-assets-details .icicle-banner { margin-bottom: var(--space-8); }
.icicle-assets-details dl { display: grid; grid-template-columns: auto 1fr; gap: var(--space-2) var(--space-12); margin: 0 0 var(--space-8); }
.icicle-assets-details dt { color: var(--text-secondary); }
.icicle-assets-details dd { margin: 0; min-width: 0; word-break: break-all; }
.icicle-assets-details dd > p { margin: 0; }
.icicle-assets [data-assets] { padding: 0; }
.icicle-assets [data-assets] li { display: flex; align-items: center; gap: var(--space-6); }
.icicle-assets [data-assets] li > button { display: block; width: auto; flex: 0 1 auto; overflow: hidden; text-overflow: ellipsis; }
.icicle-assets [data-assets] code { flex: none; word-break: normal; }
.icicle-assets [data-assets] [data-state] { margin-inline-start: auto; color: var(--text-muted); }
.icicle-assets [data-settings] [data-gone] { color: var(--text-muted); font-size: var(--font-xs); }
.icicle-assets [data-settings] > footer { display: flex; justify-content: flex-end; gap: var(--space-4); margin-top: var(--space-8); }
`;

const noEntities: ReadonlyMap<number, TreeEntity> = new Map();
const noFolder: Folder = { folders: new Map(), files: [] };

/** The folder at `path` ("a/b", "" for the root), none if there is none. */
const folderAt = (root: Folder, path: string): Folder | undefined =>
  path === ""
    ? root
    : path.split("/").reduce<Folder | undefined>((f, n) => f?.folders.get(n), root);

/** The folder's files and those of the folders in it, each folder's before its own files. */
const filesIn = (folder: Folder): string[] => [
  ...[...folder.folders.values()].flatMap(filesIn),
  ...folder.files,
];

const fileName = (path: string) => path.slice(path.lastIndexOf("/") + 1);
/** The folder holding the file or folder at `path`, "" for the root. */
const parentOf = (path: string) => path.slice(0, Math.max(path.lastIndexOf("/"), 0));

/** The icon of a file with no Thumbnail, by what claims it. */
function FileKindIcon(props: { browser: AssetBrowser; path: string }): JSX.Element {
  const claim = props.browser.claim(props.path);
  const kind = claim && "kind" in claim ? claim.kind : undefined;
  const produces = claim && "importer" in claim ? claim.importer.produces : [];
  const Icon =
    kind === "icicle.scene"
      ? Clapperboard
      : kind === "icicle.material"
        ? Circle
        : produces.includes("icicle.mesh")
          ? Box
          : produces.includes("icicle.texture")
            ? ImageIcon
            : FileIcon;
  return <Icon />;
}

/**
 * Edits a file's or folder's name in place: Enter or leaving commits it, Esc gives up. A name
 * refused keeps the box open, saying why under it.
 */
function RenameBox(props: {
  target: AssetTarget;
  /** Resolves to why the name was refused, if it was. */
  commit: (name: string) => Promise<string | undefined>;
  cancel: () => void;
}): JSX.Element {
  const name = fileName(props.target.path);
  const [error, setError] = createSignal<string>();
  const errorId = createUniqueId();
  let input!: HTMLInputElement;
  let done = false;
  let busy = false;
  onSettled(() => {
    input.focus();
    // The name without its extension, ready to type over.
    const dot = name.lastIndexOf(".");
    input.setSelectionRange(0, props.target.kind === "file" && dot > 0 ? dot : name.length);
  });
  const commit = async () => {
    if (done || busy) return;
    busy = true;
    try {
      const refused = await props.commit(input.value);
      done = refused === undefined;
      setError(refused);
    } finally {
      busy = false;
    }
  };
  return (
    <span class="icicle-assets-rename">
      <input
        ref={input}
        class="icicle-input"
        value={name}
        translate="no"
        aria-label={m().assets.renameLabel({ name })}
        aria-invalid={error() ? "true" : undefined}
        aria-describedby={error() ? errorId : undefined}
        onKeyDown={(e) => {
          if (e.key === "Enter") void commit();
          else if (e.key === "Escape") {
            done = true;
            props.cancel();
          } else return;
          e.preventDefault();
        }}
        onBlur={() => void commit()}
      />
      <Show when={error()}>
        {(text) => (
          <span id={errorId} role="alert" translate="no">
            {text()}
          </span>
        )}
      </Show>
    </span>
  );
}

/** Asks to confirm a deletion its dry run listed, with the references it breaks; Esc cancels. */
function DeleteBanner(props: {
  deleting: AssetTarget & DeleteResult;
  confirm: () => void;
  cancel: () => void;
}): JSX.Element {
  const shown = 5;
  const d = () => props.deleting;
  const files = () => d().deleted.filter((p) => !p.endsWith(importSettingsSuffix)).length;
  let box!: HTMLDivElement;
  onSettled(() => box.querySelector<HTMLElement>("[data-cancel] > button")?.focus());
  const list = (lines: readonly string[]) => (
    <>
      <ul translate="no">
        <For each={lines.slice(0, shown)}>{(line) => <li>{line}</li>}</For>
      </ul>
      <Show when={lines.length > shown}>
        <p>{m().assets.andMore({ count: lines.length - shown })}</p>
      </Show>
    </>
  );
  return (
    // biome-ignore lint/a11y/noStaticElementInteractions: Esc reaches it from the banner's buttons
    <div
      ref={box}
      data-deleting
      onKeyDown={(e) => {
        if (e.key !== "Escape") return;
        e.preventDefault();
        props.cancel();
      }}
    >
      <Banner
        tone="warning"
        role="alertdialog"
        actions={
          <>
            <Button variant="danger" onClick={props.confirm}>
              {m().assets.delete}
            </Button>
            <span data-cancel>
              <Button onClick={props.cancel}>{m().assets.cancel}</Button>
            </span>
          </>
        }
      >
        <p>
          {d().kind === "folder"
            ? m().assets.deleteFolder({ name: fileName(d().path), count: files() })
            : m().assets.deleteFile({ name: fileName(d().path) })}
        </p>
        <Show when={d().broken.length > 0}>
          <p>{m().assets.deleteBreaks({ count: d().broken.length })}</p>
          {list(d().broken.map((b) => `${b.file} → ${b.ref}`))}
        </Show>
        <Show when={d().mentions.length > 0}>
          <p>{m().assets.deleteMentions({ count: d().mentions.length })}</p>
          {list(d().mentions.map((l) => `${l.file}:${l.line}`))}
        </Show>
      </Banner>
    </div>
  );
}

/** Panels at least this wide show the details beside the files, narrower ones under them. */
const BESIDE = 560;

/** The Project's source files, and the import of the selected one with its Import Settings. */
export function AssetsPanel(props: {
  session: Pick<Session, "client" | "assets" | "subscribe" | "report" | "scene">;
  ui: CommandUi;
  /** Where Materials are edited: the Edit App's Session, and the other Apps' that preview edits too. */
  materials?: MaterialSessions | undefined;
  /** Tells the user what a move did, where it does not show. */
  notify: (message: string) => void;
  /** Reactive; whether files may move: not during Play. */
  filesChangeable: () => boolean;
}): JSX.Element {
  const { client, assets: browser, subscribe, report } = props.session;
  const view = assetView(browser);
  const [arrange, setArrange] = createSignal<"beside" | "stacked">("beside");
  /** The panel's size and its rows in view, watched from the window it is in. */
  const watch = (win: Window & typeof globalThis) => ({
    win,
    // Only the rows in view draw Thumbnails, so a large Project keeps few Assets resident.
    rows: new win.IntersectionObserver((entries) => {
      for (const { target, isIntersecting } of entries) {
        void browser.view((target as HTMLElement).dataset.path as string, isIntersecting);
      }
    }),
    resizes: new win.ResizeObserver(([entry]) => {
      if (entry) setArrange(entry.contentRect.width >= BESIDE ? "beside" : "stacked");
    }),
  });
  const win = useContext(PanelWindow);
  let watching = watch(win());
  const unwatch = () => {
    watching.rows.disconnect();
    watching.resizes.disconnect();
  };
  onCleanup(unwatch);
  let panel!: HTMLDivElement;
  // Observers of one window stop hearing of elements moved into another.
  createEffect(win, (moved) => {
    if (moved === watching.win) return;
    unwatch();
    watching = watch(moved);
    watching.resizes.observe(panel);
    for (const row of panel.querySelectorAll("li[data-path]")) watching.rows.observe(row);
  });
  let files!: HTMLDivElement;
  onSettled(() => {
    files.scrollTop = view.scroll;
    browser.load().catch(report);
    subscribe("asset.changes", ({ events }) => browser.changed(events)).catch(report);
    subscribe("asset.file_changes", ({ paths }) => {
      browser.filesChanged(paths).catch(report);
    }).catch(report);
  });

  const tree = createMemo(() => folderTree(browser.paths(), view.folders.get()));
  /** The open folder; the root once the open one is gone. */
  const folder = () => (folderAt(tree(), view.folder.get()) ? view.folder.get() : "");
  const here = () => folderAt(tree(), folder()) ?? tree();
  const prefix = () => (folder() === "" ? "" : `${folder()}/`);
  const query = () => view.query.get().toLowerCase();
  /** The files the panel lists. */
  const listed = createMemo(() => {
    if (query() !== "") {
      return filesIn(here()).filter((p) =>
        p.slice(prefix().length).toLowerCase().includes(query()),
      );
    }
    return view.display.get() === "grid" ? here().files : filesIn(here());
  });
  // A file no longer listed is out of view, though no row of it left the viewport.
  let before = new Set<string>();
  createEffect(listed, {
    effect: (now) => {
      for (const path of before) if (!now.includes(path)) void browser.view(path, false);
      before = new Set(now);
    },
    error: (e) => report(e as Error),
  });
  const open = (path: string) => {
    view.folder.set(path);
    files.scrollTop = 0;
  };

  const [menu, setMenu] = createSignal<MenuAt>();
  const menus = {
    file: assetFileMenu,
    folder: assetFolderMenu,
    background: assetBackgroundMenu,
    asset: assetSubAssetMenu,
  };
  /** Opens the context menu of the row, which the commands then act on. */
  const openMenu = (target: AssetTarget, x: number, y: number, back?: HTMLElement) => {
    view.target.set(target);
    setMenu({ items: menus[target.kind], x, y, back });
  };
  /** What a row does with the keys that open its context menu, and with a context click. */
  const rowMenu = (target: () => AssetTarget) => ({
    onFocus: () => view.target.set(target()),
    onContextMenu: (event: MouseEvent) => {
      event.preventDefault();
      event.stopPropagation();
      openMenu(target(), event.clientX, event.clientY, event.currentTarget as HTMLElement);
    },
    onKeyDown: (event: KeyboardEvent) => {
      if (event.key !== "ContextMenu" && !(event.key === "F10" && event.shiftKey)) return;
      event.preventDefault();
      const row = event.currentTarget as HTMLElement;
      const box = row.getBoundingClientRect();
      openMenu(target(), box.left, box.bottom, row);
    },
  });
  const isCut = (kind: AssetTarget["kind"], path: string) => {
    const c = view.cut.get();
    return c?.kind === kind && c.path === path;
  };
  const isRenaming = (kind: AssetTarget["kind"], path: string) => {
    const r = view.renaming.get();
    return r?.kind === kind && r.path === path;
  };
  /** Ends editing a name, giving the focus back to the row. */
  const endRename = (target: AssetTarget) => {
    view.renaming.set(undefined);
    focusRow(target);
  };
  const focusRow = (target: AssetTarget) => {
    view.target.set(target);
    const selector =
      target.kind === "file" ? `li[data-path="${target.path}"]` : `li[data-dir="${target.path}"]`;
    // Once the row is in the page again.
    files.ownerDocument.defaultView?.requestAnimationFrame(() =>
      files.querySelector<HTMLElement>(`${selector} > button`)?.focus(),
    );
  };
  /** Renames the file or folder; resolves to why the name was refused, if it was. */
  const rename = async (target: AssetTarget, typed: string): Promise<string | undefined> => {
    const name = typed.trim();
    const at = parentOf(target.path);
    if (name === fileName(target.path)) return void endRename(target);
    const problem = nameProblem(name, namesIn([...browser.paths(), ...view.folders.get()], at));
    if (problem === "empty") return m().assets.nameEmpty;
    if (problem === "invalid") return m().assets.nameInvalid({ chars: forbiddenChars });
    if (problem === "taken") return m().assets.nameTaken;
    const to = at === "" ? name : `${at}/${name}`;
    try {
      await moveAsset(props.session, target, to, props.notify);
    } catch (error) {
      if (error instanceof IcicleError) return error.message;
      throw error;
    }
    endRename({ kind: target.kind, path: to });
  };

  /** The folder a drag shows as taking the drop. */
  const [over, setOver] = createSignal<string>();
  /** The folder tile that opens if the drag stays over it. */
  let opening: { path: string; timer: ReturnType<typeof setTimeout> } | undefined;
  const stopOpening = () => {
    clearTimeout(opening?.timer);
    opening = undefined;
  };
  onCleanup(stopOpening);
  /** Where a drop into `folder` moves what is dragged; none where the folder does not take it. */
  const dropTo = (folder: string): string | undefined => {
    const d = dragged.get();
    // A sub-Asset is no file of its own.
    if (
      !d ||
      d.kind === "entities" ||
      !props.filesChangeable() ||
      (d.kind === "asset" && d.path.includes("#")) ||
      parentOf(d.path) === folder
    )
      return;
    if (d.kind === "folder" && (folder === d.path || folder.startsWith(`${d.path}/`))) return;
    return folder === "" ? fileName(d.path) : `${folder}/${fileName(d.path)}`;
  };
  /** What a folder row, `tile`, or a segment of the path does with a drag over it. */
  const dropTarget = (folder: () => string, tile = false) => ({
    onDragOver: (event: DragEvent) => {
      if (dropTo(folder()) === undefined) return;
      event.preventDefault();
      setOver(folder());
      // The list shows what is in every folder already.
      if (!tile || view.display.get() !== "grid" || opening?.path === folder()) return;
      stopOpening();
      const path = folder();
      opening = { path, timer: setTimeout(() => open(path), 600) };
    },
    onDragLeave: () => {
      if (over() === folder()) setOver(undefined);
      if (opening?.path === folder()) stopOpening();
    },
    onDrop: (event: DragEvent) => {
      const d = dragged.get();
      const to = dropTo(folder());
      setOver(undefined);
      stopOpening();
      if (!d || d.kind === "entities" || to === undefined) return;
      event.preventDefault();
      dragged.set(undefined);
      const target: AssetTarget = { kind: d.kind === "folder" ? "folder" : "file", path: d.path };
      moveAsset(props.session, target, to, props.notify).catch(report);
    },
  });
  /** What a row does as the drag of `what` starts and ends. */
  const dragFrom = (what: () => Dragged) => ({
    onDragStart: (event: DragEvent) => {
      const d = what();
      if (d.kind === "asset") event.dataTransfer?.setData(assetPathType, d.path);
      dragged.set(d);
    },
    onDragEnd: () => {
      dragged.set(undefined);
      setOver(undefined);
      stopOpening();
    },
  });
  const confirmDelete = async (deleting: AssetTarget) => {
    view.deleting.set(undefined);
    await browser.remove(deleting.path);
    const under = `${deleting.path}/`;
    view.folders.set(
      new Set([...view.folders.get()].filter((f) => f !== deleting.path && !f.startsWith(under))),
    );
  };

  function FileRow(row: { path: string; label: string }): JSX.Element {
    let li!: HTMLLIElement;
    onCleanup(() => watching.rows.unobserve(li));
    const target = (): AssetTarget => ({ kind: "file", path: row.path });
    const icon = () => (
      <Show
        when={browser.thumbnails().get(row.path)}
        // Holds the place, so rows keep their size as Thumbnails come and go.
        fallback={
          <span data-thumbnail>
            <FileKindIcon browser={browser} path={row.path} />
          </span>
        }
      >
        {(src) => <img data-thumbnail src={src()} alt="" />}
      </Show>
    );
    const broken = () => browser.brokenRefs().filter((b) => b.file === row.path).length;
    return (
      <li
        data-path={row.path}
        ref={(element) => {
          li = element;
          watching.rows.observe(element);
        }}
      >
        <Show
          when={isRenaming("file", row.path)}
          fallback={
            <button
              type="button"
              draggable="true"
              translate="no"
              title={row.path}
              aria-current={row.path === browser.selected() ? "true" : "false"}
              data-cut={isCut("file", row.path) ? "" : undefined}
              onClick={() => browser.select(row.path).catch(report)}
              {...dragFrom(() => ({
                kind: "asset",
                path: row.path,
                // A file that cannot be read drops nothing.
                asset: client
                  .call("asset.file", { path: row.path })
                  .then(fileAsset, () => undefined),
              }))}
              {...rowMenu(target)}
            >
              {icon()}
              <Show when={broken() > 0}>
                <span
                  data-broken
                  role="img"
                  aria-label={m().assets.brokenRefs({ count: broken() })}
                />
              </Show>
              <span data-name>{row.label}</span>
              <Show when={browser.pending().has(row.path)}>
                <span data-unapplied role="img" aria-label={m().assets.unapplied} />
              </Show>
            </button>
          }
        >
          <div data-renaming>
            {icon()}
            <RenameBox
              target={target()}
              commit={(name) => rename(target(), name)}
              cancel={() => endRename(target())}
            />
          </div>
        </Show>
      </li>
    );
  }

  /** The folder's folders and files; in the list, each folder with what is in it. */
  const folderList = (f: Accessor<Folder>, at: Accessor<string>): JSX.Element => (
    <ul>
      <For each={[...f().folders.keys()]}>
        {(name) => {
          const target = (): AssetTarget => ({ kind: "folder", path: `${at()}${name}` });
          const icon = (
            <span data-thumbnail>
              <FolderIcon />
            </span>
          );
          return (
            <li data-folder={name} data-dir={target().path}>
              <Show
                when={isRenaming("folder", target().path)}
                fallback={
                  <button
                    type="button"
                    draggable="true"
                    translate="no"
                    data-cut={isCut("folder", target().path) ? "" : undefined}
                    data-drop-target={over() === target().path ? "" : undefined}
                    onClick={() => open(target().path)}
                    {...dragFrom(() => ({ kind: "folder", path: target().path }))}
                    {...dropTarget(() => target().path, true)}
                    {...rowMenu(target)}
                  >
                    {icon}
                    <span data-name>{name}</span>
                  </button>
                }
              >
                <div data-renaming>
                  {icon}
                  <RenameBox
                    target={target()}
                    commit={(typed) => rename(target(), typed)}
                    cancel={() => endRename(target())}
                  />
                </div>
              </Show>
              <Show when={view.display.get() === "list"}>
                {folderList(
                  () => f().folders.get(name) ?? noFolder,
                  () => `${at()}${name}/`,
                )}
              </Show>
            </li>
          );
        }}
      </For>
      <For each={f().files}>{(path) => <FileRow path={path} label={fileName(path)} />}</For>
    </ul>
  );

  const crumbs = () =>
    folder() === ""
      ? []
      : folder()
          .split("/")
          .map((name, i, names) => ({ name, path: names.slice(0, i + 1).join("/") }));

  return (
    <div
      class="icicle-assets"
      data-arrange={arrange()}
      ref={(element) => {
        panel = element;
        watching.resizes.observe(element);
      }}
    >
      <style>{css}</style>
      <div class="icicle-assets-files">
        <div class="icicle-assets-bar">
          <nav aria-label={m().assets.pathLabel}>
            <button
              type="button"
              aria-label={m().assets.rootLabel}
              title={m().assets.rootLabel}
              data-drop-target={over() === "" ? "" : undefined}
              onClick={() => open("")}
              {...dropTarget(() => "")}
            >
              <FolderIcon />
            </button>
            <For each={crumbs()}>
              {(crumb) => (
                <>
                  <ChevronRight />
                  <button
                    type="button"
                    translate="no"
                    data-drop-target={over() === crumb.path ? "" : undefined}
                    onClick={() => open(crumb.path)}
                    {...dropTarget(() => crumb.path)}
                  >
                    {crumb.name}
                  </button>
                </>
              )}
            </For>
          </nav>
          <Show when={browser.brokenRefs().length > 0}>
            <span data-broken-refs>
              <IconButton
                label={m().assets.brokenRefs({ count: browser.brokenRefs().length })}
                pressed={view.showingBroken.get()}
                onClick={() => view.showingBroken.set(!view.showingBroken.get())}
              >
                <TriangleAlert />
              </IconButton>
            </span>
          </Show>
          <SearchBox
            label={m().assets.filterLabel}
            clearLabel={m().assets.clearFilter}
            placeholder={m().assets.filterPlaceholder}
            value={view.query.get()}
            onInput={(q) => view.query.set(q)}
            onLeave={() => files.focus()}
          />
          <IconButton
            label={m().assets.listView}
            pressed={view.display.get() === "list"}
            onClick={() => view.display.set("list")}
          >
            <List />
          </IconButton>
          <IconButton
            label={m().assets.gridView}
            pressed={view.display.get() === "grid"}
            onClick={() => view.display.set("grid")}
          >
            <LayoutGrid />
          </IconButton>
        </div>
        {/* biome-ignore lint/a11y/noStaticElementInteractions: a context click past the rows; keys act on the rows */}
        <div
          data-files
          data-display={view.display.get()}
          tabindex="-1"
          ref={files}
          onScroll={() => {
            view.scroll = files.scrollTop;
          }}
          onContextMenu={(event) => {
            event.preventDefault();
            openMenu({ kind: "background", path: folder() }, event.clientX, event.clientY);
          }}
        >
          <Show
            when={browser.paths().length > 0}
            fallback={<EmptyLine>{m().assets.empty}</EmptyLine>}
          >
            <Show when={query() !== ""} fallback={folderList(here, prefix)}>
              <Show
                when={listed().length > 0}
                fallback={<EmptyLine>{m().assets.noMatch}</EmptyLine>}
              >
                <ul>
                  <For each={listed()}>
                    {(path) => <FileRow path={path} label={path.slice(prefix().length)} />}
                  </For>
                </ul>
              </Show>
            </Show>
          </Show>
        </div>
      </div>
      <div class="icicle-assets-details">
        <Show when={view.deleting.get()} keyed>
          {(deleting) => (
            <DeleteBanner
              deleting={deleting}
              confirm={() => confirmDelete(deleting).catch(report)}
              cancel={() => {
                view.deleting.set(undefined);
                focusRow(deleting);
              }}
            />
          )}
        </Show>
        <Show
          when={!view.showingBroken.get()}
          fallback={
            <BrokenRefs
              broken={browser.brokenRefs()}
              select={(file) => {
                view.showingBroken.set(false);
                if (!browser.paths().includes(file)) return;
                open(parentOf(file));
                browser.select(file).catch(report);
              }}
            />
          }
        >
          <Show
            when={browser.selected()}
            fallback={<EmptyLine>{m().assets.noSelection}</EmptyLine>}
          >
            {(path) => (
              <Details
                path={path()}
                browser={browser}
                report={report}
                rowMenu={rowMenu}
                materials={props.materials}
              />
            )}
          </Show>
        </Show>
      </div>
      <ContextMenu
        ui={props.ui}
        label={m().assets.actionsLabel}
        at={menu()}
        onClose={() => setMenu(undefined)}
      />
    </div>
  );
}

interface MaterialSessions {
  readonly edit: () => Session | undefined;
  readonly others: () => readonly Session[];
}

const brokenReasons = {
  missing_file: () => m().assets.brokenMissingFile,
  missing_asset: () => m().assets.brokenMissingAsset,
  unknown_kind: () => m().assets.brokenUnknownKind,
} satisfies Record<BrokenRef["reason"], () => string>;

/** The references to files or Assets that are not there; choosing one selects the file holding it. */
function BrokenRefs(props: {
  broken: readonly BrokenRef[];
  select: (file: string) => void;
}): JSX.Element {
  return (
    <Show
      when={props.broken.length > 0}
      fallback={<EmptyLine>{m().assets.noBrokenRefs}</EmptyLine>}
    >
      <ul data-broken-list aria-label={m().assets.brokenRefs({ count: props.broken.length })}>
        <For each={props.broken}>
          {(b) => (
            <li>
              <button type="button" onClick={() => props.select(b.file)}>
                <span translate="no">{`${b.file} → ${b.ref}`}</span>{" "}
                {`(${brokenReasons[b.reason]()})`}
              </button>
            </li>
          )}
        </For>
      </ul>
    </Show>
  );
}

function Details(props: {
  path: string;
  browser: AssetBrowser;
  report: Session["report"];
  materials?: MaterialSessions | undefined;
  /** What an Asset's row does with the keys that open its context menu, and with a context click. */
  rowMenu: (target: () => AssetTarget) => JSX.HTMLAttributes<HTMLButtonElement>;
}): JSX.Element {
  const material = () => {
    const claim = props.browser.claim(props.path);
    return claim !== undefined && "kind" in claim && claim.kind === "icicle.material";
  };
  const edit = () => (material() ? props.materials?.edit() : undefined);
  return (
    <>
      <h3 translate="no">{fileName(props.path)}</h3>
      <p translate="no">{props.path}</p>
      <Show when={edit()} keyed fallback={<Import {...props} />}>
        {(session) => (
          <Show when={props.path} keyed>
            {(path) => (
              <MaterialPanel
                path={path}
                sessions={{ edit: session, others: props.materials?.others ?? (() => []) }}
              />
            )}
          </Show>
        )}
      </Show>
    </>
  );
}

/** The selected source file's import: its Importer, Assets and Import Settings. */
function Import(props: {
  path: string;
  browser: AssetBrowser;
  report: Session["report"];
  /** What an Asset's row does with the keys that open its context menu, and with a context click. */
  rowMenu: (target: () => AssetTarget) => JSX.HTMLAttributes<HTMLButtonElement>;
}): JSX.Element {
  const { browser, report } = props;
  return (
    <>
      <Show when={browser.file()}>
        {(file) => (
          <>
            <Show when={file().error}>
              {(error) => (
                <Banner tone="error">
                  <span translate="no">{error()}</span>
                </Banner>
              )}
            </Show>
            <Show when={file().importer} fallback={<EmptyLine>{m().assets.unclaimed}</EmptyLine>}>
              {(importer) => (
                <dl>
                  <dt>{m().assets.importer}</dt>
                  <dd translate="no">{importer()}</dd>
                  <Show when={file().dependencies?.length}>
                    <dt>{m().assets.reads}</dt>
                    <dd translate="no">
                      <For each={file().dependencies}>{(path) => <p>{path}</p>}</For>
                    </dd>
                  </Show>
                  <Show when={file().warnings?.length}>
                    <dt>{m().assets.warnings}</dt>
                    <dd translate="no">
                      <For each={file().warnings}>{(warning) => <p>{warning}</p>}</For>
                    </dd>
                  </Show>
                </dl>
              )}
            </Show>
          </>
        )}
      </Show>
      <Show when={(browser.file()?.assets.length ?? 0) > 0}>
        <ul data-assets aria-label={m().assets.fileAssetsLabel}>
          <For each={browser.file()?.assets} keyed={({ kind, path }) => `${kind}:${path}`}>
            {(asset) => (
              <li data-asset={asset().path}>
                <button
                  type="button"
                  draggable="true"
                  translate="no"
                  title={asset().path}
                  {...props.rowMenu(() => ({
                    kind: "asset",
                    path: asset().path,
                    assetKind: asset().kind,
                  }))}
                  onDragStart={(event) => {
                    const { kind, path } = asset();
                    event.dataTransfer?.setData(assetPathType, path);
                    dragged.set({
                      kind: "asset",
                      path,
                      asset: Promise.resolve(droppedAsset(kind, path)),
                    });
                  }}
                  onDragEnd={() => dragged.set(undefined)}
                >
                  {asset().path.includes("#")
                    ? asset().path.slice(asset().path.indexOf("#"))
                    : asset().path}
                </button>
                <code translate="no">{asset().kind}</code>
                <span data-state translate="no">
                  {asset().state}
                </span>
              </li>
            )}
          </For>
        </ul>
      </Show>
      <Show
        when={browser
          .file()
          ?.assets.some((a) => a.kind === "icicle.material" && a.path.includes("#"))}
      >
        <EmptyLine>{m().assets.extractToEdit}</EmptyLine>
      </Show>
      {/* Made afresh for another Importer, whose settings take another form. */}
      <Show when={browser.file() && browser.importer()} keyed>
        {(importer) => {
          const staged = () => browser.pending().get(props.path);
          // Those in effect with the changes not applied yet, as last drawn: fields changed at once
          // each patch what they showed, so all their changes land.
          const settings = createMemo(
            () =>
              mergePatch(
                browser.file()?.settings ?? importer.defaults ?? {},
                staged() ?? {},
              ) as JsonObject,
          );
          /** The names after `#<kind>/` of the file's Assets of the kind, as `material/Skin` remaps by `Skin`. */
          const names = (kind: string) =>
            (browser.file()?.assets ?? []).flatMap(({ kind: k, path }) => {
              const sub = path.slice(path.indexOf("#") + 1);
              return k === kind && path.includes("#") ? [sub.slice(sub.indexOf("/") + 1)] : [];
            });
          return (
            <fieldset data-settings>
              <legend>{m().assets.importSettings}</legend>
              <Field
                path=""
                // Import Settings never refer to Entities.
                entities={noEntities}
                editor={fieldEditor(importer.settings)}
                value={settings()}
                names={names}
                // Only what changed, so the changes of different fields add up.
                commit={(v) => browser.stage(fieldPatch(settings(), v) as JsonObject)}
              />
              <footer>
                <Button disabled={!staged()} onClick={() => browser.revert()}>
                  {m().assets.revert}
                </Button>
                <Button
                  variant="primary"
                  disabled={!staged()}
                  onClick={() => browser.apply().catch(report)}
                >
                  {m().assets.apply}
                </Button>
              </footer>
            </fieldset>
          );
        }}
      </Show>
    </>
  );
}
