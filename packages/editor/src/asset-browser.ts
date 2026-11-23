import type {
  InspectionClient,
  InspectionMethods,
  JsonObject,
  JsonValue,
} from "@icicle-engine/core/protocol-client";
import { type ReadonlySignal, signal } from "@preact/signals";

export type AssetFile = InspectionMethods["asset.file"]["result"];
export type AssetChange = InspectionMethods["asset.changes"]["result"]["events"][number];
export type ImporterInfo = InspectionMethods["asset.importers"]["result"]["importers"][number];

/** The drag data type of an Asset Path dragged out of the asset browser. */
export const assetPathType = "application/x-icicle-asset-path";

/** Where a source file's Import Settings live. */
const settingsFile = (path: string) => `${path}.import.json`;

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
  /** Lists the files and the Importers again. */
  load(): Promise<void>;
  select(path: string | undefined): Promise<void>;
  /**
   * Sets one Import Setting of the selected file, imports again the Assets of it the App has
   * requested, and waits until those imports take effect.
   */
  configure(key: string, value: JsonValue): Promise<void>;
  /** Hears the loads that took effect, as asset.changes reads them. */
  changed(events: readonly AssetChange[]): void;
}

/** The Project's source files and their imports, as the App `client` inspects sees them. */
export function assetBrowser(client: InspectionClient): AssetBrowser {
  const paths = signal<readonly string[]>([]);
  const selected = signal<string | undefined>(undefined);
  const importer = signal<ImporterInfo | undefined>(undefined);
  const file = signal<AssetFile | undefined>(undefined);
  let importers: readonly ImporterInfo[] = [];

  /** The latest generation of each Asset reference that took effect. */
  const applied = new Map<string, number>();
  const waiting = new Set<() => void>();
  /** Resolves once the request of `generation` for `ref`, or a later one, took effect. */
  const applies = (ref: string, generation: number) =>
    new Promise<void>((resolve) => {
      const check = () => {
        if ((applied.get(ref) ?? 0) < generation) return;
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

  /** The Import Settings last written for the selected file. */
  let written: JsonObject | undefined;
  /** The last change of Import Settings, with the imports after it. */
  let writes: Promise<unknown> = Promise.resolve();

  return {
    paths,
    selected,
    importer,
    file,
    async load() {
      const [listed, claimants] = await Promise.all([
        client.call("asset.list", {}),
        client.call("asset.importers", {}),
      ]);
      importers = claimants.importers;
      paths.value = listed.paths.filter((p) => !p.endsWith(".import.json"));
    },
    async select(path) {
      selected.value = path;
      importer.value = undefined;
      file.value = undefined;
      written = undefined;
      if (path !== undefined) await read(path);
    },
    async configure(key, value) {
      const path = selected.value;
      if (path === undefined || importer.value === undefined) return;
      // Every setting is written out, so the file keeps what it held, and what a change still
      // importing wrote.
      const base = written ?? file.value?.settings ?? importer.value.defaults;
      written = { ...(base as JsonObject), [key]: value };
      const json = written;
      // One change at a time, so each reads the import of the one before.
      const mine = writes
        .catch(() => undefined)
        .then(async () => {
          await client.call("asset.write", { path: settingsFile(path), json });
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
      writes = mine;
      await mine;
    },
    changed(events) {
      for (const e of events) applied.set(e.ref, Math.max(applied.get(e.ref) ?? 0, e.generation));
      for (const check of [...waiting]) check();
      const shown = file.value;
      if (!shown) return;
      const states = new Map(
        events.map((e) => [
          e.ref,
          e.event === "loaded" || e.event === "reloaded" ? ("ready" as const) : e.event,
        ]),
      );
      if (!shown.assets.some((a) => states.has(`${a.kind}:${a.path}`))) return;
      file.value = {
        ...shown,
        assets: shown.assets.map((a) => {
          const state = states.get(`${a.kind}:${a.path}`);
          return state === undefined ? a : { ...a, state };
        }),
      };
    },
  };
}
