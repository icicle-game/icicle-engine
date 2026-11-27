import { IcicleError, type JsonValue, type Optional } from "@icicle-engine/core/protocol-client";
import { type AssetBrowser, type DeleteResult, type Folder, folderTree } from "./asset-browser.ts";
import { droppedAsset, fileAsset } from "./asset-drop.ts";
import { baseName, parentOf } from "./asset-path.ts";
import type { Dragged, DroppedAsset } from "./drag.ts";
import { m } from "./i18n/i18n.ts";
import type { SceneFile } from "./scene-file.ts";
import { state } from "./state.ts";

/** The open Scene view needed for delete protection and move follow-up. */
export type AssetScene = Pick<SceneFile, "path" | "unsaved" | "moved">;

/**
 * A row of the asset panel: a file, a folder, the open folder's empty space, or an Asset the
 * selected file imports to.
 */
export interface AssetTarget {
  readonly kind: "file" | "folder" | "background" | "asset";
  /** The file's, folder's or Asset's Asset Path; "" for the root. */
  readonly path: string;
  /** An `asset` row's Asset Kind. */
  readonly assetKind?: string;
}

/** A file or folder target that can be renamed, cut, moved or deleted. */
export type NamedAssetTarget = AssetTarget & { readonly kind: "file" | "folder" };

/** What a pending deletion removes and breaks, as its dry run listed it. */
export type PendingAssetDelete = NamedAssetTarget & DeleteResult;

/** Receives user-facing move notices such as Game code mentions of old paths. */
export type AssetNotify = (message: string) => void;

/** What a file or folder name may not hold: `#` would part it as a sub-Asset's. */
const forbiddenChars = '/ \\ : " #';

/** The names of the files and folders right in the folder `at` ("" for the root), of these paths. */
function namesIn(paths: Iterable<string>, at: string): Set<string> {
  const dir = at === "" ? "" : `${at}/`;
  const names = new Set<string>();
  for (const path of paths) {
    if (path.startsWith(dir)) names.add(path.slice(dir.length).split("/")[0] as string);
  }
  return names;
}

/** Why `name` cannot name a file or folder beside those named `taken`; undefined when it can. */
function nameProblem(
  name: string,
  taken: ReadonlySet<string>,
): Optional<"empty" | "invalid" | "taken"> {
  if (name === "") return "empty";
  // biome-ignore lint/suspicious/noControlCharactersInRegex: control characters are what it rejects
  if (name === "." || name === ".." || /[/\\:"#\u0000-\u001f\u007f]/.test(name)) return "invalid";
  return taken.has(name) ? "taken" : undefined;
}

const named = (t: Optional<AssetTarget>): Optional<NamedAssetTarget> =>
  t && (t.kind === "file" || t.kind === "folder") ? { kind: t.kind, path: t.path } : undefined;

/** Where moving `source` into folder `into` lands; undefined if it is a no-op or a folder cycle. */
function moveDestination(source: NamedAssetTarget, into: string): Optional<string> {
  if (parentOf(source.path) === into) return undefined;
  if (source.kind === "folder" && (into === source.path || into.startsWith(`${source.path}/`))) {
    return undefined;
  }
  const name = baseName(source.path);
  return into === "" ? name : `${into}/${name}`;
}

export interface AssetWorkspace {
  /** The folder tree of source files together with empty folders made in the workspace. */
  readonly tree: () => Folder;
  /** The open folder, "" for the root; falls back to "" once the open folder is gone. */
  readonly folder: () => string;
  readonly query: () => string;
  readonly display: () => "list" | "grid";
  readonly scroll: () => number;
  readonly showingBroken: () => boolean;
  /** The row commands act on: the one with focus or whose context menu is open. */
  readonly target: () => Optional<AssetTarget>;
  /** The file or folder currently being renamed inline. */
  readonly renaming: () => Optional<NamedAssetTarget>;
  /** The pending deletion awaiting user confirmation. */
  readonly deleting: () => Optional<PendingAssetDelete>;
  /** The file or folder cut, awaiting paste. */
  readonly cutTarget: () => Optional<NamedAssetTarget>;

  openFolder(path: string): void;
  setQuery(query: string): void;
  setDisplay(display: "list" | "grid"): void;
  setScroll(top: number): void;
  showBroken(show: boolean): void;
  toggleBroken(): void;
  setTarget(target: Optional<AssetTarget>): void;

  isCut(kind: AssetTarget["kind"], path: string): boolean;
  isRenaming(kind: AssetTarget["kind"], path: string): boolean;
  /** What the active target drops, or the selected file drops unless targeting another file. */
  selectedAsset(): Optional<DroppedAsset>;
  canRename(): boolean;
  canDuplicate(): boolean;
  canDelete(): boolean;
  /** Whether the current target is the open Scene file or a folder holding it. */
  holdsOpenScene(): boolean;
  canCut(): boolean;
  canPaste(): boolean;
  canExtract(): boolean;
  canReimport(): boolean;
  /** Whether dropping `item` into `folder` is a valid move. */
  canDrop(item: Optional<Dragged>, folder: string): boolean;

  /** Creates a new authored file in the active folder target, selects it and starts renaming. */
  createFile(stem: string, ext: string, json: JsonValue): Promise<string>;
  /** Creates an empty folder in the active folder target and starts renaming it. */
  createFolder(base: string): string;
  /** Starts inline rename on `target` (defaults to the current target) if it is a file or folder. */
  startRename(target?: Optional<AssetTarget>): void;
  /** Ends inline rename without moving. */
  cancelRename(): void;
  /**
   * Renames `target` to `typed`. Resolves to the localized refusal reason when rejected (keeping
   * rename open), or undefined on no-op or success (ending rename and updating target).
   */
  rename(target: NamedAssetTarget, typed: string, notify?: AssetNotify): Promise<Optional<string>>;
  /** Duplicates the targeted authored file beside it and selects the copy. */
  duplicate(): Promise<Optional<string>>;
  /** Marks the targeted file or folder as cut for a subsequent paste. */
  cut(): void;
  /** Moves the cut file or folder into the current target's folder; resolves to whether it moved. */
  paste(notify?: AssetNotify): Promise<boolean>;
  /** Moves a dragged file or folder into `folder`; resolves to whether it moved. */
  drop(item: Optional<Dragged>, folder: string, notify?: AssetNotify): Promise<boolean>;
  /**
   * Initiates deletion of the current target: empty folders are pruned immediately; files and
   * non-empty folders run a dry-run delete and enter pending confirmation.
   */
  requestDelete(): Promise<void>;
  /** Confirms and executes the pending deletion, pruning empty folders under it. */
  confirmDelete(): Promise<void>;
  /** Cancels the pending deletion confirmation. */
  cancelDelete(): void;
  /** Extracts the targeted sub-Asset beside its source file, selects it and starts renaming. */
  extract(): Promise<Optional<string>>;
  /** Reimports the targeted source file. */
  reimport(): Promise<void>;
}

/**
 * Behavioral workspace over an `AssetBrowser` and its open `SceneFile`: owns view navigation,
 * empty-folder tracking, target resolution, and validated create/rename/move/delete workflows.
 */
export function assetWorkspace(
  browser: AssetBrowser,
  scene?: Optional<AssetScene>,
): AssetWorkspace {
  const openFolder = state("");
  const query = state("");
  const display = state<"list" | "grid">("list");
  let scrollTop = 0;
  const folders = state<ReadonlySet<string>>(new Set());
  const target = state<Optional<AssetTarget>>(undefined);
  const renaming = state<Optional<NamedAssetTarget>>(undefined);
  const deleting = state<Optional<PendingAssetDelete>>(undefined);
  const cutTarget = state<Optional<NamedAssetTarget>>(undefined);
  const showingBroken = state(false);

  const hasFolder = (path: string): boolean => {
    if (path === "") return true;
    const under = `${path}/`;
    for (const f of folders.get()) {
      if (f === path || f.startsWith(under)) return true;
    }
    return browser.paths().some((p) => p.startsWith(under));
  };

  const folder = (): string => (hasFolder(openFolder.get()) ? openFolder.get() : "");

  const createIn = (): string => {
    const t = target.get();
    return t && (t.kind === "folder" || t.kind === "background") ? t.path : folder();
  };

  const pruneFolders = (path: string) => {
    const under = `${path}/`;
    folders.set(new Set([...folders.get()].filter((f) => f !== path && !f.startsWith(under))));
    const c = cutTarget.get();
    if (c && (c.path === path || c.path.startsWith(under))) cutTarget.set(undefined);
  };

  const holdsOpenSceneFor = (t: Optional<AssetTarget>): boolean => {
    const item = named(t);
    const open = scene?.path();
    return (
      item !== undefined &&
      open !== undefined &&
      (open === item.path || open.startsWith(`${item.path}/`))
    );
  };

  const pasteDestination = (): Optional<string> => {
    const cut = cutTarget.get();
    const t = target.get();
    if (!cut || !t || t.kind === "asset") return undefined;
    const into = t.kind === "file" ? parentOf(t.path) : t.path;
    return moveDestination(cut, into);
  };

  const draggedSource = (item: Optional<Dragged>): Optional<NamedAssetTarget> => {
    if (!item || item.kind === "entities") return undefined;
    // A sub-Asset is not a file of its own.
    if (item.kind === "asset" && item.path.includes("#")) return undefined;
    return { kind: item.kind === "folder" ? "folder" : "file", path: item.path };
  };

  const move = async (item: NamedAssetTarget, to: string, notify?: AssetNotify): Promise<void> => {
    const under = `${item.path}/`;
    const follow = (path: string) =>
      path === item.path ? to : path.startsWith(under) ? to + path.slice(item.path.length) : path;
    // A folder holding no file yet exists in the workspace alone.
    if (item.kind === "file" || browser.paths().some((p) => p.startsWith(under))) {
      const wasUnsaved = scene?.unsaved() ?? false;
      const { moved, mentions } = await browser.move(item.path, to);
      await scene?.moved(moved, wasUnsaved);
      if (mentions.length > 0 && notify) {
        const lines = mentions
          .slice(0, 3)
          .map((l) => `${l.file}:${l.line}`)
          .join(", ");
        notify(m().assets.movedMentions({ count: mentions.length, lines }));
      }
    }
    folders.set(new Set([...folders.get()].map(follow)));
    openFolder.set(follow(openFolder.get()));
    const c = cutTarget.get();
    if (c) {
      const nextCut = follow(c.path);
      if (nextCut !== c.path) cutTarget.set({ ...c, path: nextCut });
    }
  };

  return {
    tree: () => folderTree(browser.paths(), folders.get()),
    folder,
    query: query.get,
    display: display.get,
    scroll: () => scrollTop,
    showingBroken: showingBroken.get,
    target: target.get,
    renaming: renaming.get,
    deleting: deleting.get,
    cutTarget: cutTarget.get,

    openFolder: (path) => openFolder.set(path),
    setQuery: (q) => query.set(q),
    setDisplay: (mode) => display.set(mode),
    setScroll: (top) => {
      scrollTop = top;
    },
    showBroken: (show) => showingBroken.set(show),
    toggleBroken: () => showingBroken.set(!showingBroken.get()),
    setTarget: (t) => target.set(t),

    isCut: (kind, path) => {
      const c = cutTarget.get();
      return c?.kind === kind && c.path === path;
    },
    isRenaming: (kind, path) => {
      const r = renaming.get();
      return r?.kind === kind && r.path === path;
    },
    selectedAsset() {
      const t = target.get();
      if (t?.kind === "asset") return droppedAsset(t.assetKind as string, t.path);
      const file = browser.file();
      if (t?.kind === "file" && file?.path !== t.path) return undefined;
      return file && fileAsset(file);
    },
    canRename: () => named(target.get()) !== undefined,
    canDuplicate: () => {
      const t = target.get();
      const claim = t?.kind === "file" ? browser.claim(t.path) : undefined;
      return claim !== undefined && "kind" in claim;
    },
    canDelete: () => {
      const t = named(target.get());
      return t !== undefined && !holdsOpenSceneFor(t);
    },
    holdsOpenScene: () => holdsOpenSceneFor(target.get()),
    canCut: () => named(target.get()) !== undefined,
    canPaste: () => pasteDestination() !== undefined,
    canExtract: () => {
      const t = target.get();
      return t?.kind === "asset" && browser.canExtract(t.assetKind as string);
    },
    canReimport: () => {
      const t = target.get();
      const claim = t?.kind === "file" ? browser.claim(t.path) : undefined;
      return claim !== undefined && "importer" in claim;
    },
    canDrop: (item, destFolder) => {
      const source = draggedSource(item);
      return source !== undefined && moveDestination(source, destFolder) !== undefined;
    },

    async createFile(stem, ext, json) {
      const path = await browser.create(createIn(), stem, ext, json);
      await browser.select(path);
      renaming.set({ kind: "file", path });
      return path;
    },
    createFolder(base) {
      const at = createIn();
      const taken = namesIn([...browser.paths(), ...folders.get()], at);
      let name = base;
      for (let n = 2; taken.has(name); n++) name = `${base} ${n}`;
      const path = at === "" ? name : `${at}/${name}`;
      folders.set(new Set(folders.get()).add(path));
      renaming.set({ kind: "folder", path });
      return path;
    },
    startRename(t = target.get()) {
      renaming.set(named(t));
    },
    cancelRename() {
      renaming.set(undefined);
    },
    async rename(item, typed, notify) {
      const name = typed.trim();
      const at = parentOf(item.path);
      if (name === baseName(item.path)) {
        renaming.set(undefined);
        target.set(item);
        return undefined;
      }
      const problem = nameProblem(name, namesIn([...browser.paths(), ...folders.get()], at));
      if (problem === "empty") return m().assets.nameEmpty;
      if (problem === "invalid") return m().assets.nameInvalid({ chars: forbiddenChars });
      if (problem === "taken") return m().assets.nameTaken;
      const to = at === "" ? name : `${at}/${name}`;
      try {
        await move(item, to, notify);
      } catch (error) {
        if (error instanceof IcicleError) return error.message;
        throw error;
      }
      renaming.set(undefined);
      target.set({ kind: item.kind, path: to });
      return undefined;
    },
    async duplicate() {
      const t = target.get();
      const claim = t?.kind === "file" ? browser.claim(t.path) : undefined;
      if (t?.kind !== "file" || claim === undefined || !("kind" in claim)) return undefined;
      const path = await browser.duplicate(t.path);
      await browser.select(path);
      return path;
    },
    cut() {
      cutTarget.set(named(target.get()));
    },
    async paste(notify) {
      const item = cutTarget.get();
      const to = pasteDestination();
      if (!item || to === undefined) return false;
      cutTarget.set(undefined);
      await move(item, to, notify);
      return true;
    },
    async drop(item, destFolder, notify) {
      const source = draggedSource(item);
      const to = source && moveDestination(source, destFolder);
      if (!source || to === undefined) return false;
      await move(source, to, notify);
      return true;
    },
    async requestDelete() {
      const t = named(target.get());
      if (!t || holdsOpenSceneFor(t)) return;
      const under = `${t.path}/`;
      if (t.kind === "folder" && !browser.paths().some((p) => p.startsWith(under))) {
        pruneFolders(t.path);
        return;
      }
      deleting.set({ ...t, ...(await browser.remove(t.path, true)) });
    },
    async confirmDelete() {
      const pending = deleting.get();
      if (!pending) return;
      deleting.set(undefined);
      await browser.remove(pending.path);
      pruneFolders(pending.path);
    },
    cancelDelete() {
      deleting.set(undefined);
    },
    async extract() {
      const t = target.get();
      if (t?.kind !== "asset" || !browser.canExtract(t.assetKind as string)) return undefined;
      const path = await browser.extract(t.assetKind as string, t.path);
      await browser.select(path);
      renaming.set({ kind: "file", path });
      return path;
    },
    async reimport() {
      const t = target.get();
      const claim = t?.kind === "file" ? browser.claim(t.path) : undefined;
      if (t?.kind !== "file" || claim === undefined || !("importer" in claim)) return;
      await browser.reimport(t.path);
    },
  };
}

const workspaces = new WeakMap<AssetBrowser, AssetWorkspace>();

/**
 * The workspace kept with `session.assets`, outliving panel remounts and App rebuilds.
 */
export function assetWorkspaceOf(session: {
  readonly assets: AssetBrowser;
  readonly scene?: Optional<AssetScene>;
}): AssetWorkspace {
  let ws = workspaces.get(session.assets);
  if (ws === undefined) {
    ws = assetWorkspace(session.assets, session.scene);
    workspaces.set(session.assets, ws);
  }
  return ws;
}
