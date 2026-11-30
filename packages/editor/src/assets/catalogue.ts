import {
  type InspectionMethods,
  importSettingsSuffix,
  longestClaim,
  type Nullable,
  type Optional,
  splitEnding,
} from "@icicle-engine/core";
import type { AppSession } from "../app-session.ts";
import type { CommandContext, QuickPickItem } from "../commands/registry.ts";
import { refPath } from "../paths.ts";
import { type KindLook, kindLook } from "./looks.ts";

/** The edited App's Assets: its Project's files, what claims each and what it imports to. */
export interface AssetCatalogue {
  /** The Project's own files by Asset Path: no Import Settings and no package Assets (`@…`). */
  readonly paths: readonly string[];
  /**
   * The kind of a file: its authored Asset Kind, else the one Asset Kind its Importer makes, else
   * the Importer's own id (a model's `icicle.gltf`); empty when nothing claims it.
   */
  kindOf(path: string): string;
  /** How a kind, as `kindOf` names it, is shown. */
  lookOf(kind: string): KindLook;
  /** A path up to its ending, and the ending: the longest one claimed, else from its last dot. */
  split(path: string): [stem: string, ending: string];
  /**
   * The Asset an Asset Path stands for and its kind: an authored file's own, or the Scene an
   * imported model makes; a sub-Asset `file#mesh/Name` is of kind `icicle.mesh`.
   */
  assetOf(path: string): Optional<{ readonly kind: string; readonly path: string }>;
  /** A reference to every Asset of `kind` there is now, packages' too. */
  refsOf(kind: string): Promise<string[]>;
  /** The Project's own files as a Quick Pick lists them, all or those of one kind. */
  items(kind?: string): QuickPickItem<{ readonly path: string }>[];
  /**
   * Asks for a reference to an Asset of `kind`, or null for none, below the node `anchor` with
   * `current` highlighted; nothing when the user closes it.
   */
  pick(
    ctx: CommandContext,
    kind: string,
    options: { readonly current: Nullable<string>; readonly anchor: string },
  ): Promise<Optional<Nullable<string>>>;
  /** `fn` hears each read of the files, with the paths the App told of as changed. */
  onChanged(fn: (paths: readonly string[]) => void): void;
  /** Reads the files when the App is new or tells of changed ones; a pull under way is joined. */
  pull(): Promise<void>;
  /** Reads the files again at once, after a command changed some. */
  relist(): Promise<void>;
  /** Forgets the files, as those of another Project follow. */
  reset(): void;
}

export function createAssetCatalogue(main: AppSession): AssetCatalogue {
  const { call } = main;
  const listeners: ((paths: readonly string[]) => void)[] = [];
  let kinds: InspectionMethods["asset.kinds"]["result"]["kinds"] = [];
  let importers: InspectionMethods["asset.importers"]["result"]["importers"] = [];
  let all: readonly string[] = [];
  let own: readonly string[] = [];
  let cursor: Optional<number>;
  let pulling: Optional<Promise<void>>;
  /** Counts the Apps that were replaced, so what was read of one is dropped. */
  let era = 0;
  const forget = () => {
    era++;
    cursor = undefined;
    pulling = undefined;
  };
  main.onReplaced(forget);

  function listed(paths: readonly string[], changed: readonly string[]) {
    all = paths;
    own = paths.filter((p) => !p.startsWith("@") && !p.endsWith(importSettingsSuffix));
    for (const fn of listeners) fn(changed);
  }

  async function read(): Promise<void> {
    const at = era;
    const [claims, imports, changes] = await Promise.all([
      main.once("asset.kinds"),
      main.once("asset.importers"),
      call("asset.file_changes", { since: cursor }),
    ]);
    const due = cursor === undefined || changes.paths.length > 0;
    const list = due ? await call("asset.list") : undefined;
    if (at !== era) return;
    ({ kinds } = claims);
    ({ importers } = imports);
    ({ cursor } = changes);
    if (list) listed(list.paths, changes.paths);
  }

  function kindOf(path: string): string {
    const authored = longestClaim(kinds, path);
    if (authored) return authored.id;
    const importer = longestClaim(importers, path);
    if (!importer) return "";
    return importer.produces.length === 1 ? (importer.produces[0] as string) : importer.id;
  }

  const catalogue: AssetCatalogue = {
    get paths() {
      return own;
    },
    kindOf,
    lookOf: (kind) => kindLook(kind, [...kinds, ...importers].find((k) => k.id === kind)?.look),
    split: (path) => splitEnding([...kinds, ...importers], path),
    assetOf(path) {
      const [file = path, sub] = path.split("#", 2);
      // shortcut: sub-Asset names start with their kind's last segment, as the glTF Importer names them.
      if (sub !== undefined) return { kind: `icicle.${sub.split("/", 1)[0]}`, path };
      const authored = longestClaim(kinds, file);
      if (authored) return { kind: authored.id, path };
      const importer = longestClaim(importers, file);
      // shortcut: an imported model's Scene is its `#scene` sub-Asset, as the glTF Importer makes it.
      if (importer?.produces.includes("icicle.scene")) {
        return { kind: "icicle.scene", path: `${path}#scene` };
      }
      const made = importer?.produces[0];
      return made === undefined ? undefined : { kind: made, path };
    },
    async refsOf(kind) {
      await catalogue.pull();
      const refs = await Promise.all(
        all.map(async (path): Promise<string[]> => {
          if (longestClaim(kinds, path)?.id === kind) return [`${kind}:${path}`];
          if (!longestClaim(importers, path)?.produces.includes(kind)) return [];
          const file = await call("asset.file", { path }).catch(() => ({ assets: [] }));
          return file.assets.filter((a) => a.kind === kind).map((a) => `${kind}:${a.path}`);
        }),
      );
      return refs.flat();
    },
    items: (kind) =>
      own
        .map((path) => ({ path, kind: kindOf(path) }))
        .filter((f) => kind === undefined || f.kind === kind)
        .map((f) => ({
          id: f.path,
          label: f.path,
          icon: catalogue.lookOf(f.kind).icon,
          value: { path: f.path },
        })),
    async pick(ctx, kind, { current, anchor }) {
      const refs = await catalogue.refsOf(kind).catch(() => []);
      return ctx.quickPick<Nullable<string>>({
        placeholder: (m) => m.inspector.searchAssets,
        anchor,
        ...(current !== null && { activeId: current }),
        items: [
          { id: "", label: (m) => m.inspector.none, value: null },
          ...refs.map((ref) => ({ id: ref, label: refPath(ref), value: ref })),
        ],
      });
    },
    onChanged: (fn) => void listeners.push(fn),
    pull() {
      if (pulling) return pulling;
      const pull = read().finally(() => {
        if (pulling === pull) pulling = undefined;
      });
      pulling = pull;
      return pull;
    },
    async relist() {
      const at = era;
      const { paths } = await call("asset.list");
      if (at === era) listed(paths, []);
    },
    reset() {
      forget();
      all = [];
      own = [];
    },
  };
  return catalogue;
}
