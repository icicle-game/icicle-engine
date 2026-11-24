import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  importSettingsSuffix,
  type JsonObject,
} from "@icicle-engine/core/protocol-client";
import { morePatch } from "./field-editor.ts";
import { state } from "./state.ts";

export type AssetFile = InspectionMethods["asset.file"]["result"];
export type AssetChange = InspectionMethods["asset.changes"]["result"]["events"][number];
export type ImporterInfo = InspectionMethods["asset.importers"]["result"]["importers"][number];
type ThumbnailPending = { waitingFor: readonly Pick<AssetChange, "ref" | "generation">[] };

/** The drag data type of an Asset Path dragged out of the asset browser. */
export const assetPathType = "application/x-icicle-asset-path";

/** A folder of source files: its folders by name, and the Asset Paths of its files. */
export interface Folder {
  readonly folders: Map<string, Folder>;
  readonly files: string[];
}

export function folderTree(paths: readonly string[]): Folder {
  const root: Folder = { folders: new Map(), files: [] };
  for (const path of paths) {
    let folder = root;
    for (const name of path.split("/").slice(0, -1)) {
      const sub = folder.folders.get(name) ?? { folders: new Map(), files: [] };
      folder.folders.set(name, sub);
      folder = sub;
    }
    folder.files.push(path);
  }
  return root;
}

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
  /** Lists the files and the Importers again, and draws again the Thumbnails of the files in view. */
  load(): Promise<void>;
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

  function redraw(path: string, ref: string, request = true): void {
    void later(path, true, () =>
      draw(path, ref, request).then(
        (url) => show(path, url),
        () => show(path, undefined),
      ),
    );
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

  /** Shows the Thumbnail of the file's first Asset of a kind a Thumbnailer draws. */
  async function drawFile(path: string): Promise<void> {
    const claims = importers
      .flatMap((i) => i.extensions.filter((e) => path.endsWith(e)).map((e) => [e, i] as const))
      .sort(([a], [b]) => b.length - a.length)[0]?.[1];
    if (!claims?.produces.some((kind) => drawable.has(kind))) return;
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
    async load() {
      const [listed, claimants, registry, info] = await Promise.all([
        client.call("asset.list", {}),
        client.call("asset.importers", {}),
        client.call("registry.report", {}),
        client.call("app.info", {}),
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
      drawable = new Set(
        registry.entries
          .filter((e) => e.kind === "icicle.thumbnailer" && e.enabled)
          .map((e) => e.id),
      );
      paths.set(listed.paths.filter((p) => !p.endsWith(importSettingsSuffix)));
      for (const path of visible) void later(path, true, () => drawFile(path));
    },
    view(path, inView) {
      if (visible.has(path) === inView) return work.get(path) ?? Promise.resolve();
      if (inView) visible.add(path);
      else {
        visible.delete(path);
        pendingDraws.delete(path);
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
    async close() {
      closed = true;
      await Promise.allSettled(calls);
    },
  };
}
