import type {
  InspectionClient,
  InspectionMethods,
  JsonObject,
} from "@icicle-engine/core/protocol-client";
import { type ReadonlySignal, signal } from "@preact/signals";

export type AssetFile = InspectionMethods["asset.file"]["result"];
export type AssetChange = InspectionMethods["asset.changes"]["result"]["events"][number];
export type ImporterInfo = InspectionMethods["asset.importers"]["result"]["importers"][number];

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
  readonly paths: ReadonlySignal<readonly string[]>;
  /** The selected source file. */
  readonly selected: ReadonlySignal<string | undefined>;
  /** The Importer that claims the selected file, if one does. */
  readonly importer: ReadonlySignal<ImporterInfo | undefined>;
  /** The selected file's import: its Import Settings, and its Assets with their states. */
  readonly file: ReadonlySignal<AssetFile | undefined>;
  /** Each file's Thumbnail as a PNG data URL: that of its first Asset with one, as render.thumbnail draws it. */
  readonly thumbnails: ReadonlySignal<ReadonlyMap<string, string>>;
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
   * imports again the Assets of it the App has requested, and waits until those imports take effect.
   */
  configure(patch: JsonObject): Promise<void>;
  /** Hears the loads that took effect, as asset.changes reads them, and draws again the Thumbnails they change. */
  changed(events: readonly AssetChange[]): void;
}

/** The Project's source files and their imports, as the App `client` inspects sees them. */
export function assetBrowser(client: InspectionClient): AssetBrowser {
  const paths = signal<readonly string[]>([]);
  const selected = signal<string | undefined>(undefined);
  const importer = signal<ImporterInfo | undefined>(undefined);
  const file = signal<AssetFile | undefined>(undefined);
  const thumbnails = signal<ReadonlyMap<string, string>>(new Map());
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
    if (selected.value !== path) return;
    file.value = read;
    importer.value = importers.find((i) => `${i.id}@${i.version}` === read.importer);
  }

  const show = (path: string, url: string | undefined) => {
    const next = new Map(thumbnails.value);
    if (url === undefined) next.delete(path);
    else next.set(path, url);
    thumbnails.value = next;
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

  /** Requests the Asset, and once it is ready, its Thumbnail as a data URL; undefined if it fails. */
  async function draw(ref: string): Promise<string | undefined> {
    const { generation } = await client.call("asset.load", { ref });
    // Queued, so no reload of the browser's own falls between the check of readiness and the draw.
    return queued(async () => {
      if ((await client.call("asset.info", { ref })).pending) await applies(ref, generation);
      if ((await client.call("asset.info", { ref })).state !== "ready") return undefined;
      const { preview } = (await client.call("render.thumbnail", {
        ref,
        size: 64,
        inline: "preview",
      })) as { preview: { base64: string } };
      return `data:image/png;base64,${preview.base64}`;
    });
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
    show(path, await draw(ref));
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

  return {
    paths,
    selected,
    importer,
    file,
    thumbnails,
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
        for (const check of [...waiting]) check();
      }
      instance = info.instance;
      importers = claimants.importers;
      drawable = new Set(
        registry.entries
          .filter((e) => e.kind === "icicle.thumbnailer" && e.enabled)
          .map((e) => e.id),
      );
      paths.value = listed.paths.filter((p) => !p.endsWith(".import.json"));
      for (const path of visible) void later(path, true, () => drawFile(path));
    },
    view(path, inView) {
      if (visible.has(path) === inView) return work.get(path) ?? Promise.resolve();
      if (inView) visible.add(path);
      else visible.delete(path);
      return later(path, inView, () => (inView ? drawFile(path) : leave(path)));
    },
    async select(path) {
      selected.value = path;
      importer.value = undefined;
      file.value = undefined;
      if (path !== undefined) await read(path);
    },
    async configure(patch) {
      const path = selected.value;
      if (path === undefined || importer.value === undefined) return;
      // One change at a time, so each reads the import of the one before.
      await queued(async () => {
        await client.call("asset.configure", { path, patch });
        const requested = (file.value?.assets ?? []).filter(
          (a) => a.state !== undefined && a.state !== "released",
        );
        await Promise.all(
          requested.map(async (a) => {
            const ref = `${a.kind}:${a.path}`;
            await applies(ref, (await client.call("asset.reload", { ref })).generation);
          }),
        );
        await read(path);
      });
    },
    changed(events) {
      for (const e of events) applied.set(e.ref, Math.max(applied.get(e.ref) ?? 0, e.generation));
      for (const check of [...waiting]) check();
      for (const { ref, event } of events) {
        const path = shown.get(ref);
        if (path === undefined) continue;
        // A released or failed Asset shows none; drawing it would request it again.
        const redrawn = event === "loaded" || event === "reloaded" ? draw(ref) : undefined;
        Promise.resolve(redrawn).then(
          (url) => show(path, url),
          () => show(path, undefined),
        );
      }
      const selectedFile = file.value;
      if (!selectedFile) return;
      const states = new Map(
        events.map((e) => [
          e.ref,
          e.event === "loaded" || e.event === "reloaded" ? ("ready" as const) : e.event,
        ]),
      );
      if (!selectedFile.assets.some((a) => states.has(`${a.kind}:${a.path}`))) return;
      file.value = {
        ...selectedFile,
        assets: selectedFile.assets.map((a) => {
          const state = states.get(`${a.kind}:${a.path}`);
          return state === undefined ? a : { ...a, state };
        }),
      };
    },
  };
}
