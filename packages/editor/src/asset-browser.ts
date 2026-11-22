import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type JsonObject,
  type JsonValue,
} from "@icicle-engine/core/protocol-client";
import { type ReadonlySignal, signal } from "@preact/signals";

export type AssetInfo = InspectionMethods["asset.info"]["result"];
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
  /** How the selected file's Asset was imported, once it has loaded or failed. */
  readonly info: ReadonlySignal<AssetInfo | undefined>;
  /** Lists the files and the Importers again. */
  load(): Promise<void>;
  select(path: string | undefined): Promise<void>;
  /** Sets one Import Setting of the selected file and waits for the import that uses it. */
  configure(key: string, value: JsonValue): Promise<void>;
}

/** The Project's source files and their Imports, as the App `client` inspects them sees them. */
export function assetBrowser(client: InspectionClient): AssetBrowser {
  const paths = signal<readonly string[]>([]);
  const selected = signal<string | undefined>(undefined);
  const importer = signal<ImporterInfo | undefined>(undefined);
  const info = signal<AssetInfo | undefined>(undefined);
  let importers: readonly ImporterInfo[] = [];

  /** The Importer of the longest file ending that `path` has. */
  const claimant = (path: string) =>
    importers
      .flatMap((i) =>
        i.extensions.filter((e) => path.endsWith(e)).map((e) => [e.length, i] as const),
      )
      .sort(([a], [b]) => b - a)[0]?.[1];

  /** The selected file's Asset reference: its own Asset is of the one kind its Importer produces. */
  const refOf = (path: string | undefined) => {
    const kinds = importer.value?.produces;
    return path !== undefined && kinds?.length === 1 ? `${kinds[0]}:${path}` : undefined;
  };

  /** The Import Settings last written for the selected file. */
  let written: JsonObject | undefined;
  /** The last write of Import Settings, and the reload after it. */
  let writes: Promise<unknown> = Promise.resolve();

  /**
   * Asks for the Asset's info until `done` holds, about every 16 ms for some 10 s at most: a load
   * or reload takes effect at the start of a later Step, and nothing announces it. Asking first
   * requests the Asset.
   */
  async function until(ref: string, done: (info: AssetInfo) => boolean): Promise<AssetInfo> {
    for (let tries = 0; ; tries++) {
      const read = await client.call("asset.info", { ref }).catch(async (e) => {
        if (!(e instanceof IcicleError && e.kind === "icicle.unknown_name")) throw e;
        await client.call("asset.reload", { ref });
        return undefined;
      });
      if (read && (done(read) || tries >= 600)) return read;
      await new Promise((resolve) => setTimeout(resolve, 16));
    }
  }

  return {
    paths,
    selected,
    importer,
    info,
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
      importer.value = path === undefined ? undefined : claimant(path);
      info.value = undefined;
      written = undefined;
      const ref = refOf(path);
      if (ref === undefined) return;
      const read = await until(ref, (i) => i.state !== "loading");
      if (selected.value === path) info.value = read;
    },
    async configure(key, value) {
      const path = selected.value;
      const ref = refOf(path);
      if (path === undefined || ref === undefined) return;
      // Every setting is written out, so the file keeps what it held, and what a change still
      // importing wrote.
      const base = written ?? info.value?.settings ?? importer.value?.defaults;
      written = { ...(base as JsonObject), [key]: value };
      const failure = info.value?.error;
      const json = written;
      // One write at a time: two writes of one file at once may interleave on the Host.
      const mine = writes
        .catch(() => undefined)
        .then(() => client.call("asset.write", { path: settingsFile(path), json }))
        .then(() => client.call("asset.reload", { ref }));
      writes = mine;
      await mine;
      // Done once the import of the latest settings took effect: it is ready with them, or it
      // failed anew.
      const read = await until(ref, (i) =>
        i.state === "failed"
          ? i.error !== failure
          : Object.entries(written ?? {}).every(
              ([k, v]) => JSON.stringify((i.settings as JsonObject)?.[k]) === JSON.stringify(v),
            ),
      );
      if (selected.value === path) info.value = read;
    },
  };
}
