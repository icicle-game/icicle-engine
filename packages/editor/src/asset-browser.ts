import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  importSettingsSuffix,
  type JsonObject,
  type JsonValue,
} from "@icicle-engine/core/protocol-client";
import { morePatch } from "./field-editor.ts";
import { keptWith, type State, state } from "./state.ts";

export type AssetFile = InspectionMethods["asset.file"]["result"];
export type MoveResult = InspectionMethods["asset.move"]["result"];
export type DeleteResult = InspectionMethods["asset.delete"]["result"];
export type BrokenRef = InspectionMethods["asset.broken_refs"]["result"]["broken"][number];
export type AssetChange = InspectionMethods["asset.changes"]["result"]["events"][number];
export type ImporterInfo = InspectionMethods["asset.importers"]["result"]["importers"][number];
/** What claims a file: the Asset Kind of an authored file, or the Importer of a source file. */
export type FileClaim = { readonly kind: string } | { readonly importer: ImporterInfo };
type ThumbnailPending = { waitingFor: readonly Pick<AssetChange, "ref" | "generation">[] };

/** The drag data type of an Asset Path dragged out of the asset browser. */
export const assetPathType = "application/x-icicle-asset-path";

/** A folder of source files: its folders by name, and the Asset Paths of its files. */
export interface Folder {
  readonly folders: Map<string, Folder>;
  readonly files: string[];
}

/** The files' folders and files, with the paths of `folders` as folders of their own, empty or not. */
export function folderTree(paths: readonly string[], folders: Iterable<string> = []): Folder {
  const root: Folder = { folders: new Map(), files: [] };
  const add = (path: string, file: boolean) => {
    let folder = root;
    const names = path.split("/");
    for (const name of file ? names.slice(0, -1) : names) {
      const sub = folder.folders.get(name) ?? { folders: new Map(), files: [] };
      folder.folders.set(name, sub);
      folder = sub;
    }
    if (file) folder.files.push(path);
  };
  for (const path of folders) add(path, false);
  for (const path of paths) add(path, true);
  return root;
}

/** The names of the files and folders right in the folder `at` ("" for the root), of these paths. */
export function namesIn(paths: Iterable<string>, at: string): Set<string> {
  const dir = at === "" ? "" : `${at}/`;
  const names = new Set<string>();
  for (const path of paths) {
    if (path.startsWith(dir)) names.add(path.slice(dir.length).split("/")[0] as string);
  }
  return names;
}

/** What a file or folder name may not hold: `#` would part it as a sub-Asset's. */
export const forbiddenChars = '/ \\ : " #';

/** Why `name` cannot name a file or folder beside those named `taken`; undefined when it can. */
export function nameProblem(
  name: string,
  taken: ReadonlySet<string>,
): "empty" | "invalid" | "taken" | undefined {
  if (name === "") return "empty";
  // biome-ignore lint/suspicious/noControlCharactersInRegex: control characters are what it rejects
  if (name === "." || name === ".." || /[/\\:"#\u0000-\u001f\u007f]/.test(name)) return "invalid";
  return taken.has(name) ? "taken" : undefined;
}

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

/** How the asset panel shows the files, and what its commands act on. */
export interface AssetView {
  /** The folder open, "" for the root. */
  readonly folder: State<string>;
  readonly query: State<string>;
  readonly display: State<"list" | "grid">;
  scroll: number;
  /** Folders made in the panel that hold no file yet; they last as long as the browser. */
  readonly folders: State<ReadonlySet<string>>;
  /** The row the panel's commands act on: the one with the focus, or whose context menu is open. */
  readonly target: State<AssetTarget | undefined>;
  /** The file or folder whose name is being edited. */
  readonly renaming: State<AssetTarget | undefined>;
  /** What a deletion waiting for the user to confirm it deletes, as its dry run listed it. */
  readonly deleting: State<(AssetTarget & DeleteResult) | undefined>;
  /** The file or folder cut, which a paste moves. */
  readonly cut: State<AssetTarget | undefined>;
  /** Whether the details list the broken references, in place of the selected file. */
  readonly showingBroken: State<boolean>;
}

// Kept with the browser, so the panel made again after the App's rebuild, or reopened, shows the
// files as it left them.
export const assetView: (browser: AssetBrowser) => AssetView = keptWith<AssetBrowser, AssetView>(
  () => ({
    folder: state(""),
    query: state(""),
    display: state("list"),
    scroll: 0,
    folders: state<ReadonlySet<string>>(new Set()),
    target: state<AssetTarget | undefined>(undefined),
    renaming: state<AssetTarget | undefined>(undefined),
    deleting: state<(AssetTarget & DeleteResult) | undefined>(undefined),
    cut: state<AssetTarget | undefined>(undefined),
    showingBroken: state(false),
  }),
);

export interface AssetBrowser {
  /** The Asset Paths of the source files, sorted; Import Settings files are left out. */
  readonly paths: () => readonly string[];
  /** The selected source file. */
  readonly selected: () => string | undefined;
  /** The Importer that claims the selected file, if one does. */
  readonly importer: () => ImporterInfo | undefined;
  /** The selected file's import: its Import Settings, and its Assets with their states. */
  readonly file: () => AssetFile | undefined;
  /** Each file's Import Settings changes not applied yet, as one JSON Merge Patch of those in effect. */
  readonly pending: () => ReadonlyMap<string, JsonObject>;
  /** Each file's Thumbnail as a PNG data URL: that of its first Asset with one, as render.thumbnail draws it. */
  readonly thumbnails: () => ReadonlyMap<string, string>;
  /** The references to files or Assets that are not there, as asset.broken_refs lists them. */
  readonly brokenRefs: () => readonly BrokenRef[];
  /** What claims the file, by its longest claimed ending, as of the last load. */
  claim(path: string): FileClaim | undefined;
  /** Whether an Asset of the Asset Kind can be written as a file of its own, as of the last load. */
  canExtract(kind: string): boolean;
  /** Lists the files, the Asset Kinds and the Importers again, and draws again the Thumbnails of the files in view. */
  load(): Promise<void>;
  /**
   * Hears that files were added, changed or removed, as asset.file_changes reads them: lists the
   * files again, and reads the selected file's import again if it or its Import Settings changed.
   */
  filesChanged(paths: readonly string[]): Promise<void>;
  /**
   * Hears that the file's row came into view, or left it; resolves once the browser acted on it. A
   * file in view shows its Thumbnail, requesting its Asset first. A file leaving view releases the
   * Asset the browser requested for it, unless something refers to it.
   */
  view(path: string, inView: boolean): Promise<void>;
  select(path: string | undefined): Promise<void>;
  /**
   * Changes the selected file's Import Settings by a JSON Merge Patch, as asset.configure takes it,
   * and waits until the imports again of the Assets of it the App has requested take effect. A
   * browser with an App that writes files writes through that App, and does not wait.
   */
  configure(patch: JsonObject): Promise<void>;
  /** Adds a JSON Merge Patch to the selected file's changes not applied yet. */
  stage(patch: JsonObject): void;
  /** Changes the selected file's Import Settings by its changes not applied yet, as configure does. */
  apply(): Promise<void>;
  /** Drops the selected file's changes not applied yet. */
  revert(): void;
  /** Hears the loads that took effect, as asset.changes reads them, and draws again the Thumbnails they change. */
  changed(events: readonly AssetChange[]): void;
  /**
   * Writes a new file of `json` in the folder ("" for the root) named `<stem><ext>`, or else
   * `<stem> <n><ext>` with the first number from 2 no listed file has; lists the files again and
   * resolves to its path.
   */
  create(folder: string, stem: string, ext: string, json: JsonValue): Promise<string>;
  /** Writes a copy of an authored file beside it, as `<stem> 2<ext>` or the next number free. */
  duplicate(path: string): Promise<string>;
  /** Moves a file or a folder as asset.move does, lists the files again, and keeps the selected file selected. */
  move(from: string, to: string): Promise<MoveResult>;
  /** Deletes a file or a folder as asset.delete does; unless tried with `dryRun`, lists the files again. */
  remove(path: string, dryRun?: boolean): Promise<DeleteResult>;
  /**
   * Writes an imported Asset as a file of its own beside its source file, as asset.extract does:
   * named after the Asset, or after the source file when the Asset has no name of its own, numbered
   * as `create` numbers; lists the files again and resolves to its path.
   */
  extract(kind: string, path: string): Promise<string>;
  /** Imports again the Assets of the file the App requested, and waits until those imports take effect. */
  reimport(path: string): Promise<void>;
  /** Makes no more calls; resolves once the calls the browser made are answered. */
  close(): Promise<void>;
}

/**
 * The Project's source files and their imports, as the App `inspected` sees them; `writer` gives
 * the App that writes them, such as the Edit App while `inspected` is the Play App.
 */
export function assetBrowser(
  inspected: InspectionClient,
  writer?: () => InspectionClient | undefined,
): AssetBrowser {
  let closed = false;
  /** The calls made and not answered yet. */
  const calls = new Set<Promise<unknown>>();
  const client: InspectionClient = {
    call(method, params) {
      if (closed) return Promise.reject(new Error("The asset browser is closed."));
      const answer = inspected.call(method, params);
      calls.add(answer);
      answer.then(
        () => calls.delete(answer),
        () => calls.delete(answer),
      );
      return answer;
    },
  };
  const paths = state<readonly string[]>([]);
  const selected = state<string | undefined>(undefined);
  const importer = state<ImporterInfo | undefined>(undefined);
  const file = state<AssetFile | undefined>(undefined);
  const thumbnails = state<ReadonlyMap<string, string>>(new Map());
  const pending = state<ReadonlyMap<string, JsonObject>>(new Map());
  let importers: readonly ImporterInfo[] = [];
  let kinds: InspectionMethods["asset.kinds"]["result"]["kinds"] = [];
  const claim = (path: string): FileClaim | undefined => {
    let found: { length: number; claim: FileClaim } | undefined;
    const consider = (extensions: readonly string[], claim: FileClaim) => {
      for (const e of extensions) {
        if (path.endsWith(e) && e.length > (found?.length ?? 0))
          found = { length: e.length, claim };
      }
    };
    for (const k of kinds) consider(k.extensions, { kind: k.id });
    for (const i of importers) consider(i.extensions, { importer: i });
    return found?.claim;
  };
  /** The file each shown Thumbnail's Asset reference belongs to. */
  const shown = new Map<string, string>();
  /** The files whose rows are in view. */
  const visible = new Set<string>();
  /** The Asset each file's Thumbnail requested that no client had requested before. */
  const owned = new Map<string, string>();
  /** Each file's last drawing or release, each after the one before. */
  const work = new Map<string, Promise<void>>();
  /** Runs `act` for the file after its earlier work, if the file is still in view, or out of it. */
  const later = (path: string, inView: boolean, act: () => Promise<void>): Promise<void> => {
    const after = (work.get(path) ?? Promise.resolve())
      .then(() => (visible.has(path) === inView ? act() : undefined))
      // A file whose Thumbnail cannot be drawn shows none.
      .catch(() => undefined);
    work.set(path, after);
    return after;
  };

  /** The latest generation of each Asset reference that took effect. */
  const applied = new Map<string, number>();
  const waiting = new Set<() => void>();
  /** The Instance Id of the App the generations are of, as app.info gave it at the last load. */
  let instance: string | undefined;
  /** How many times the App was rebuilt under the browser. */
  let builds = 0;
  /**
   * Resolves once the request of `generation` for `ref`, or a later one, took effect, or once the
   * App was rebuilt: the request went with the old App.
   */
  const applies = (ref: string, generation: number) =>
    new Promise<void>((resolve) => {
      const build = builds;
      const check = () => {
        if (build === builds && (applied.get(ref) ?? 0) < generation) return;
        waiting.delete(check);
        resolve();
      };
      waiting.add(check);
      check();
    });

  /** Reads the selected file's import, unless another file was selected meanwhile. */
  async function read(path: string): Promise<void> {
    const read = await client.call("asset.file", { path });
    if (selected.get() !== path) return;
    file.set(read);
    importer.set(importers.find((i) => `${i.id}@${i.version}` === read.importer));
  }

  const list = (all: readonly string[]) =>
    paths.set(all.filter((p) => !p.endsWith(importSettingsSuffix)));
  const settingsFile = (path: string) => `${path}${importSettingsSuffix}`;
  const brokenRefs = state<readonly BrokenRef[]>([]);
  const checkRefs = async () => brokenRefs.set((await client.call("asset.broken_refs", {})).broken);
  /** The check of references waiting for file changes to stop coming. */
  let checkLater: ReturnType<typeof setTimeout> | undefined;
  const relist = async () => {
    list((await client.call("asset.list", {})).paths);
    await checkRefs();
  };

  /**
   * Writes a new file with `write` in the folder ("" for the root) named `<stem><ext>`, or else
   * `<stem> <n><ext>` with the first number from `first` no listed file has; lists the files again
   * and resolves to its path.
   */
  async function writeNew(
    folder: string,
    stem: string,
    ext: string,
    write: (path: string) => Promise<unknown>,
    first = 1,
  ): Promise<string> {
    const dir = folder === "" ? "" : `${folder}/`;
    const free = (from: number) => {
      const taken = new Set(paths.get());
      for (let n = from; ; n++) {
        const path = `${dir}${n === 1 ? stem : `${stem} ${n}`}${ext}`;
        if (!taken.has(path)) return { path, n };
      }
    };
    let { path, n } = free(first);
    try {
      await write(path);
    } catch (error) {
      // A file written since the last listing has the name: one more try, with the next number.
      if (!(error instanceof IcicleError) || error.kind !== "icicle.invalid_params") throw error;
      ({ path } = free(n + 1));
      await write(path);
    }
    await relist();
    return path;
  }
  const create = (folder: string, stem: string, ext: string, json: JsonValue, first = 1) =>
    writeNew(
      folder,
      stem,
      ext,
      (path) => client.call("asset.write", { path, json, create: true }),
      first,
    );

  const show = (path: string, url: string | undefined) => {
    const next = new Map(thumbnails.get());
    if (url === undefined) next.delete(path);
    else next.set(path, url);
    thumbnails.set(next);
  };

  /** The Asset Kinds a Thumbnailer draws, as the Registry Report lists them. */
  let drawable: ReadonlySet<string> = new Set();

  /** The last change of Import Settings with its imports, or Thumbnail drawing; each after the one before. */
  let queue: Promise<unknown> = Promise.resolve();
  const queued = <T>(work: () => Promise<T>): Promise<T> => {
    const mine = queue.catch(() => undefined).then(work);
    queue = mine;
    return mine;
  };

  /** A file whose Thumbnail depends on requests that have yet to take effect. */
  const pendingDraws = new Map<string, { ref: string } & ThumbnailPending>();

  function retryDraws(): void {
    for (const [path, { ref, waitingFor }] of pendingDraws) {
      if (waitingFor.some(({ ref, generation }) => (applied.get(ref) ?? 0) < generation)) continue;
      pendingDraws.delete(path);
      redraw(path, ref, false);
    }
  }

  /** Draws the ready Asset, requesting it first for a new attempt. */
  async function draw(path: string, ref: string, request = true): Promise<string | undefined> {
    const build = builds;
    const { generation } = request ? await client.call("asset.load", { ref }) : { generation: 0 };
    try {
      return await queued(async () => {
        if (build !== builds || !visible.has(path)) return undefined;
        // Queued, so no reload of the browser's own falls between the check of readiness and the draw.
        let info = await client.call("asset.info", { ref });
        if (request && info.pending) {
          await applies(ref, generation);
          if (build !== builds || !visible.has(path)) return undefined;
          info = await client.call("asset.info", { ref });
        }
        if (info.state !== "ready" || info.pending) return undefined;
        pendingDraws.delete(path);
        const { preview } = (await client.call("render.thumbnail", {
          ref,
          size: 64,
          inline: "preview",
          file: false,
        })) as { preview: { base64: string } };
        return `data:image/png;base64,${preview.base64}`;
      });
    } catch (error) {
      if (!(error instanceof IcicleError) || error.kind !== "icicle.thumbnail_pending") throw error;
      if (build !== builds || !visible.has(path)) return undefined;
      const { waitingFor } = error.details as ThumbnailPending;
      pendingDraws.set(path, { ref, waitingFor });
      retryDraws();
      return undefined;
    }
  }

  /** The files with a drawing queued that has yet to start: one is enough for any number of changes. */
  const queuedDraws = new Set<string>();
  function redraw(path: string, ref: string, request = true): void {
    if (queuedDraws.has(path)) return;
    queuedDraws.add(path);
    void later(path, true, () => {
      queuedDraws.delete(path);
      return draw(path, ref, request).then(
        (url) => show(path, url),
        () => show(path, undefined),
      );
    });
  }

  /** Draws again the files in view whose Assets loaded `ref`, directly or through other Assets. */
  async function redrawReferrers(ref: string, seen = new Set([ref])): Promise<void> {
    const { referrers } = await client.call("asset.referrers", { ref });
    for (const referrer of referrers) {
      if (!("asset" in referrer) || seen.has(referrer.asset)) continue;
      seen.add(referrer.asset);
      const path = shown.get(referrer.asset);
      if (path !== undefined && visible.has(path)) redraw(path, referrer.asset, false);
      await redrawReferrers(referrer.asset, seen);
    }
  }

  /**
   * Shows the Thumbnail of an authored file's own Asset, or of a source file's first Asset of a
   * kind a Thumbnailer draws.
   */
  async function drawFile(path: string): Promise<void> {
    const claimed = claim(path);
    const kinds = !claimed ? [] : "kind" in claimed ? [claimed.kind] : claimed.importer.produces;
    if (!kinds.some((kind) => drawable.has(kind))) return;
    // Lists an authored file's own Asset too, with whether a client requested it.
    const { assets } = await client.call("asset.file", { path });
    const first = assets.find((a) => drawable.has(a.kind));
    if (!first) return;
    const ref = `${first.kind}:${first.path}`;
    shown.set(ref, path);
    if (first.state === undefined || first.state === "released") owned.set(path, ref);
    show(path, await draw(path, ref));
  }

  /**
   * Releases the Asset the browser requested for the file, with what only it loaded, unless
   * something refers to it.
   */
  async function leave(path: string): Promise<void> {
    const ref = owned.get(path);
    if (ref === undefined) return;
    await queued(async () => {
      if ((await client.call("asset.referrers", { ref })).referrers.length > 0) return;
      owned.delete(path);
      const { released = [] } = await client.call("asset.release", { ref, cascade: true });
      // A load before a release takes effect undoes it, so files in view keep their Assets.
      for (const dependency of released.slice(1)) {
        const file = shown.get(dependency);
        if (file !== undefined && visible.has(file)) {
          await client.call("asset.load", { ref: dependency });
        }
      }
    });
  }

  /** Changes the file's Import Settings, after the changes before; see AssetBrowser.configure. */
  function configure(path: string, patch: JsonObject): Promise<void> {
    // One change at a time, so each reads the import of the one before.
    return queued(async () => {
      const other = writer?.();
      if (other) await other.call("asset.configure", { path, patch });
      else {
        const { reloaded } = await client.call("asset.configure", { path, patch });
        await Promise.all(reloaded.map(({ ref, generation }) => applies(ref, generation)));
      }
      await read(path);
    });
  }

  /** Forgets the file's changes not applied yet. */
  function drop(path: string): void {
    if (!pending.get().has(path)) return;
    const next = new Map(pending.get());
    next.delete(path);
    pending.set(next);
  }

  return {
    paths: paths.get,
    selected: selected.get,
    importer: importer.get,
    file: file.get,
    pending: pending.get,
    thumbnails: thumbnails.get,
    brokenRefs: brokenRefs.get,
    claim,
    canExtract: (kind) => (kinds.find((k) => k.id === kind)?.extensions.length ?? 0) > 0,
    async load() {
      const [listed, claimants, authored, registry, info, refs] = await Promise.all([
        client.call("asset.list", {}),
        client.call("asset.importers", {}),
        client.call("asset.kinds", {}),
        client.call("registry.report", {}),
        client.call("app.info", {}),
        client.call("asset.broken_refs", {}),
      ]);
      if (instance !== undefined && info.instance !== instance) {
        // A rebuilt App counts its requests' generations anew.
        builds++;
        applied.clear();
        owned.clear();
        pendingDraws.clear();
        for (const check of [...waiting]) check();
      }
      instance = info.instance;
      importers = claimants.importers;
      kinds = authored.kinds;
      drawable = new Set(
        registry.entries
          .filter((e) => e.kind === "icicle.thumbnailer" && e.enabled)
          .map((e) => e.id),
      );
      list(listed.paths);
      for (const path of visible) void later(path, true, () => drawFile(path));
      brokenRefs.set(refs.broken);
    },
    async filesChanged(changed) {
      list((await client.call("asset.list", {})).paths);
      clearTimeout(checkLater);
      checkLater = setTimeout(() => void checkRefs().catch(() => undefined), 300);
      const path = selected.get();
      if (path !== undefined && changed.some((p) => p === path || p === settingsFile(path))) {
        await read(path);
      }
    },
    view(path, inView) {
      if (visible.has(path) === inView) return work.get(path) ?? Promise.resolve();
      if (inView) visible.add(path);
      else {
        visible.delete(path);
        pendingDraws.delete(path);
        // A drawing queued for a file out of view never starts.
        queuedDraws.delete(path);
      }
      return later(path, inView, () => (inView ? drawFile(path) : leave(path)));
    },
    async select(path) {
      selected.set(path);
      importer.set(undefined);
      file.set(undefined);
      if (path !== undefined) await read(path);
    },
    async configure(patch) {
      const path = selected.get();
      if (path !== undefined && importer.get() !== undefined) await configure(path, patch);
    },
    stage(patch) {
      const path = selected.get();
      if (path === undefined || Object.keys(patch).length === 0) return;
      const before = pending.get().get(path);
      pending.set(new Map(pending.get()).set(path, before ? morePatch(before, patch) : patch));
    },
    async apply() {
      const path = selected.get();
      const patch = path === undefined ? undefined : pending.get().get(path);
      if (path === undefined || !patch) return;
      await configure(path, patch);
      // Changes staged meanwhile stay, to apply next.
      if (pending.get().get(path) === patch) drop(path);
    },
    revert() {
      const path = selected.get();
      if (path !== undefined) drop(path);
    },
    changed(all) {
      // A rename changes no data; the reload asset.move queues with it follows.
      type Took = AssetChange & { event: Exclude<AssetChange["event"], "renamed"> };
      const events = all.filter((e): e is Took => e.event !== "renamed");
      for (const e of events) applied.set(e.ref, Math.max(applied.get(e.ref) ?? 0, e.generation));
      for (const check of [...waiting]) check();
      retryDraws();
      for (const { ref, event } of events) {
        const ready = event === "loaded" || event === "reloaded";
        // A Thumbnail draws the Assets its Asset loaded, so it changes as they load or reload.
        if (ready) redrawReferrers(ref).catch(() => undefined);
        const path = shown.get(ref);
        if (path === undefined) continue;
        // A released or failed Asset shows none; drawing it would request it again.
        if (ready) redraw(path, ref);
        else {
          pendingDraws.delete(path);
          show(path, undefined);
        }
      }
      const selectedFile = file.get();
      if (!selectedFile) return;
      const states = new Map(
        events.map((e) => [
          e.ref,
          e.event === "loaded" || e.event === "reloaded" ? ("ready" as const) : e.event,
        ]),
      );
      if (!selectedFile.assets.some((a) => states.has(`${a.kind}:${a.path}`))) return;
      file.set({
        ...selectedFile,
        assets: selectedFile.assets.map((a) => {
          const state = states.get(`${a.kind}:${a.path}`);
          return state === undefined ? a : { ...a, state };
        }),
      });
    },
    create,
    async duplicate(path) {
      const { json } = await client.call("asset.read", { path });
      const slash = path.lastIndexOf("/");
      const dot = path.lastIndexOf(".");
      const [stem, ext] = dot > slash ? [path.slice(0, dot), path.slice(dot)] : [path, ""];
      return create(path.slice(0, Math.max(slash, 0)), stem.slice(slash + 1), ext, json, 2);
    },
    async move(from, to) {
      const result = await client.call("asset.move", { from, to });
      await relist();
      const at = selected.get();
      const moved = result.moved.find((m) => m.from === at);
      if (moved) await this.select(moved.to);
      return result;
    },
    async remove(path, dryRun = false) {
      const result = await client.call("asset.delete", { path, ...(dryRun && { dryRun }) });
      if (dryRun) return result;
      await relist();
      if (result.deleted.includes(selected.get() as string)) await this.select(undefined);
      return result;
    },
    async extract(kind, path) {
      const hash = path.indexOf("#");
      const [file, name] = [path.slice(0, hash), path.slice(hash + 1)];
      const slash = file.lastIndexOf("/");
      const base = file.slice(slash + 1);
      const stem = name.includes("/")
        ? name.slice(name.lastIndexOf("/") + 1)
        : base.slice(0, base.lastIndexOf(".") > 0 ? base.lastIndexOf(".") : base.length);
      const ext = kinds.find((k) => k.id === kind)?.extensions[0] ?? "";
      const ref = `${kind}:${path}`;
      return writeNew(file.slice(0, Math.max(slash, 0)), stem, ext, (to) =>
        client.call("asset.extract", { ref, to }),
      );
    },
    async reimport(path) {
      const { assets } = await client.call("asset.file", { path });
      const requested = assets.filter((a) => a.state !== undefined && a.state !== "released");
      await Promise.all(
        requested.map(async (a) => {
          const ref = `${a.kind}:${a.path}`;
          const { generation } = await client.call("asset.reload", { ref });
          await applies(ref, generation);
        }),
      );
      if (selected.get() === path) await read(path);
    },
    async close() {
      closed = true;
      clearTimeout(checkLater);
      await Promise.allSettled(calls);
    },
  };
}
