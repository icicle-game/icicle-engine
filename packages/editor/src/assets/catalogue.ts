import {
  type InspectionMethods,
  importSettingsSuffix,
  isAssetId,
  longestClaim,
  type Nullable,
  type Optional,
  splitEnding,
} from "@icicle-engine/core";
import type { AppSession } from "../app-session.ts";
import type { CommandContext, QuickPickItem } from "../commands/registry.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { baseName, fileOf, folderOf, refPath } from "../paths.ts";
import { type KindLook, kindLook } from "./looks.ts";

/** What a reference names, as the Editor shows it: never with its file's ending. */
export interface ShownAsset {
  /** As `nameOf` names it; the Asset Id when no file has it. */
  readonly name: string;
  readonly kind: string;
  readonly look: KindLook;
  /** Its Asset Path, with its file's ending; the one it names when it is missing. */
  readonly path?: Optional<string>;
  readonly id?: Optional<string>;
  /** Whether no file is the one it names. */
  readonly missing: boolean;
  /** Its folder, when another Asset of its kind has its name. */
  readonly folder?: Optional<(msg: Messages) => string>;
}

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
   * How an Asset Path reads: its file's name without its ending, unless another file of its folder
   * and type has that name; `props › Box` for what a source file imports to.
   */
  nameOf(path: string): string;
  /** The Asset Id of the file at a path, with a `#` name or not. */
  idOf(path: string): Optional<string>;
  /** The type of what is at `path`, of `kind`, and its folder. */
  whereOf(msg: Messages, kind: string, path: string): string;
  /** What `ref` names. */
  shown(ref: string): ShownAsset;
  /**
   * Whether `text` names the Asset at `path`: the start of its Asset Id, four characters at least, a
   * reference to it, its path or a part of that with a `/`.
   */
  matches(path: string, text: string): boolean;
  /**
   * The Asset an Asset Path stands for and its kind: an authored file's own, or the Scene an
   * imported model makes; a sub-Asset `file#mesh/Name` is of kind `icicle.mesh`.
   */
  assetOf(path: string): Optional<{ readonly kind: string; readonly path: string }>;
  /**
   * The Asset Path of what `ref` refers to, with its `#` name; nothing when no file has its Asset Id
   * or it has none, as an Asset made in memory.
   */
  pathOf(ref: string): Optional<string>;
  /** The reference to the Asset of `kind` at `path`, by its file's Asset Id once it has one. */
  refOf(kind: string, path: string): string;
  /** A reference to every Asset of `kind` there is now, packages' too. */
  refsOf(kind: string): Promise<string[]>;
  /** The reference to the Asset of `kind` that `text` names by its Asset Id, its path or a reference; nothing when it names none. */
  refFrom(kind: string, text: string): Promise<Optional<string>>;
  /** The Project's own files as a Quick Pick lists them, all or those of one kind. */
  items(kind?: string): QuickPickItem<{ readonly path: string }>[];
  /** What `refs` name, as a Quick Pick lists it. */
  refItems(refs: readonly string[]): QuickPickItem<string>[];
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
  let all: ReadonlySet<string> = new Set();
  let own: readonly string[] = [];
  /** Asset Ids by path, and the other way round. */
  let ids: ReadonlyMap<string, string> = new Map();
  let paths: ReadonlyMap<string, string> = new Map();
  /** How many files of a kind have a path but for its ending, and how many a name. */
  let stems: ReadonlyMap<string, number> = new Map();
  let names: ReadonlyMap<string, number> = new Map();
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

  function listed(
    { files }: InspectionMethods["asset.list"]["result"],
    changed: readonly string[],
  ) {
    const sources = files.map((f) => f.path).filter((p) => !p.endsWith(importSettingsSuffix));
    all = new Set(sources);
    own = sources.filter((p) => !p.startsWith("@"));
    const known = files.flatMap((f) => (f.id === undefined ? [] : [[f.path, f.id] as const]));
    ids = new Map(known);
    paths = new Map(known.map(([path, id]) => [id, path]));
    const count = (of: (path: string) => string) => {
      const n = new Map<string, number>();
      for (const p of sources) n.set(of(p), (n.get(of(p)) ?? 0) + 1);
      return n;
    };
    stems = count(stemKey);
    names = count(nameKey);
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
    if (list) listed(list, changes.paths);
  }

  function kindOf(path: string): string {
    const authored = longestClaim(kinds, path);
    if (authored) return authored.id;
    const importer = longestClaim(importers, path);
    if (!importer) return "";
    return importer.produces.length === 1 ? (importer.produces[0] as string) : importer.id;
  }

  const stemKey = (file: string) => `${kindOf(file)}\n${catalogue.split(file)[0]}`;
  const nameKey = (file: string) => `${kindOf(file)}\n${catalogue.nameOf(file)}`;
  type Listed = Pick<ShownAsset, "name" | "kind" | "look" | "path">;
  /** `assets` as a Quick Pick lists them: by name, with the type of each when they are of several. */
  function choices<T>(
    assets: readonly (Listed & { readonly choice: string; readonly value: T })[],
    typed: boolean,
  ): QuickPickItem<T>[] {
    const count = new Map<string, number>();
    for (const { name } of assets) count.set(name, (count.get(name) ?? 0) + 1);
    return assets.map(({ choice, value, name, kind, look, path }) => {
      const where = (msg: Messages) =>
        path !== undefined && (count.get(name) ?? 0) > 1
          ? catalogue.whereOf(msg, kind, path)
          : undefined;
      return {
        id: choice,
        label: name,
        icon: look.icon,
        value,
        keys: (msg) => where(msg) ?? (typed ? look.label(msg) : undefined),
        name: (msg) => msg.assets.typed({ name, type: where(msg) ?? look.label(msg) }),
        ...(path !== undefined && { matches: (text: string) => catalogue.matches(path, text) }),
      };
    });
  }

  const folderName = (msg: Messages, path: string) => folderOf(fileOf(path)) || msg.panels.assets;

  const catalogue: AssetCatalogue = {
    get paths() {
      return own;
    },
    kindOf,
    lookOf: (kind) => kindLook(kind, [...kinds, ...importers].find((k) => k.id === kind)?.look),
    split: (path) => splitEnding([...kinds, ...importers], path),
    nameOf(path) {
      const file = fileOf(path);
      const alone = (stems.get(stemKey(file)) ?? 0) < 2;
      const name = baseName(alone ? catalogue.split(file)[0] : file);
      return path === file ? name : `${name} › ${baseName(path.slice(file.length + 1))}`;
    },
    idOf: (path) => ids.get(fileOf(path)),
    whereOf: (msg, kind, path) =>
      msg.assets.where({
        type: catalogue.lookOf(kind).label(msg),
        folder: folderName(msg, path),
      }),
    shown(ref) {
      const kind = ref.slice(0, ref.indexOf(":"));
      const look = catalogue.lookOf(kind);
      const target = refPath(ref);
      // One made in memory.
      if (target.startsWith("#"))
        return { name: baseName(target.slice(1)), kind, look, missing: false };
      const file = fileOf(target);
      const path = catalogue.pathOf(ref);
      // Nothing is missing before the files are listed.
      const missing = all.size > 0 && (path === undefined || !all.has(fileOf(path)));
      if (path === undefined) return { name: file, kind, look, id: file, missing };
      const twin = !missing && (names.get(nameKey(fileOf(path))) ?? 0) > 1;
      return {
        name: catalogue.nameOf(path),
        kind,
        look,
        path,
        id: catalogue.idOf(path),
        missing,
        ...(twin && { folder: (msg: Messages) => folderName(msg, path) }),
      };
    },
    matches(path, text) {
      const target = refPath(text.trim()).toLowerCase();
      const file = fileOf(target);
      const [own, at] = [fileOf(path), path.toLowerCase()];
      const named = path !== own && target !== file;
      if (named && !at.endsWith(target.slice(file.length))) return false;
      const id = catalogue.idOf(path);
      if (id !== undefined && file.length >= 4 && id.startsWith(file)) return true;
      return file.includes("/") ? at.includes(file) : own.toLowerCase() === file;
    },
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
    pathOf(ref) {
      const target = ref.slice(ref.indexOf(":") + 1);
      const file = fileOf(target);
      const path = isAssetId(file) ? paths.get(file) : file;
      return path ? path + target.slice(file.length) : undefined;
    },
    refOf(kind, path) {
      const file = fileOf(path);
      return `${kind}:${ids.get(file) ?? file}${path.slice(file.length)}`;
    },
    async refsOf(kind) {
      await catalogue.pull();
      const refs = await Promise.all(
        [...all].map(async (path): Promise<string[]> => {
          if (longestClaim(kinds, path)?.id === kind) return [catalogue.refOf(kind, path)];
          if (!longestClaim(importers, path)?.produces.includes(kind)) return [];
          const file = await call("asset.file", { path }).catch(() => ({ assets: [] }));
          return file.assets.filter((a) => a.kind === kind).map((a) => a.ref);
        }),
      );
      return refs.flat();
    },
    async refFrom(kind, text) {
      await catalogue.pull();
      const found = await call("asset.resolve", { ref: text.trim() }).catch(() => undefined);
      if (found?.kind === kind && found.ref && refPath(found.ref).startsWith("#")) return found.ref;
      if (found?.path === undefined || !all.has(fileOf(found.path))) return undefined;
      if (found.kind !== undefined) return found.kind === kind ? found.ref : undefined;
      // A source file, which may make several Assets.
      const path = found.path;
      const { assets } = await call("asset.file", { path: fileOf(path) }).catch(() => ({
        assets: [],
      }));
      const made = assets.filter((a) => a.kind === kind);
      const named = made.find((a) => a.path === path);
      if (named || path !== fileOf(path)) return named?.ref;
      if (made.length === 1) return made[0]?.ref;
      const whole = catalogue.assetOf(path);
      return whole?.kind === kind ? catalogue.refOf(kind, whole.path) : undefined;
    },
    items: (kind) =>
      choices(
        own
          .map((path) => ({ path, kind: kindOf(path) }))
          .filter((f) => kind === undefined || f.kind === kind)
          .map((f) => ({
            ...f,
            choice: f.path,
            name: catalogue.nameOf(f.path),
            look: catalogue.lookOf(f.kind),
            value: { path: f.path },
          })),
        kind === undefined,
      ),
    refItems: (refs) =>
      choices(
        refs.map((ref) => ({ ...catalogue.shown(ref), choice: ref, value: ref })),
        false,
      ),
    async pick(ctx, kind, { current, anchor }) {
      const refs = await catalogue.refsOf(kind).catch(() => []);
      return ctx.quickPick<Nullable<string>>({
        placeholder: (m) => m.inspector.searchAssets,
        anchor,
        ...(current !== null && { activeId: current }),
        items: [
          { id: "", label: (m) => m.inspector.none, value: null },
          ...catalogue.refItems(refs),
        ],
        async resolve(text) {
          if (!/[:/#]/.test(text) && !isAssetId(text.trim())) return undefined;
          const ref = await catalogue.refFrom(kind, text);
          return ref === undefined ? undefined : catalogue.refItems([ref])[0];
        },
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
      const list = await call("asset.list");
      if (at === era) listed(list, []);
    },
    reset() {
      forget();
      all = new Set();
      own = [];
      ids = paths = new Map();
      stems = names = new Map();
    },
  };
  return catalogue;
}
