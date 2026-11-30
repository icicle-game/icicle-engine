import type { Nullable, Optional } from "@icicle-engine/types";
import {
  type AssignIdsOptions,
  type AssignIdsResult,
  assignIds,
  idProblem,
} from "./asset-assign.ts";
import {
  assetIdOf,
  isAssetId,
  isPassedOver,
  newAssetId,
  withAssetId,
  withoutAssetId,
} from "./asset-id.ts";
import { type AssetIndex, assetIdsSeenFile, createAssetIndex } from "./asset-index.ts";
import { assetPath, parseAssetRef, splitName, withCanonicalRefs } from "./asset-ref.ts";
import {
  createField,
  enumOf,
  type Field,
  type JsonObject,
  type JsonValue,
  u32,
} from "./component.ts";
import { createFeed } from "./feed.ts";
import { createHasher, hash64 } from "./hash.ts";
import { importCached, readCachedChunk, reimportToCache } from "./import-cache.ts";
import {
  assetIdSuffix,
  type Importer,
  ImporterKind,
  type ImportResult,
  importSettings,
  importSettingsSuffix,
  MaterialMapperKind,
} from "./importer.ts";
import { defineMessage, type MessageOf } from "./message.ts";
import type { HostFiles } from "./plugin.ts";
import type { AssetLook } from "./protocol-client.ts";
import {
  AppBuildError,
  type BuildIssue,
  type DefinedEntry,
  defineKind,
  type Kind,
  type Registry,
} from "./registry.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { First } from "./schedule.ts";
import { defineSystem, logger, type PlacedSystem, resMut, world, writeMessages } from "./system.ts";
import { parseToml } from "./toml.ts";
import type { WorldData } from "./world.ts";

/** Refers to an Asset within one run; 0 refers to none. Persisted as the Asset's reference string. */
export type AssetHandle = number;

export type AssetState = "loading" | "ready" | "failed" | "released";

/** What an Asset Kind's `decode` may do besides reading its bytes. */
export interface AssetContext {
  /** The Asset Path being decoded, with its `#` name if any. */
  readonly path: string;
  /** Requests an Asset this one depends on; `settled()` waits for it too. */
  load(ref: string): AssetHandle;
  /** Requests a content-addressed dependency held inline in this Asset. */
  loadInline?(kind: string, json: JsonObject): AssetHandle;
  /** Records what the decode lost or approximated, listed with the Asset's import warnings. */
  warn(message: string): void;
  /** The App's Registry, e.g. for the Shading Models a Material names. */
  readonly registry: Registry;
}

/** A kind of Asset: how a source file's bytes become the Asset's data. */
export interface AssetKind<T = unknown> {
  readonly id: string;
  decode(bytes: Uint8Array, ctx: AssetContext): T | Promise<T>;
  /** What asset.info shows as `details` of a ready Asset's data. */
  describe?(data: T): JsonValue;
  /**
   * Bytes that `decode` turns back into equal data, synchronously and loading nothing. With it,
   * the Pages hold a copy of each ready Asset's data, which `assetData` reads on any thread.
   */
  encode?(data: T): Uint8Array;
  /**
   * An anonymous Asset's data as a JSON object whose UTF-8 text `decode` reads back to equal data.
   * Scenes hold such an Asset inline as it, and the World Hash counts it by it; without `inline`, a
   * Scene cannot hold an anonymous Asset of this kind.
   */
  inline?(data: T, registry: Registry): JsonObject;
  /**
   * Endings of this kind's authored files, which are TOML, in any letter case; such a file is an Asset
   * of this kind. Each is one lowercase word, like `.level`, that nothing else claims; `.import`,
   * `.uid` and `.icicle` are the engine's.
   */
  readonly extensions?: readonly string[];
  /**
   * Its files are code, not the engine's TOML: their endings are of any form, each has its Asset Id in
   * `<file>.uid` beside it, and none is Baked Data.
   */
  readonly code?: true;
  /** How a tool shows its Assets. */
  readonly look?: AssetLook;
  /** The layout version of its Baked Data, 0 by default; raise it when the layout changes, so imports are made anew. */
  readonly bakedVersion?: number;
  /** The canonical authored file of its JSON form, which `decode` reads back. */
  author?(json: JsonValue, registry: Registry): Uint8Array;
}

/** Reads source files for the Asset Paths under its prefix; the path it gets has the prefix removed. */
export interface AssetSource {
  readonly id: string;
  /** `""` mounts it at the root; otherwise it ends with `/`. The longest matching prefix wins. */
  readonly prefix: string;
  /**
   * Rejects with an error named `"NotFoundError"` when the file does not exist, like NotFoundError
   * or the web platform's DOMException of that name, and with any other error when it cannot be read.
   */
  read(path: string): Promise<Uint8Array>;
  write?(path: string, bytes: Uint8Array): Promise<void>;
  /** Every file's path, relative to the prefix. */
  list?(): Promise<string[]>;
  /**
   * The Asset Id of each file that has one, by its path relative to the prefix: the one at the start
   * of the text of a file that ends in one of `authored`, the endings of the Asset Kinds' authored
   * files, that of an Import Settings file being its source file's and that of a `.uid` file that of
   * the code beside it. Without `watch`, each call tells of the files as they are then; with it, of
   * those it has not told of since.
   */
  ids?(authored: readonly string[]): Iterable<readonly [path: string, id: string]>;
  /** Calls back with the paths, relative to the prefix, of files added, changed or removed; returns an unsubscribe. */
  watch?(onChange: (paths: readonly string[]) => void): () => void;
  /**
   * Moves a file, creating directories as needed and removing those it leaves empty; fails when
   * `to` exists, and with NotFoundError when `from` does not.
   */
  move?(from: string, to: string): Promise<void>;
  /** Serves Baked Data: `read` gets Asset Paths with their `#` name, and no Importer runs. */
  readonly baked?: boolean;
  /** Reads an auxiliary baked chunk by `<sourceFile>#<chunkId>`, returning undefined when absent. */
  readChunk?(path: string): Promise<Optional<Uint8Array>>;
  /** Deletes a file, then each directory it leaves empty; NotFoundError when it does not exist. */
  remove?(path: string): Promise<void>;
}

/** What an Asset Source's `read` rejects with for a file that does not exist; known by its name. */
export class NotFoundError extends Error {
  override name = "NotFoundError";
}

export type DefinedAssetKind<T = unknown> = AssetKind<T> &
  DefinedEntry<AssetKind, "add" | "replace" | "disable">;

export const AssetKindKind: Kind<AssetKind, "add" | "replace" | "disable"> = defineKind<
  AssetKind,
  "add" | "replace" | "disable"
>("icicle.assetKind", {
  verbs: ["add", "replace", "disable"],
});

/** Defines a self-registering Asset Kind while preserving its decoded data type `T`. */
export function defineAssetKind<T>(spec: AssetKind<T>): DefinedAssetKind<T> {
  return AssetKindKind.define(spec as AssetKind) as DefinedAssetKind<T>;
}

/** An authored file's ending: one word, but for those of Import Settings, Asset Ids and the Project Manifest. */
const authoredEnding = /^\.(?!(?:import|uid|icicle)$)[a-z][a-z0-9]*$/;

/** The endings of the authored files of `kinds`, whose text holds their Asset Id. */
const authoredIn = (kinds: readonly AssetKind[]): readonly string[] =>
  kinds.flatMap((k) => (k.code ? [] : (k.extensions ?? [])));

/** The endings of the authored files of the enabled Asset Kinds, as an Asset Source's `ids` takes them. */
export const authoredEndings = (registry: Registry): readonly string[] =>
  authoredIn(enabledOf(registry, AssetKindKind));

/**
 * The enabled Asset Kinds and Importers; throws AppBuildError when two of them claim one extension,
 * or an Asset Kind claims one that is not one word.
 */
function claimedExtensions(registry: Registry): {
  kinds: AssetKind[];
  importers: Importer<unknown>[];
} {
  const kinds = registry.entries(AssetKindKind).filter((e) => e.enabled);
  const importers = registry.entries(ImporterKind).filter((e) => e.enabled);
  const claimants = [
    ...kinds.map((e) => ({ e, kind: AssetKindKind.id, what: "Asset Kind" })),
    ...importers.map((e) => ({ e, kind: ImporterKind.id, what: "Importer" })),
  ];
  const claims = new Map<string, (typeof claimants)[number]>();
  const issues: BuildIssue[] = [];
  for (const { id, plugin, value } of kinds) {
    for (const ext of value.extensions ?? []) {
      if (value.code || authoredEnding.test(ext)) continue;
      issues.push({
        code: "asset/ending-form",
        kind: AssetKindKind.id,
        id,
        plugins: [plugin],
        message: `Asset Kind "${id}" (Plugin "${plugin}") claims "${ext}", but its authored files end in one lowercase word, like ".level", other than ".import", ".uid" and ".icicle".`,
      });
    }
  }
  for (const c of claimants) {
    for (const ext of c.e.value.extensions ?? []) {
      const first = claims.get(ext.toLowerCase());
      if (!first) {
        claims.set(ext.toLowerCase(), c);
        continue;
      }
      const [a, b] = [first.e, c.e];
      const names =
        first.what === c.what
          ? `${c.what}s "${a.id}" (Plugin "${a.plugin}") and "${b.id}"`
          : `${first.what} "${a.id}" (Plugin "${a.plugin}") and ${c.what} "${b.id}"`;
      issues.push({
        code: "asset/extension-claimed",
        kind: c.kind,
        id: b.id,
        plugins: [a.plugin, b.plugin],
        message: `${names} (Plugin "${b.plugin}") both claim "${ext}".`,
        hint: "Replace or disable one of them in a Plugin that requires the other.",
      });
    }
  }
  if (issues.length > 0) throw new AppBuildError(issues);
  return { kinds: kinds.map((e) => e.value), importers: importers.map((e) => e.value) };
}

/** The data and dependencies of a content-addressed Asset, prepared without starting a load. */
export interface InlineAsset {
  readonly ref: string;
  readonly data: unknown;
  readonly loads: readonly string[];
}

const utf8 = new TextEncoder();

export function decodeInlineAsset(
  registry: Registry,
  canonical: (ref: string) => string,
  kind: string,
  json: JsonObject,
): InlineAsset {
  const entry = registry.entry(AssetKindKind, kind);
  const found = entry?.enabled ? entry.value : undefined;
  if (!found?.inline) throw new Error(`cannot hold a "${kind}" Asset inline`);
  const loads: string[] = [];
  // The same Asset whichever way it was addressed has one form here, and so one name.
  const refs = withCanonicalRefs(json, canonical);
  const data = found.decode(utf8.encode(JSON.stringify(refs)), {
    path: "#inline",
    load: (ref) => {
      loads.push(canonical(ref));
      return 0;
    },
    warn: () => {},
    registry,
  });
  if (data instanceof Promise) {
    data.catch(() => {});
    throw new Error(`cannot hold a "${kind}" Asset inline, as its decode is asynchronous`);
  }
  const name = hash64(JSON.stringify(found.inline(data, registry)));
  return { ref: `${kind}:#inline/${name}`, data, loads };
}

export type DefinedAssetSource = AssetSource &
  DefinedEntry<AssetSource, "add" | "replace" | "disable">;

export const AssetSourceKind: Kind<AssetSource, "add" | "replace" | "disable"> = defineKind<
  AssetSource,
  "add" | "replace" | "disable"
>("icicle.assetSource", {
  verbs: ["add", "replace", "disable"],
  check: ({ prefix }) =>
    prefix === "" || prefix.endsWith("/") ? undefined : `its prefix "${prefix}" must end with "/"`,
});

/** Defines a self-registering Asset Source. */
export function defineAssetSource(spec: AssetSource): DefinedAssetSource {
  return AssetSourceKind.define(spec);
}

export type AssetEventKind = "loaded" | "failed" | "reloaded" | "released";

export interface AssetEvent {
  asset: AssetHandle;
  event: AssetEventKind;
}

/** Written at the start of a Step for each load or release that took effect, in request order. */
export const AssetEvent: MessageOf<AssetEvent> = defineMessage("icicle.AssetEvent", {
  asset: u32,
  event: enumOf("loaded", "failed", "reloaded", "released"),
});

const escapeRegExp = (s: string) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");

/** A Component Schema field referring to an Asset of one kind: an Asset Handle in memory, a reference string in Scenes. */
export function asset(kind: string): Field<AssetHandle> {
  return createField({
    ...u32,
    json: {
      type: ["string", "null"],
      pattern: `^(${escapeRegExp(kind)}:|$)`,
      "x-icicle": { asset: kind },
    },
    asset: kind,
  });
}

/** The Asset Ids in files' text, as an Asset Source's `ids` gives them; `textOf` reads a file's start. */
export function* assetIdsIn<T>(
  files: Iterable<readonly [path: string, file: T]>,
  authored: readonly string[],
  textOf: (file: T) => string,
): Generator<readonly [path: string, id: string]> {
  for (const [path, file] of files) {
    const id = mayHoldAssetId(path, authored) ? assetIdOf(textOf(file)) : undefined;
    if (id !== undefined) yield [idFileOf(path), id];
  }
}

/** The endings of files that are another's: its Import Settings, and what holds its Asset Id. */
export const sidecarSuffixes: readonly string[] = [importSettingsSuffix, assetIdSuffix];

const sidecarSuffixOf = (path: string) => sidecarSuffixes.find((suffix) => path.endsWith(suffix));

/** Whether the file at `path` is no Asset but belongs to the one whose path its own starts with. */
export const isSidecar = (path: string): boolean => sidecarSuffixOf(path) !== undefined;

/**
 * Whether the file at `path` may hold an Asset Id in its text: its own, as its ending is one of
 * `authored`, or that of the file it belongs to.
 */
export const mayHoldAssetId = (path: string, authored: readonly string[]): boolean =>
  isSidecar(path) || authored.some((ending) => endsIn(path, ending));

/** The file whose Asset Id the text of the file `path` holds: one beside another holds that one's. */
export const idFileOf = (path: string): string =>
  path.slice(0, path.length - (sidecarSuffixOf(path)?.length ?? 0));

/** An Asset Source over files held in memory, by path relative to its prefix. */
export function memoryAssetSource(
  id: string,
  files: Readonly<Record<string, Uint8Array | string>>,
  prefix = "",
): DefinedAssetSource {
  const held = new Map(
    Object.entries(files).map(([path, file]) => [
      path,
      typeof file === "string" ? new TextEncoder().encode(file) : file.slice(),
    ]),
  );
  return defineAssetSource({
    id,
    prefix,
    read: async (path) => {
      const file = held.get(path);
      if (file === undefined) throw new NotFoundError(`No file "${path}".`);
      return file.slice();
    },
    write: async (path, bytes) => void held.set(path, bytes.slice()),
    list: async () => [...held.keys()],
    ids: (authored) => assetIdsIn(held, authored, (bytes) => new TextDecoder().decode(bytes)),
    move: async (from, to) => {
      const file = held.get(from);
      if (file === undefined) throw new NotFoundError(`No file "${from}".`);
      if (held.has(to)) throw new Error(`"${to}" already exists.`);
      held.delete(from);
      held.set(to, file);
    },
    remove: async (path) => {
      if (!held.delete(path)) throw new NotFoundError(`No file "${path}".`);
    },
  });
}

/** What `icicle bake` writes beside its Baked Data files: the file of each Asset Path, `#` names included. */
export interface AssetManifest {
  readonly format: "icicle.assetManifest@1";
  /** The path from the Project root of the Game module that `vite build` made. */
  readonly game?: Optional<string>;
  readonly assets: Readonly<Record<string, string>>;
  /** The Asset Id of each source file that has one, by its Asset Path. */
  readonly ids: Readonly<Record<string, string>>;
  /** Auxiliary baked chunks indexed by `"<sourceFile>#<chunkId>" -> "<sha256>.bin"`. */
  readonly chunks?: Optional<Readonly<Record<string, string>>>;
}

/** The Asset Manifest in `text`; throws when it is not an "icicle.assetManifest@1". */
export function parseAssetManifest(text: string): AssetManifest {
  const json = JSON.parse(text) as Nullable<AssetManifest>;
  const isMap = (v: unknown) => typeof v === "object" && v !== null;
  if (json?.format !== "icicle.assetManifest@1" || !isMap(json.assets) || !isMap(json.ids)) {
    throw new Error('The Asset Manifest is not "icicle.assetManifest@1".');
  }
  return json;
}

/**
 * A baked Asset Source mounted at `prefix`, serving what `icicle bake` wrote: `read` reads a file
 * of that output by its name, and `manifest` gives its Asset Manifest, once it is first needed.
 */
export function bakedAssetSource(
  id: string,
  prefix: string,
  read: (file: string) => Promise<Uint8Array>,
  manifest: () => AssetManifest,
): DefinedAssetSource {
  const own = (path: string) => path.startsWith(prefix);
  return defineAssetSource({
    id,
    prefix,
    baked: true,
    async read(path) {
      const { assets } = manifest();
      const asset = prefix + path;
      if (!Object.hasOwn(assets, asset)) throw new NotFoundError(`No Baked Data for "${asset}".`);
      return read(assets[asset] as string);
    },
    async readChunk(path) {
      const { chunks = {} } = manifest();
      const chunk = prefix + path;
      if (!Object.hasOwn(chunks, chunk)) return undefined;
      return read(chunks[chunk] as string);
    },
    list: async () =>
      Object.keys(manifest().assets)
        .filter((p) => own(p) && !p.includes("#"))
        .map((p) => p.slice(prefix.length)),
    ids: () =>
      Object.entries(manifest().ids)
        .filter(([p]) => own(p))
        .map(([p, id]) => [p.slice(prefix.length), id] as const),
  });
}

export interface AssetInfo {
  /** The canonical reference string. */
  readonly ref: string;
  /** Where its file is, or was last, as an Asset Path with its `#` name; absent for an anonymous Asset, or when no file is known. */
  readonly path?: string;
  /** The Asset Id of its file; absent while it has none. */
  readonly id?: string;
  readonly state: AssetState;
  /** Counts the requests to load or reload it, and its releases; each request's result carries its count. */
  readonly generation: number;
  /** Whether the latest request has yet to take effect; until it does, `state` is the earlier result. */
  readonly pending: boolean;
  /** Why it failed. */
  readonly error?: string;
  /** For an imported Asset, the `id@version` of the Importer. */
  readonly importer?: string;
  /** The Import Settings it was imported with. */
  readonly settings?: JsonValue;
  /** The Asset Paths the import read. */
  readonly dependencies?: string[];
  /** The names after `#` of the Assets the source file imports to, besides itself. */
  readonly subAssets?: string[];
  /** What the import lost or approximated; absent when nothing. */
  readonly warnings?: string[];
  /** Whether its data came from the Import Cache instead of an import. */
  readonly cached?: true;
  /** Whether its data is from a preview, not from its file. */
  readonly previewed?: true;
}

type Imported = Pick<
  AssetInfo,
  "importer" | "settings" | "dependencies" | "subAssets" | "warnings" | "cached"
>;

/** The App's Assets. Loads finish in the background but take effect only at the start of a Step. */
export interface Assets {
  /** The reference's Handle, allocated in request order; loading it again returns the same Handle. */
  load(ref: string): AssetHandle;
  /** Reads the Asset again; the new data replaces the old in place at the start of a Step, under the same Handle. */
  reload(ref: string): AssetHandle;
  /**
   * Holds `data` as the anonymous Asset `"<Asset Kind>:#<name>"`, which no source file backs; like
   * a load it takes effect at the start of a Step, and created again its new data replaces the old.
   * It loads `loads`, the Assets its data depends on, as a decode loads its dependencies.
   */
  create(ref: string, data: unknown, loads?: readonly string[]): AssetHandle;
  /**
   * Drops the data at the start of a Step, in request order with loads; the Handle still refers to
   * the reference, and loading it again reuses the Handle.
   */
  release(ref: string): void;
  /** Resolves once every requested load, and every load those requested, has finished. */
  settled(): Promise<void>;
  /** Throws for a Handle no reference has. */
  info(handle: AssetHandle): AssetInfo;
  /** The data of a ready Asset. */
  get(handle: AssetHandle): unknown;
  /** The Assets the decode of its data loaded, in the order it loaded them; none unless ready. */
  dependsOn(handle: AssetHandle): readonly AssetHandle[];
}

/** A requested Asset's Handle paired with its canonical reference string. */
export interface AssetEntry {
  readonly handle: AssetHandle;
  readonly ref: string;
}

/**
 * The loads and reloads under way, as `asset.jobs` gives them. A batch starts with the first
 * request while none runs and ends when the last one finishes.
 */
export interface AssetJobs {
  /** Requests reading their bytes: from Baked Data, a plain file, or an import of the source file. */
  readonly importing: number;
  /** Requests decoding their bytes into the Asset's data. */
  readonly baking: number;
  /** Requests of the running batch that finished; 0 between batches. */
  readonly done: number;
  /** The requests of the running, or else the last, batch that failed. */
  readonly failed: readonly { readonly path: string; readonly error: string }[];
}

/** The Assets as the engine sees them. */
export interface AssetStore extends Assets {
  /** The loads and reloads under way. */
  jobs(): AssetJobs;
  /**
   * Validates a reference against the registered Asset Kinds and returns its canonical form: by the
   * Asset Id of its file, or by its Asset Path while the file has none.
   */
  canonical(ref: string): string;
  /** The Asset Path of the file a reference or an Asset Id or Asset Path names, without a `#` name; undefined for an id no file has. */
  fileOf(target: string): Optional<string>;
  /** The Asset Ids of the files. */
  readonly ids: Pick<
    AssetIndex,
    "idOf" | "pathOf" | "holdersOf" | "duplicates" | "lastPathOf" | "knows"
  >;
  /** Whether the file at `path` is one that has an Asset Id, or gets one: an Asset Kind or Importer claims it. */
  takesId(path: string): boolean;
  /**
   * Gives an Asset Id of its own to each copy of a file and an id to each file without one that an
   * Asset Kind or Importer claims, renaming the Assets requested by path, and tells of files whose
   * ids it cannot settle.
   */
  assignIds(options?: AssignIdsOptions): Promise<AssignIdsResult>;
  /** Looks again which file has which Asset Id, where no Asset Source tells of changes, as after a write past the Assets. */
  refreshIds(): Promise<void>;
  /** A random Asset Id no file has. */
  newId(): string;
  /** Takes where the Project's last editing session saw each id, so a copy made since is told from its original. */
  recallIds(): Promise<void>;
  /** In an editing session, gives the files their ids as it opens, then as they change. */
  startIds(): Promise<void>;
  /** The Handle of a requested reference, including released Assets. Validates as `canonical` does. */
  lookup(ref: string): Optional<AssetHandle>;
  /** Requests an inline Asset, sharing its existing request or data when already held. */
  loadInline(asset: InlineAsset): AssetHandle;
  /** Every requested Asset as `{ handle, ref }`, in allocation order. */
  entries(): readonly AssetEntry[];
  /** The canonical reference of `handle`; undefined when no Asset has it. */
  refOf(handle: AssetHandle): Optional<string>;
  /**
   * Decodes `json` as the data of an authored Asset and gives the Asset it in place of its file's,
   * requesting it if it was not; takes effect at the start of a Step under the same Handle, and
   * any later reload reads the file again.
   */
  previewJson(ref: string, json: JsonValue): Promise<AssetHandle>;
  /** The Asset Paths of the source files under `prefix`, sorted. */
  list(prefix: string): Promise<string[]>;
  /** Reads a file through the Asset Source that mounts it, the line of its Asset Id left blank. */
  read(path: string): Promise<Uint8Array>;
  /** Reads a file through the Asset Source that mounts it, its Asset Id included. */
  readRaw(path: string): Promise<Uint8Array>;
  /**
   * Moves a source file through the Asset Source that mounts both paths, a RangeError when none
   * can; its Asset Id goes with it. Reloads each Asset of the file, its `#` names included, which
   * keeps its Handle and its reference; a file without an id gives it the reference of the file
   * `to`, recorded as renamed. Also reloads the Assets the two paths feed, as a change an Asset
   * Source tells of does; resolves to the Handles it reloaded.
   */
  move(from: string, to: string): Promise<AssetHandle[]>;
  /**
   * Writes a source file through the Asset Source that mounts it, reloading the Assets it feeds as a
   * change an Asset Source tells of does; a RangeError when no Asset Source can write it. Resolves
   * to the Handles it reloaded. The file keeps its Asset Id. One without gets the id `bytes` has
   * when no file has it, else with `create`, or in an editing session, a new one.
   */
  write(
    path: string,
    bytes: Uint8Array,
    options?: { readonly create?: Optional<boolean> },
  ): Promise<AssetHandle[]>;
  /**
   * Deletes source files in order through the Asset Sources that mount them, then reloads the
   * Assets they fed as a change an Asset Source tells of does, those of the files themselves
   * failing, and gives their Handles. A RangeError, deleting none, when no Asset Source can delete
   * one; when a delete fails, the files deleted before it count as changed all the same.
   */
  remove(paths: readonly string[]): Promise<AssetHandle[]>;
  /**
   * Imports a source file with the Importer of its longest claimed file ending, through the Import
   * Cache as loading its Assets would; undefined when no Importer claims it. `settings` is absent
   * when the Import Settings cannot be read, `result` when the import failed.
   */
  importFile(file: string): Promise<
    Optional<{
      importer: Importer;
      settings?: unknown;
      result?: ImportResult;
      readChunk?: Optional<(chunkId: string) => Promise<Uint8Array>>;
      error?: string;
    }>
  >;
  /** Replaces a ready Asset's data in place, as an upload does to drop the CPU copy. */
  replace(handle: AssetHandle, data: unknown): void;
  /**
   * Reads and decodes the Asset's source again, leaving it and the Assets it refers to as they are,
   * as a new GPU device needs data an upload dropped.
   */
  reread(handle: AssetHandle): Promise<unknown>;
  /**
   * Reads an auxiliary chunk emitted alongside `handle`'s source file, emitting no AssetEvent
   * and leaving the Asset's handle state and World Hash unchanged.
   */
  readChunk(handle: AssetHandle, chunkId: string): Promise<Uint8Array>;
  /**
   * An anonymous Asset's latest data, from `create` or `replace` and before it takes effect too, as
   * its kind's inline JSON; undefined for an Asset with a source file, once released, or when its
   * kind has no `inline`.
   */
  inline(handle: AssetHandle): Optional<JsonObject>;
  /** Applies releases and finished loads in request order and returns their events. */
  apply(): { asset: AssetHandle; event: AssetEventKind }[];
  /** The loads and releases that took effect from the `since` cursor on, and the cursor after them. */
  changes(since?: number): { events: AssetChange[]; cursor: number };
  /**
   * The Asset Paths of the files added, changed or removed from the `since` cursor on, as the Asset
   * Sources told or the App wrote them, and the cursor after them.
   */
  fileChanges(since?: number): { paths: string[]; cursor: number };
  /** Stops listening to the Asset Sources' file changes. */
  dispose(): void;
}

/**
 * A request that took effect: the request of `generation` made the Asset `ref` loaded, failed,
 * reloaded or released; or the Asset was renamed to `ref` from `from`.
 */
export interface AssetChange {
  readonly ref: string;
  readonly handle: AssetHandle;
  readonly generation: number;
  readonly event: AssetEventKind | "renamed";
  readonly error?: string;
  readonly from?: string;
}

// shortcut: keeps only the newest 2k changes; a client further behind reads asset.info instead.
const CHANGES_KEPT = 2000;

/** How long files must be still before an editing session gives them ids: one may come after its Import Settings. */
const ID_QUIET_MS = 500;

/** Keeps a byte order mark, so text a file's id is put in stays as it is. */
const idText = new TextDecoder("utf-8", { ignoreBOM: true });

interface Entry {
  readonly handle: AssetHandle;
  ref: string;
  readonly kind: AssetKind;
  /** The Asset Id of its file; the entry then follows the file. */
  id: Optional<string>;
  /** Its file's Asset Path, where it is or was last; "" for an anonymous Asset or no known file. */
  file: string;
  /** Its name in the file or among the anonymous Assets, with its `#`, or "". */
  readonly name: string;
  state: AssetState;
  data: unknown;
  error: Optional<string>;
  imported: Imported;
  /** The Assets the decode of its data loaded. */
  loads: readonly AssetHandle[];
  /** Raised by every new request, so an older request's result is ignored. */
  generation: number;
  pending: boolean;
  /** An anonymous Asset's latest data, given by `create` or `replace`, until a release takes effect. */
  held: Optional<{ data: unknown }>;
  /** While a release is pending: it, and what a load undoing it restores. */
  releasing: Optional<{ request: Request; generation: number; pending: boolean }>;
  /** Whether its data is from a preview. */
  previewed: boolean;
}

interface Request {
  readonly entry: Entry;
  readonly generation: number;
  readonly reload: boolean;
  readonly release?: true;
  readonly preview?: true;
  /** The Assets its decode loaded so far. */
  readonly loads: Set<AssetHandle>;
  outcome?: { data: unknown; imported: Imported } | { error: string; imported: Imported };
}

/**
 * Whether `file` ends in `ending` after a name of its own, in any letter case, as cameras and
 * Windows write `.PNG`.
 */
export function endsIn(file: string, ending: string): boolean {
  const name = file.slice(file.lastIndexOf("/") + 1);
  return name.length > ending.length && name.toLowerCase().endsWith(ending.toLowerCase());
}

/** What claims files by their endings. */
export interface AssetClaimant {
  readonly extensions?: Optional<readonly string[]>;
}

function claimOf<T extends AssetClaimant>(
  claimants: readonly T[],
  file: string,
): Optional<readonly [ending: string, claimant: T]> {
  // Nor is a type declaration, which no module is made of, an Asset.
  if (isSidecar(file) || /\.d\.[cm]?ts$/i.test(file)) return undefined;
  return claimants
    .flatMap((c) => (c.extensions ?? []).filter((e) => endsIn(file, e)).map((e) => [e, c] as const))
    .sort(([a], [b]) => b.length - a.length)[0];
}

/** What claims files in an App with `registry`: its enabled Asset Kinds and Importers. */
export const assetClaimants = (registry: Registry): AssetClaimant[] => [
  ...enabledOf(registry, AssetKindKind),
  ...enabledOf(registry, ImporterKind),
];

/** The one of `claimants` claiming the file's longest ending; none claims a file that belongs to another. */
export const longestClaim = <T extends AssetClaimant>(
  claimants: readonly T[],
  file: string,
): Optional<T> => claimOf(claimants, file)?.[1];

/**
 * `path` up to its ending, and the ending: the longest one `claimants` claim, else from the last
 * dot of its name; that of a file that belongs to another starts with the other's.
 */
export function splitEnding(
  claimants: readonly AssetClaimant[],
  path: string,
): [stem: string, ending: string] {
  const sidecar = sidecarSuffixOf(path);
  if (sidecar !== undefined && endsIn(path, sidecar)) {
    const at = path.length - sidecar.length;
    const [stem, ending] = splitEnding(claimants, path.slice(0, at));
    return [stem, ending + path.slice(at)];
  }
  const dot = path.lastIndexOf(".");
  const ending =
    claimOf(claimants, path)?.[0].length ??
    (dot > path.lastIndexOf("/") + 1 ? path.length - dot : 0);
  return [path.slice(0, path.length - ending), path.slice(path.length - ending)];
}

/**
 * The JSON form of an Asset at `path` whose kind authors `ending` files: such a file is TOML, what
 * an Importer makes or a Scene holds inline is JSON.
 */
export function parseAsset(ending: string, path: string, bytes: Uint8Array): JsonValue {
  const text = new TextDecoder().decode(bytes);
  return !path.includes("#") && endsIn(path, ending) ? parseToml(text) : JSON.parse(text);
}

/** Enabled entries of `kind` in `registry`, unwrapped. */
export function enabledOf<T extends { id: string }>(registry: Registry, kind: Kind<T>): T[] {
  return registry
    .entries(kind)
    .filter((e) => e.enabled)
    .map((e) => e.value);
}

/** Enabled Asset Sources in `registry`, sorted longest prefix first. */
export function assetSources(registry: Registry): AssetSource[] {
  return enabledOf(registry, AssetSourceKind).sort((a, b) => b.prefix.length - a.prefix.length);
}

/** The Asset Source in `sources` (sorted longest-prefix-first) mounting `file`. */
export function mountIn(sources: readonly AssetSource[], file: string): Optional<AssetSource> {
  return sources.find((s) => file.startsWith(s.prefix));
}

/** The enabled Asset Kind claiming `file`'s longest ending; undefined when none does. */
export function authoredKindOf(registry: Registry, file: string): Optional<AssetKind> {
  return longestClaim(enabledOf(registry, AssetKindKind), file);
}

/** The file whose text holds the Asset Id of the file `path`, of the Asset Kind `kind` if one claims it. */
export const idHolderOf = (path: string, kind: Optional<AssetKind>): string =>
  kind ? (kind.code ? `${path}${assetIdSuffix}` : path) : `${path}${importSettingsSuffix}`;

export function createAssets(
  registry: Registry,
  host: {
    /** The Host's files, which hold the Import Cache and the cache of where Asset Ids were last. */
    readonly files?: HostFiles;
    readonly warn?: (message: string) => void;
    /** Whether this is an editing session, whose files without an Asset Id get one. */
    readonly assignIds?: Optional<boolean>;
    /** Fills its argument with the random bytes new Asset Ids are made of. */
    readonly random?: Optional<(bytes: Uint8Array<ArrayBuffer>) => Uint8Array>;
  } = {},
): AssetStore {
  const claimed = claimedExtensions(registry);
  const kinds = new Map(claimed.kinds.map((k) => [k.id, k]));
  const importers = claimed.importers;
  const sources = assetSources(registry);
  const authored = authoredIn(claimed.kinds);
  const holdsId = (path: string) => mayHoldAssetId(path, authored);
  const materialMappers = enabledOf(registry, MaterialMapperKind);
  const entries: Entry[] = [];
  const byRef = new Map<string, Entry>();
  const requests: Request[] = [];
  const inflight = new Set<Promise<void>>();
  const jobs: {
    importing: number;
    baking: number;
    done: number;
    failed: AssetJobs["failed"][number][];
  } = { importing: 0, baking: 0, done: 0, failed: [] };
  const changes = createFeed<AssetChange>(CHANGES_KEPT);
  const fileChanges = createFeed<string>(CHANGES_KEPT);

  const mount = (file: string): Optional<AssetSource> => mountIn(sources, file);
  /** Reads a file as it is, its Asset Id included. */
  const read = async (path: string): Promise<Uint8Array> => {
    const [file] = splitName(path);
    const source = mount(file);
    if (!source) throw new NotFoundError(`No Asset Source mounts "${file}".`);
    return source.read(file.slice(source.prefix.length));
  };
  const readFile = async (path: string): Promise<Uint8Array> => {
    const clean = assetPath(path);
    const bytes = await read(clean);
    if (!holdsId(splitName(clean)[0])) return bytes;
    const text = idText.decode(bytes);
    return assetIdOf(text) === undefined ? bytes : utf8.encode(withoutAssetId(text));
  };

  const scanned = createAssetIndex();
  let scanning = true;
  const idsOf = (source: AssetSource) =>
    [...(source.ids?.(authored) ?? [])].map(([path, id]) => [source.prefix + path, id] as const);
  /** The Asset Index, made of every Asset Source's ids when first needed. */
  const index = (): AssetIndex => {
    if (scanning) {
      scanning = false;
      scanned.set(sources.flatMap((s) => idsOf(s).filter(([path]) => mount(path) === s)));
    }
    return scanned;
  };

  const parse = (ref: string) => {
    const { kind, path } = parseAssetRef(ref);
    const k = kinds.get(kind);
    if (!k) throw new RangeError(`"${ref}" names no registered Asset Kind "${kind}".`);
    const [target, name] = splitName(path);
    if (target === "") return { kind: k, id: undefined, file: "", name, ref: `${kind}:${path}` };
    const id = isAssetId(target) ? target : index().idOf(target);
    const file = isAssetId(target)
      ? (index().pathOf(target) ?? index().lastPathOf(target) ?? "")
      : target;
    return { kind: k, id, file, name, ref: `${kind}:${id ?? target}${name}` };
  };
  /** The Asset Kind of the file's longest ending an Asset Kind claims. */
  const authoredKind = (file: string): Optional<AssetKind> => longestClaim(claimed.kinds, file);
  /** The Importer of the file's longest claimed ending. */
  const claimant = (file: string): Optional<Importer<unknown>> => longestClaim(importers, file);
  const importerOf = (kind: string, file: string): Optional<Importer<unknown>> =>
    longestClaim(
      importers.filter((i) => i.produces.includes(kind)),
      file,
    );
  const bakedVersion = (kind: string) => kinds.get(kind)?.bakedVersion ?? 0;
  /** The imports under way, by Importer and source file; the Assets of one file share its import. */
  const importing = new Map<string, ReturnType<typeof importCached>>();
  /** In-memory chunks kept only when no `host.files` Import Cache is attached. */
  const ephemeralChunks = new Map<string, Readonly<Record<string, Uint8Array>>>();
  const cacheInputs = (importer: Importer<unknown>) => ({
    importer,
    read: readFile,
    materialMappers,
    bakedVersion,
    ...(host.files && { files: host.files }),
    warn: host.warn ?? (() => {}),
  });
  const imported = (importer: Importer<unknown>, file: string) => {
    const id = `${importer.id}\0${file}`;
    let running = importing.get(id);
    if (!running) {
      const started = importCached(file, cacheInputs(importer))
        .then((res) => {
          if (!host.files && res.result.chunks) ephemeralChunks.set(file, res.result.chunks);
          return res;
        })
        .finally(() => {
          if (importing.get(id) === started) importing.delete(id);
        });
      running = started;
      importing.set(id, running);
    }
    return running;
  };
  const readFileChunk = async (
    file: string,
    importer: Optional<Importer<unknown>>,
    chunkId: string,
  ): Promise<Uint8Array> => {
    const source = mount(file);
    if (source?.readChunk) {
      const rel = `${file.slice(source.prefix.length)}#${chunkId}`;
      const bytes = await source.readChunk(rel);
      if (bytes !== undefined) return bytes;
      if (source.baked) throw new NotFoundError(`No Baked Chunk "${file}#${chunkId}".`);
    }
    const mem = ephemeralChunks.get(file)?.[chunkId];
    if (mem !== undefined) return mem.slice();
    if (host.files) {
      const cached = await readCachedChunk(file, chunkId, host.files);
      if (cached !== undefined) return cached;
    }
    if (importer) {
      const fresh = await reimportToCache(file, cacheInputs(importer));
      if (!host.files && fresh.chunks) ephemeralChunks.set(file, fresh.chunks);
      const found = fresh.chunks?.[chunkId];
      if (found !== undefined) return found.slice();
    }
    throw new NotFoundError(`No chunk "${chunkId}" for "${file}".`);
  };
  const anonymous = (entry: Entry) => entry.id === undefined && entry.file === "";
  /** The entry's Asset Path with its `#` name, or its reference's own form when no file is known. */
  const pathOf = (entry: Entry) =>
    entry.file === "" ? `${entry.id ?? ""}${entry.name}` : entry.file + entry.name;
  /** Where an entry's file is; throws when its Asset Id is in no file, or in several. */
  const fileOf = async ({ id, file }: Entry): Promise<string> => {
    if (id === undefined) return file;
    if (index().pathOf(id) === undefined) await refreshIds();
    const now = index().pathOf(id);
    if (now !== undefined) return now;
    const held = index().holdersOf(id);
    if (held.length > 1) {
      throw new Error(`Asset Id "${id}" is in ${held.map((p) => `"${p}"`).join(" and ")}.`);
    }
    const last = index().lastPathOf(id);
    throw new NotFoundError(
      `No file has Asset Id "${id}"${last === undefined ? "" : `, last seen at "${last}"`}.`,
    );
  };
  const baked = async (entry: Entry): Promise<[Uint8Array, Imported]> => {
    const file = await fileOf(entry);
    try {
      return await bakedAt(entry, file);
    } catch (e) {
      // Where no Asset Source tells of changes, the file may have moved since the index was made.
      if (entry.id === undefined || (e as Optional<Error>)?.name !== "NotFoundError") throw e;
      await refreshIds();
      const now = await fileOf(entry);
      if (now === file) throw e;
      return bakedAt(entry, now);
    }
  };
  const bakedAt = async (entry: Entry, file: string): Promise<[Uint8Array, Imported]> => {
    if (anonymous(entry))
      throw new Error("An anonymous Asset has no source file; create gives it its data.");
    const name = entry.name.slice(1);
    const owner = authoredKind(file);
    if (owner && owner !== entry.kind) {
      throw new Error(`"${file}" is an Asset of kind "${owner.id}", not "${entry.kind.id}".`);
    }
    const source = mount(file);
    if (source?.baked)
      return [await source.read(file.slice(source.prefix.length) + entry.name), {}];
    const importer = importerOf(entry.kind.id, file);
    if (!importer) return [await readFile(file), {}];
    const { result, cached } = await imported(importer, file);
    const data = Object.hasOwn(result.assets, name) && result.assets[name];
    if (!data) {
      const made = Object.keys(result.assets).filter((n) => n !== "");
      const names = made.length === 0 ? "" : `; it made ${made.map((n) => `"#${n}"`).join(", ")}`;
      throw new Error(`Importer "${importer.id}" made no Asset "${file}${entry.name}"${names}.`);
    }
    return [
      data,
      {
        importer: `${importer.id}@${importer.version}`,
        settings: result.settings as JsonValue,
        dependencies: [...result.reads],
        subAssets: Object.keys(result.assets).filter((n) => n !== ""),
        ...(result.warnings.length > 0 && { warnings: [...result.warnings] }),
        ...(cached && { cached: true as const }),
      },
    ];
  };
  const makeContext = (
    path: () => string,
    onLoad?: (handle: AssetHandle) => void,
    onWarn?: (message: string) => void,
  ): AssetContext => ({
    get path() {
      return path();
    },
    load: (ref) => {
      const handle = store.load(ref);
      onLoad?.(handle);
      return handle;
    },
    loadInline: (kind, json) => {
      const handle = store.loadInline(decodeInlineAsset(registry, store.canonical, kind, json));
      onLoad?.(handle);
      return handle;
    },
    warn: onWarn ?? (() => {}),
    registry,
  });
  const request = (
    entry: Entry,
    reload: boolean,
    held?: {
      readonly data: unknown;
      readonly loads?: readonly string[];
      readonly handles?: ReadonlySet<AssetHandle>;
    },
    preview?: true,
  ): void => {
    entry.generation++;
    entry.pending = true;
    entry.releasing = undefined;
    if (entry.state === "released") entry.state = "loading";
    const r: Request = {
      entry,
      generation: entry.generation,
      reload,
      ...(preview && { preview }),
      loads: new Set(held?.handles),
    };
    requests.push(r);
    for (const ref of held?.loads ?? []) r.loads.add(store.load(ref));
    const warnings: string[] = [];
    const ctx = held
      ? undefined
      : makeContext(
          () => pathOf(entry),
          (handle) => void r.loads.add(handle),
          (message) => void warnings.push(message),
        );
    if (jobs.importing + jobs.baking === 0) jobs.failed = [];
    jobs.importing++;
    let phase: "importing" | "baking" = "importing";
    const done: Promise<void> = (async () => {
      try {
        const [bytes, imported] = held ? [undefined, {}] : await baked(entry);
        jobs.importing--;
        jobs.baking++;
        phase = "baking";
        const data = bytes ? await entry.kind.decode(bytes, ctx as AssetContext) : held?.data;
        warnings.unshift(...(imported.warnings ?? []));
        r.outcome = { data, imported: { ...imported, ...(warnings.length > 0 && { warnings }) } };
      } catch (e) {
        const importer = importerOf(entry.kind.id, entry.file);
        const error = e instanceof Error ? e.message : String(e);
        r.outcome = {
          error,
          imported: importer ? { importer: `${importer.id}@${importer.version}` } : {},
        };
        jobs.failed.push({ path: pathOf(entry), error });
      } finally {
        jobs[phase]--;
        jobs.done = jobs.importing + jobs.baking === 0 ? 0 : jobs.done + 1;
      }
    })().then(() => {
      inflight.delete(done);
    });
    inflight.add(done);
  };
  const bind = (ref: string, creating = false): [Entry, boolean] => {
    const { kind, id, file, name, ref: canonical } = parse(ref);
    const found = byRef.get(canonical);
    if (found) return [found, false];
    const entry: Entry = {
      handle: entries.length + 1,
      ref: canonical,
      kind,
      id,
      file,
      name,
      state: "loading",
      data: undefined,
      error: undefined,
      imported: {},
      loads: [],
      generation: 0,
      pending: false,
      held: undefined,
      releasing: undefined,
      previewed: false,
    };
    if (anonymous(entry) && !creating) {
      throw new RangeError(`No anonymous Asset "${canonical}" was created.`);
    }
    entries.push(entry);
    byRef.set(canonical, entry);
    return [entry, true];
  };
  /**
   * Files added, changed or removed, by Asset Path: reloads, in Handle order, each requested Asset
   * whose source file, Import Settings or import's reads are among them, except those `reloaded`,
   * and gives the Handles it reloaded.
   */
  const touched = (paths: readonly string[], reloaded = new Set<Entry>()): AssetHandle[] => {
    for (const path of paths) fileChanges.push(path);
    const changed = new Set(paths);
    const handles: AssetHandle[] = [];
    // Imports under way may have read the old bytes; later requests import afresh.
    importing.clear();
    for (const p of paths) ephemeralChunks.delete(p);
    for (const entry of entries) {
      if (anonymous(entry) || entry.releasing || entry.state === "released") continue;
      if (reloaded.has(entry)) continue;
      const { file } = entry;
      if (
        changed.has(file) ||
        changed.has(`${file}${importSettingsSuffix}`) ||
        entry.imported.dependencies?.some((d) => changed.has(d))
      ) {
        again(entry);
        handles.push(entry.handle);
      }
    }
    return handles;
  };
  /** Whether the entry is requested, with no release pending. */
  const inUse = (entry: Entry) => !entry.releasing && (entry.state !== "released" || entry.pending);
  /** Requests the entry's data anew. */
  const again = (entry: Entry) =>
    request(entry, entry.state === "ready" || entry.state === "failed");
  /**
   * Brings the entries in line with the Asset Index: one whose file has got an id takes the reference
   * by it, and one whose file is elsewhere now follows it and is requested anew. Gives the latter.
   */
  const followIds = (): Set<Entry> => {
    const moved = new Set<Entry>();
    for (const entry of entries) {
      if (anonymous(entry)) continue;
      if (entry.id === undefined) {
        const id = index().idOf(entry.file);
        if (id === undefined) continue;
        const from = entry.ref;
        entry.id = id;
        entry.ref = `${entry.kind.id}:${id}${entry.name}`;
        byRef.delete(from);
        // One requested by the id before its file came keeps it; this one goes on beside it.
        if (!byRef.has(entry.ref)) byRef.set(entry.ref, entry);
        const { ref, handle, generation } = entry;
        changes.push({ ref, handle, generation, event: "renamed", from });
        continue;
      }
      const file = index().pathOf(entry.id);
      if (file === undefined || file === entry.file) continue;
      entry.file = file;
      // Imported data may hold its own path, like a model's Scene its Materials' references.
      if (inUse(entry)) {
        again(entry);
        moved.add(entry);
      }
    }
    return moved;
  };
  /** What the App's own writes, moves and deletes left at each path, until a change told of it is checked. */
  const own = new Map<string, string>();
  const ABSENT = "absent";
  const fingerprint = (bytes: Uint8Array) => {
    const h = createHasher();
    h.bytes(bytes);
    return h.digest();
  };
  /** Records what `act` leaves at each path, forgetting it when `act` fails. */
  const owning = async (left: [string, string][], act: () => Optional<Promise<void>>) => {
    for (const [path, what] of left) own.set(path, what);
    try {
      await act();
    } catch (e) {
      for (const [path, what] of left) if (own.get(path) === what) own.delete(path);
      throw e;
    }
  };
  /** The Asset Id in the text of what holds the file's, as it is now. */
  const idNow = async (file: string): Promise<Optional<string>> => {
    for (const path of [...sidecarSuffixes.map((suffix) => file + suffix), file]) {
      if (!holdsId(path)) continue;
      const bytes = await read(path).catch(() => undefined);
      const id = bytes && assetIdOf(idText.decode(bytes));
      if (id !== undefined) return id;
    }
    return undefined;
  };
  /** Reads the ids of files told of as changed, and of those that had one of them before. */
  const readIds = async (paths: readonly string[]): Promise<Set<Entry>> => {
    const files = new Set(paths.filter((p) => holdsId(p) && mount(p)?.ids).map(idFileOf));
    if (files.size === 0) return new Set();
    const now = new Map<string, Optional<string>>();
    for (const file of files) now.set(file, await idNow(file));
    // A move may be told of by its new path first: what still holds the id there tells it from a copy.
    for (const id of [...now.values()]) {
      for (const other of id === undefined ? [] : index().holdersOf(id)) {
        if (!now.has(other)) now.set(other, await idNow(other));
      }
    }
    index().set(now);
    return followIds();
  };
  /** A change an Asset Source told of; a path still as the App's own change left it is its echo, skipped. */
  const told = (paths: readonly string[]): void => {
    tend();
    const mine = paths.filter((p) => own.has(p));
    if (mine.length === 0 && !paths.some((p) => holdsId(p) && mount(p)?.ids)) {
      touched(paths);
      return;
    }
    const checked: Promise<void> = (async () => {
      const echoes = new Set<string>();
      await Promise.all(
        mine.map(async (path) => {
          const was = own.get(path);
          const now = await read(path).then(fingerprint, (e) =>
            (e as Optional<Error>)?.name === "NotFoundError" ? ABSENT : undefined,
          );
          // Each record is used once; one a newer change made stays for its own echo.
          if (own.get(path) === was) own.delete(path);
          if (now === was) echoes.add(path);
        }),
      );
      const changed = paths.filter((p) => !echoes.has(p));
      const moved = await readIds(changed);
      if (changed.length > 0) touched(changed, moved);
    })().then(() => void inflight.delete(checked));
    inflight.add(checked);
  };

  const rescan = (): void => {
    const changed = new Map<string, Optional<string>>();
    for (const s of sources) {
      if (!s.ids || s.watch || s.baked) continue;
      const now = new Map(idsOf(s));
      const held = new Map([...index().held()].filter(([path]) => mount(path) === s));
      for (const path of held.keys()) if (!now.has(path)) changed.set(path, undefined);
      for (const [path, id] of now) {
        if (mount(path) === s && held.get(path) !== id) changed.set(path, id);
      }
    }
    if (changed.size === 0) return;
    index().set(changed);
    const moved = followIds();
    touched([...changed.keys()], moved);
    tend();
  };
  let refreshing: Optional<Promise<void>>;
  /** Looks at the files once for all requests made at once, as by many Assets whose id no file has. */
  const refreshIds = (): Promise<void> => {
    refreshing ??= Promise.resolve().then(() => {
      refreshing = undefined;
      rescan();
    });
    return refreshing;
  };
  /** Looks again which file has which id when what the file's id is in was changed past the Assets. */
  const lookAgain = async (file: string): Promise<void> => {
    if ((await idNow(file)) === index().heldBy(file)) return;
    if (!mount(file)?.watch) await refreshIds();
    else await readIds([holdsId(file) ? file : idHolderOf(file, authoredKind(file))]);
  };
  const takesId = (path: string): boolean =>
    mount(path)?.ids !== undefined &&
    !path.startsWith("@") &&
    !path.split("/").slice(0, -1).some(isPassedOver) &&
    (authoredKind(path) ?? claimant(path)) !== undefined;
  /** The file whose text holds the Asset Id of the file `path`; undefined for one that gets none. */
  const idHolder = (path: string): Optional<string> => {
    if (!takesId(path) || !mount(path)?.write) return undefined;
    return idHolderOf(path, authoredKind(path));
  };
  const listFiles = async (prefix: string): Promise<string[]> => {
    const lists = await Promise.all(
      sources.map(async (s) => (await s.list?.())?.map((path) => s.prefix + path) ?? []),
    );
    // A source's file under a longer prefix than its own is shadowed by that prefix's source.
    return lists
      .flatMap((paths, i) => paths.filter((p) => p.startsWith(prefix) && mount(p) === sources[i]))
      .sort();
  };
  /** Writes a file as it is given; the caller keeps the Asset Index. */
  const writeAs = async (path: string, bytes: Uint8Array): Promise<void> => {
    const source = mount(path);
    if (!source?.write) throw new RangeError(`No writable Asset Source mounts "${path}".`);
    await owning([[path, fingerprint(bytes)]], () =>
      source.write?.(path.slice(source.prefix.length), bytes),
    );
  };
  let seen: Optional<string>;
  /** Takes what the cache tells of where ids were last, once. */
  const recallIds = async (): Promise<void> => {
    if (seen !== undefined) return;
    index();
    const bytes = await host.files?.read(assetIdsSeenFile).catch(() => undefined);
    seen = bytes ? new TextDecoder().decode(bytes) : "";
    scanned.recall(seen);
    followIds();
  };
  /** One after another, so none reads what another is about to write. */
  let assigning: Promise<unknown> = Promise.resolve();
  const assign = (options?: AssignIdsOptions): Promise<AssignIdsResult> => {
    const run = assigning.then(async () => {
      await recallIds();
      await refreshIds();
      const changed: string[] = [];
      const result = await assignIds(
        {
          index: index(),
          files: await listFiles(""),
          holder: idHolder,
          readRaw: read,
          async write(path, id, text) {
            const at = idHolder(path) as string;
            await writeAs(at, utf8.encode(text));
            index().set([[path, id]]);
            changed.push(at);
          },
          ...(host.random && { random: host.random }),
        },
        options,
      );
      const given = new Set(options?.dryRun ? [] : result.assigned.map((a) => a.id));
      const waiting = entries.filter((e) => e.id !== undefined && given.has(e.id));
      const moved = followIds();
      // Requested by the id while no file had it.
      for (const e of waiting) if (!moved.has(e) && inUse(e)) again(e);
      // An id is no part of what a file makes, so only the copies' own references change Assets.
      const copies = new Set(result.assigned.flatMap((a) => (a.copyOf ? [a.path] : [])));
      if (!options?.dryRun) {
        for (const path of changed) if (!copies.has(idFileOf(path))) fileChanges.push(path);
        touched(changed.filter((path) => copies.has(idFileOf(path))));
      }
      return result;
    });
    assigning = run.catch(() => {});
    return run;
  };
  /** What this editing session said of ids already. */
  const said = new Set<string>();
  const say = (message: string) => {
    if (!said.has(message)) host.warn?.(message);
    said.add(message);
  };
  /** Gives the files of an editing session their ids, telling of what it could not settle. */
  const tendIds = async (): Promise<void> => {
    const { assigned, problems } = await assign();
    for (const { path, id, copyOf, restored } of assigned) {
      if (copyOf)
        say(`"${path}" is a copy of "${copyOf}", so it got an Asset Id of its own, "${id}".`);
      if (restored) say(`"${path}" lost its Asset Id, so it got it again: "${id}".`);
    }
    for (const { path, problem } of problems) say(`"${path}" ${problem}.`);
    const text = index().seenText();
    if (text === seen || !host.files) return;
    seen = text;
    await host.files
      .write(assetIdsSeenFile, utf8.encode(text))
      .catch((e) => say(`"${assetIdsSeenFile}" could not be written: ${(e as Error).message}`));
  };
  let tending: Optional<ReturnType<typeof setTimeout>>;
  let disposed = false;
  /** In an editing session, gives files their ids once they have been still for a while. */
  const tend = (): void => {
    if (!host.assignIds || disposed) return;
    clearTimeout(tending);
    tending = setTimeout(() => {
      void tendIds().catch((e) => say(`Asset Ids could not be given: ${(e as Error).message}`));
    }, ID_QUIET_MS);
    // A Node Host's timer keeps no process alive.
    (tending as { unref?: () => void }).unref?.();
  };
  const unwatch = sources.flatMap((s) =>
    s.watch ? [s.watch((paths) => told(paths.map((p) => s.prefix + p)))] : [],
  );
  const entryOf = (handle: AssetHandle): Entry => {
    const entry = entries[handle - 1];
    if (!entry) throw new RangeError(`No Asset has Handle ${handle}.`);
    return entry;
  };

  const store: AssetStore = {
    loadInline({ ref, data, loads }) {
      const entry = byRef.get(ref);
      if (!entry || (!entry.pending && (entry.state === "released" || entry.state === "failed"))) {
        return store.create(ref, data, loads);
      }
      return store.load(ref);
    },
    load(ref) {
      const [entry, fresh] = bind(ref);
      if (entry.releasing) {
        // Undoes the pending release: the Asset stays as it was, its request included.
        const { request: r, generation, pending } = entry.releasing;
        requests.splice(requests.indexOf(r), 1);
        Object.assign(entry, { generation, pending, releasing: undefined });
      } else if (fresh || entry.state === "released") request(entry, false);
      return entry.handle;
    },
    reload(ref) {
      const [entry] = bind(ref);
      request(entry, entry.state === "ready" || entry.state === "failed");
      return entry.handle;
    },
    create(ref, data, loads = []) {
      const { id, file } = parse(ref);
      if (id !== undefined || file !== "") {
        throw new RangeError(
          `"${ref}" names a source file; an anonymous Asset is "<Asset Kind>:#<name>".`,
        );
      }
      const [entry] = bind(ref, true);
      entry.held = { data };
      request(entry, entry.state === "ready" || entry.state === "failed", { data, loads });
      return entry.handle;
    },
    async previewJson(ref, json) {
      const { kind, file, name, ref: canonical } = parse(ref);
      if (name !== "" || authoredKind(file) !== kind || !kind.author) {
        throw new RangeError(
          `"${ref}" names no authored Asset: a file its Asset Kind claims and writes.`,
        );
      }
      if (typeof json !== "object" || json === null || Array.isArray(json)) {
        throw new TypeError("must be an object");
      }
      const loads = new Set<AssetHandle>();
      const data = await kind.decode(
        kind.author(json, registry),
        makeContext(
          () => file,
          (handle) => void loads.add(handle),
        ),
      );
      const [entry] = bind(canonical);
      const reload = entry.state === "ready" || entry.state === "failed";
      request(entry, reload, { data, handles: loads }, true);
      return entry.handle;
    },
    release(ref) {
      const entry = byRef.get(parse(ref).ref);
      if (!entry || entry.releasing || (entry.state === "released" && !entry.pending)) return;
      const { generation, pending } = entry;
      const r: Request = {
        entry,
        generation: generation + 1,
        reload: false,
        release: true,
        loads: new Set(),
      };
      Object.assign(entry, {
        generation: r.generation,
        pending: true,
        releasing: { request: r, generation, pending },
      });
      requests.push(r);
    },
    async settled() {
      while (inflight.size > 0) await Promise.all(inflight);
    },
    jobs: () => ({ ...jobs, failed: [...jobs.failed] }),
    info(handle) {
      const entry = entryOf(handle);
      const { ref, id, file, name, state, generation, pending, error, imported, previewed } = entry;
      return {
        ref,
        ...(file !== "" && { path: file + name }),
        ...(id !== undefined && { id }),
        state,
        generation,
        pending,
        ...(error !== undefined && { error }),
        ...imported,
        ...(previewed && { previewed: true as const }),
      };
    },
    get: (handle) => entryOf(handle).data,
    dependsOn: (handle) => entryOf(handle).loads,
    replace(handle, data) {
      const entry = entryOf(handle);
      entry.data = data;
      if (entry.held) entry.held = { data };
    },
    inline(handle) {
      const { held, kind } = entryOf(handle);
      const json = held && kind.inline?.(held.data, registry);
      return json && withCanonicalRefs(json, store.canonical);
    },
    async reread(handle) {
      const entry = entryOf(handle);
      // An anonymous Asset has no source; its data is what it holds.
      if (anonymous(entry)) return entry.data;
      // shortcut: a previewed Asset rereads its file, not the preview; hold the preview's data if a lost device must keep it.
      const [bytes] = await baked(entry);
      // The Assets it refers to are requested only if they never were: one released stays so.
      const ctx = makeContext(() => pathOf(entry));
      return entry.kind.decode(bytes, {
        ...ctx,
        path: ctx.path,
        load: (ref) => store.lookup(ref) ?? ctx.load(ref),
        loadInline(kind, json) {
          const inline = decodeInlineAsset(registry, store.canonical, kind, json);
          return store.lookup(inline.ref) ?? store.loadInline(inline);
        },
      });
    },
    async readChunk(handle, chunkId) {
      const entry = entryOf(handle);
      if (anonymous(entry)) {
        throw new NotFoundError(`Anonymous Asset "${entry.ref}" has no chunks.`);
      }
      const file = await fileOf(entry);
      return readFileChunk(file, importerOf(entry.kind.id, file), chunkId);
    },
    canonical: (ref) => parse(ref).ref,
    fileOf(target) {
      const path = target.includes(":") ? parseAssetRef(target).path : assetPath(target);
      const [file] = splitName(path);
      return isAssetId(file) ? index().pathOf(file) : file;
    },
    ids: {
      idOf: (path) => index().idOf(path),
      pathOf: (id) => index().pathOf(id),
      holdersOf: (id) => index().holdersOf(id),
      duplicates: () => index().duplicates(),
      lastPathOf: (id) => index().lastPathOf(id),
      knows: (id) => index().knows(id),
    },
    takesId,
    assignIds: assign,
    recallIds,
    startIds: () => (host.assignIds ? tendIds() : Promise.resolve()),
    refreshIds,
    newId: () => newAssetId((id) => index().knows(id), host.random),
    lookup: (ref) => byRef.get(parse(ref).ref)?.handle,
    entries: () => entries.map(({ handle, ref }) => ({ handle, ref })),
    refOf: (handle) => entries[handle - 1]?.ref,
    async importFile(file) {
      const importer = claimant(file);
      if (!importer) return undefined;
      const settings = await importSettings(importer, file, readFile).catch(() => undefined);
      try {
        const { result } = await imported(importer, file);
        return {
          importer,
          settings,
          result,
          readChunk: (chunkId: string) => readFileChunk(file, importer, chunkId),
        };
      } catch (e) {
        return { importer, settings, error: e instanceof Error ? e.message : String(e) };
      }
    },
    async list(prefix) {
      await refreshIds();
      const files = await listFiles(prefix);
      if (host.assignIds && files.some((p) => idHolder(p) && index().heldBy(p) === undefined))
        tend();
      return files;
    },
    read: readFile,
    readRaw: (path) => read(assetPath(path)),
    async move(from, to) {
      const source = mount(from);
      if (!source?.move || mount(to) !== source) {
        throw new RangeError(`No Asset Source can move "${from}" to "${to}".`);
      }
      // Unread, what lands at `to` is unknown: no fingerprint matches it, so its echo reloads.
      const moving = await read(from).then(fingerprint, () => "unread");
      await owning(
        [
          [from, ABSENT],
          [to, moving],
        ],
        () => source.move?.(from.slice(source.prefix.length), to.slice(source.prefix.length)),
      );
      index();
      // The id goes with the file, and with its Import Settings should they move alone.
      const [was, now] = [idFileOf(from), idFileOf(to)];
      const id = index().heldBy(was);
      if (id !== undefined) {
        index().set([
          [was, undefined],
          [now, id],
        ]);
      }
      const renamed = followIds();
      for (const entry of entries) {
        if (entry.file !== from || anonymous(entry)) continue;
        entry.file = to;
        if (entry.id === undefined) {
          const old = entry.ref;
          entry.ref = `${entry.kind.id}:${to}${entry.name}`;
          byRef.delete(old);
          byRef.set(entry.ref, entry);
          const { ref, handle, generation } = entry;
          changes.push({ ref, handle, generation, event: "renamed", from: old });
        }
        // Imported data may hold its own path, like a model's Scene its Materials' references.
        if (inUse(entry)) {
          again(entry);
          renamed.add(entry);
        }
      }
      tend();
      return [...[...renamed].map((e) => e.handle), ...touched([from, to], renamed)];
    },
    async write(path, bytes, { create } = {}) {
      const source = mount(path);
      if (!source?.write) throw new RangeError(`No writable Asset Source mounts "${path}".`);
      if (!source.ids) {
        await writeAs(path, bytes);
        return touched([path]);
      }
      const owner = idFileOf(path);
      await lookAgain(owner);
      const held = index().heldBy(owner);
      const claimed = idHolder(owner);
      const fresh = create || host.assignIds;
      const free = (id: Optional<string>) =>
        id !== undefined && index().holdersOf(id).length === 0 ? id : undefined;
      /** The id the file had before its line was. */
      const lost = () => (create ? undefined : free(index().lostAt(owner)));
      if (!holdsId(path)) {
        // Its id is in a file beside it, written first so a source file imports with its Import Settings.
        const written = [path];
        if (held === undefined && fresh && claimed !== undefined && claimed !== path) {
          const text = await read(claimed).then(
            (b) => idText.decode(b),
            () => "",
          );
          // One that cannot take an id is told of as files get theirs.
          if (!idProblem(text)) {
            const id = lost() ?? store.newId();
            await writeAs(claimed, utf8.encode(withAssetId(text, id)));
            index().set([[path, id]]);
            written.push(claimed);
          }
        }
        await writeAs(path, bytes);
        followIds();
        tend();
        return touched(written);
      }
      const text = idText.decode(bytes);
      const given = assetIdOf(text);
      const bad = held !== undefined || claimed !== undefined ? idProblem(text) : undefined;
      if (bad?.why === "id") throw new Error(`"${path}" would be a file that ${bad.problem}.`);
      const id =
        held ??
        free(given) ??
        (claimed === undefined ? undefined : (lost() ?? (fresh ? store.newId() : undefined)));
      const next =
        id === given || bad?.why === "conflict"
          ? text
          : id === undefined
            ? withoutAssetId(text)
            : withAssetId(text, id);
      await writeAs(path, next === text ? bytes : utf8.encode(next));
      index().set([[owner, assetIdOf(next)]]);
      const moved = followIds();
      tend();
      return [...[...moved].map((e) => e.handle), ...touched([path], moved)];
    },
    async remove(paths) {
      const unmounted = paths.find((p) => !mount(p)?.remove);
      if (unmounted !== undefined) {
        throw new RangeError(`No Asset Source can delete "${unmounted}".`);
      }
      const done: string[] = [];
      index();
      const gone = () => {
        index().set(done.filter(holdsId).map((p) => [idFileOf(p), undefined] as const));
        tend();
      };
      try {
        for (const path of paths) {
          const source = mount(path) as AssetSource;
          await owning([[path, ABSENT]], () => source.remove?.(path.slice(source.prefix.length)));
          done.push(path);
        }
      } catch (e) {
        gone();
        if (done.length > 0) touched(done);
        throw e;
      }
      gone();
      return touched(done);
    },
    apply() {
      const events: ReturnType<AssetStore["apply"]> = [];
      let kept = 0;
      for (const r of requests) {
        const { entry, outcome } = r;
        // A newer request, or a release, supersedes this one.
        if (r.generation !== entry.generation) continue;
        if (!outcome && !r.release) {
          requests[kept++] = r;
          continue;
        }
        entry.pending = false;
        entry.previewed = r.preview === true;
        if (r.release) {
          Object.assign(entry, {
            state: "released",
            data: undefined,
            error: undefined,
            imported: {},
            loads: [],
            held: undefined,
            releasing: undefined,
          });
          events.push({ asset: entry.handle, event: "released" });
        } else if (outcome && "error" in outcome) {
          Object.assign(entry, {
            state: "failed",
            data: undefined,
            error: outcome.error,
            imported: outcome.imported,
            loads: [],
          });
          events.push({ asset: entry.handle, event: "failed" });
        } else if (outcome) {
          const { data, imported } = outcome;
          Object.assign(entry, {
            state: "ready",
            data,
            error: undefined,
            imported,
            loads: [...r.loads],
          });
          events.push({ asset: entry.handle, event: r.reload ? "reloaded" : "loaded" });
        }
        const { ref, handle, generation, error } = entry;
        const event = (events.at(-1) as (typeof events)[number]).event;
        changes.push({ ref, handle, generation, event, ...(error !== undefined && { error }) });
      }
      requests.length = kept;
      return events;
    },
    changes(since) {
      const { records, cursor } = changes.read(since);
      return { events: records, cursor };
    },
    fileChanges(since) {
      const { records, cursor } = fileChanges.read(since);
      return { paths: records, cursor };
    },
    dispose() {
      disposed = true;
      clearTimeout(tending);
      for (const stop of unwatch.splice(0)) stop();
    },
  };
  return store;
}

/** Holds the App's Assets; not state, so the World Hash and Scenes leave it out. */
export const AssetsResource: ObjectResource<AssetStore> = defineObjectResource<AssetStore>(
  "icicle.Assets",
  { state: false },
);

/**
 * Runs first in each Step: releases and finished loads take effect, in request order, and so do
 * the Pages' copies of the data of Asset Kinds with `encode`. Exclusive, so no System reads those
 * copies meanwhile and Task Pool Workers learn where the new ones are.
 */
export const applyAssetLoads: PlacedSystem = defineSystem({
  id: "icicle.applyAssetLoads",
  on: First,
  params: {
    assets: resMut(AssetsResource),
    events: writeMessages(AssetEvent),
    log: logger(),
    w: world(),
  },
  run({ assets, events, log, w }) {
    const applied = assets.apply();
    if (applied.length === 0) return;
    const { registry, assetData } = w as WorldData;
    const encoders = new Map<string, (data: unknown) => Uint8Array>();
    for (const k of registry.entries(AssetKindKind)) {
      if (k.enabled && k.value.encode) encoders.set(k.id, k.value.encode);
    }
    for (const e of applied) {
      events.write(e);
      if (encoders.size > 0) {
        const ref = assets.info(e.asset).ref;
        const id = ref.slice(0, ref.indexOf(":"));
        const encode = encoders.get(id);
        if (encode) {
          const ready = e.event === "loaded" || e.event === "reloaded";
          assetData.set(e.asset, id, ready ? encode(assets.get(e.asset)) : undefined);
        }
      }
      if (e.event !== "failed") continue;
      const {
        ref,
        path = ref.slice(ref.indexOf(":") + 1),
        id,
        importer,
        error = "",
      } = assets.info(e.asset);
      const named = id === undefined ? `"${ref}"` : `"${ref}" ("${path}")`;
      log.error(`Asset ${named} failed to load: ${error}`, {
        ref,
        path,
        ...(id !== undefined && { id }),
        ...(importer !== undefined && { importer }),
        error,
      });
    }
  },
});
