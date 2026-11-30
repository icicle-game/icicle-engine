import type { Nullable, Optional } from "@icicle-engine/types";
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
   * Endings of this kind's authored TOML files, in any letter case; such a file is an Asset of this
   * kind. `.<word>.toml` for a kind of the engine, `.<namespace>.<word>.toml` for any other, the
   * namespace being its id's first part.
   */
  readonly extensions?: readonly string[];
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

/** The form an Asset Kind's authored endings have, and what matches it. */
function endingForm(id: string): [form: string, pattern: RegExp] {
  const namespace = id.split(".", 1)[0] as string;
  const prefix = namespace === "icicle" ? "." : `.${namespace}.`;
  const word = "(?!import\\.)[a-z][a-z0-9]*(-[a-z0-9]+)*";
  return [`${prefix}<word>.toml`, new RegExp(`^${prefix.replaceAll(".", "\\.")}${word}\\.toml$`)];
}

/**
 * The enabled Asset Kinds and Importers; throws AppBuildError when two of them claim one extension,
 * or an Asset Kind claims one not of its form.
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
    const [form, pattern] = endingForm(id);
    for (const ext of value.extensions ?? []) {
      if (pattern.test(ext)) continue;
      issues.push({
        code: "asset/ending-form",
        kind: AssetKindKind.id,
        id,
        plugins: [plugin],
        message: `Asset Kind "${id}" (Plugin "${plugin}") claims "${ext}", but its authored files must end in "${form}", like "${form.replace("<word>", "level")}".`,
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
  const data = found.decode(utf8.encode(JSON.stringify(json)), {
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

/**
 * The canonical form of an Asset Path: `.` and empty segments dropped. Throws for `..`, `:`, `"`,
 * control characters, backslashes, absolute and empty paths.
 */
export function assetPath(path: string): string {
  const hash = path.indexOf("#");
  const file = hash < 0 ? path : path.slice(0, hash);
  const name = hash < 0 ? "" : path.slice(hash);
  const bad = (why: string) => new RangeError(`Asset Path "${path}" ${why}.`);
  if (path.includes("\\")) throw bad("must use forward slashes");
  if (path.includes(":")) throw bad('cannot contain ":"');
  // Engine text formats hold references as strings with nothing escaped, so asset moves can rewrite them in place.
  // biome-ignore lint/suspicious/noControlCharactersInRegex: control characters are what it rejects
  if (/["\u0000-\u001f\u007f]/.test(path)) throw bad('cannot contain "\\"" or control characters');
  if (file.startsWith("/")) throw bad("must be relative");
  const segments = file.split("/").filter((s) => s !== "" && s !== ".");
  if (segments.includes("..")) throw bad('cannot contain ".."');
  if (segments.length === 0) throw bad("names no file");
  if (name === "#" || name.indexOf("#", 1) > 0) throw bad('needs one name after "#"');
  return segments.join("/") + name;
}

/**
 * Splits `"<Asset Kind>:<Asset Path>"`, canonicalizing the path; an anonymous Asset's path is
 * `#<name>`, with no source file.
 */
export function parseAssetRef(ref: string): { readonly kind: string; readonly path: string } {
  const colon = ref.indexOf(":");
  if (colon < 1) throw new RangeError(`"${ref}" is not "<Asset Kind>:<Asset Path>".`);
  const kind = ref.slice(0, colon);
  const path = ref.slice(colon + 1);
  // An anonymous name is checked as the name after a file would be.
  if (path.startsWith("#")) return { kind, path: assetPath(`_${path}`).slice(1) };
  return { kind, path: assetPath(path) };
}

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
  readonly assets: Readonly<Record<string, string>>;
  /** Auxiliary baked chunks indexed by `"<sourceFile>#<chunkId>" -> "<sha256>.bin"`. */
  readonly chunks?: Optional<Readonly<Record<string, string>>>;
}

function parseAssetManifestFull(text: string): {
  readonly assets: AssetManifest["assets"];
  readonly chunks: Readonly<Record<string, string>>;
} {
  const json = JSON.parse(text) as Nullable<AssetManifest>;
  if (json?.format !== "icicle.assetManifest@1" || typeof json.assets !== "object") {
    throw new Error('The Asset Manifest is not "icicle.assetManifest@1".');
  }
  return {
    assets: json.assets,
    chunks: json.chunks && typeof json.chunks === "object" ? json.chunks : {},
  };
}

/** The files of an Asset Manifest's text by Asset Path; throws when it is not an "icicle.assetManifest@1". */
export function parseAssetManifest(text: string): AssetManifest["assets"] {
  return parseAssetManifestFull(text).assets;
}

/**
 * A baked Asset Source mounted at the root, serving what `icicle bake` wrote: `read` reads a file
 * of that output by its name, `manifest.json` first.
 */
export function bakedAssetSource(
  id: string,
  read: (file: string) => Promise<Uint8Array>,
): DefinedAssetSource {
  let manifest: Optional<
    Promise<{
      readonly assets: AssetManifest["assets"];
      readonly chunks: Readonly<Record<string, string>>;
    }>
  >;
  const load = () =>
    (manifest ??= read("manifest.json").then((bytes) =>
      parseAssetManifestFull(new TextDecoder().decode(bytes)),
    ));
  return defineAssetSource({
    id,
    prefix: "",
    baked: true,
    async read(path) {
      const { assets } = await load();
      if (!Object.hasOwn(assets, path)) throw new NotFoundError(`No Baked Data for "${path}".`);
      return read(assets[path] as string);
    },
    async readChunk(path) {
      const { chunks } = await load();
      if (!Object.hasOwn(chunks, path)) return undefined;
      return read(chunks[path] as string);
    },
    list: async () => Object.keys((await load()).assets).filter((p) => !p.includes("#")),
  });
}

export interface AssetInfo {
  /** The canonical reference string. */
  readonly ref: string;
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
  /** Validates a reference against the registered Asset Kinds and returns its canonical form. */
  canonical(ref: string): string;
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
  /** Reads a file through the Asset Source that mounts it. */
  read(path: string): Promise<Uint8Array>;
  /**
   * Moves a source file through the Asset Source that mounts both paths, a RangeError when none
   * can; then gives each Asset of the file `from`, its `#` names included, the reference of the
   * file `to`, keeping its Handle and data, records it as renamed, and reloads it, and reloads the
   * Assets the two paths feed as a change an Asset Source tells of does; resolves to the Handles it
   * reloaded.
   */
  move(from: string, to: string): Promise<AssetHandle[]>;
  /**
   * Writes a source file through the Asset Source that mounts it, reloading the Assets it feeds as a
   * change an Asset Source tells of does; a RangeError when no Asset Source can write it. Resolves
   * to the Handles it reloaded.
   */
  write(path: string, bytes: Uint8Array): Promise<AssetHandle[]>;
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

interface Entry {
  readonly handle: AssetHandle;
  ref: string;
  readonly kind: AssetKind;
  path: string;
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
  // Import Settings are no Asset of their own.
  if (file.endsWith(importSettingsSuffix)) return undefined;
  return claimants
    .flatMap((c) => (c.extensions ?? []).filter((e) => endsIn(file, e)).map((e) => [e, c] as const))
    .sort(([a], [b]) => b.length - a.length)[0];
}

/** What claims files in an App with `registry`: its enabled Asset Kinds and Importers. */
export const assetClaimants = (registry: Registry): AssetClaimant[] => [
  ...enabledOf(registry, AssetKindKind),
  ...enabledOf(registry, ImporterKind),
];

/** The one of `claimants` claiming the file's longest ending; none claims an Import Settings file. */
export const longestClaim = <T extends AssetClaimant>(
  claimants: readonly T[],
  file: string,
): Optional<T> => claimOf(claimants, file)?.[1];

/**
 * `path` up to its ending, and the ending: the longest one `claimants` claim, else from the last
 * dot of its name; an Import Settings file's starts with its source file's.
 */
export function splitEnding(
  claimants: readonly AssetClaimant[],
  path: string,
): [stem: string, ending: string] {
  if (endsIn(path, importSettingsSuffix)) {
    const at = path.length - importSettingsSuffix.length;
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

export function createAssets(
  registry: Registry,
  host: {
    /** The Host's files, which hold the Import Cache. */
    readonly files?: HostFiles;
    readonly warn?: (message: string) => void;
  } = {},
): AssetStore {
  const claimed = claimedExtensions(registry);
  const kinds = new Map(claimed.kinds.map((k) => [k.id, k]));
  const importers = claimed.importers;
  const sources = assetSources(registry);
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

  const parse = (ref: string) => {
    const { kind, path } = parseAssetRef(ref);
    const k = kinds.get(kind);
    if (!k) throw new RangeError(`"${ref}" names no registered Asset Kind "${kind}".`);
    return { kind: k, path, ref: `${kind}:${path}` };
  };
  const mount = (file: string): Optional<AssetSource> => mountIn(sources, file);
  const read = async (path: string): Promise<Uint8Array> => {
    const file = path.split("#", 1)[0] as string;
    const source = mount(file);
    if (!source) throw new Error(`No Asset Source mounts "${file}".`);
    return source.read(file.slice(source.prefix.length));
  };
  const readFile = (path: string) => read(assetPath(path));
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
  const baked = async (entry: Entry): Promise<[Uint8Array, Imported]> => {
    const [file, name = ""] = entry.path.split("#") as [string, string?];
    if (file === "")
      throw new Error("An anonymous Asset has no source file; create gives it its data.");
    const owner = authoredKind(file);
    if (owner && owner !== entry.kind) {
      throw new Error(`"${file}" is an Asset of kind "${owner.id}", not "${entry.kind.id}".`);
    }
    const source = mount(file);
    if (source?.baked) return [await source.read(entry.path.slice(source.prefix.length)), {}];
    const importer = importerOf(entry.kind.id, file);
    if (!importer) return [await read(file), {}];
    const { result, cached } = await imported(importer, file);
    const data = Object.hasOwn(result.assets, name) && result.assets[name];
    if (!data) throw new Error(`Importer "${importer.id}" made no Asset "${entry.path}".`);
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
    path: string,
    onLoad?: (handle: AssetHandle) => void,
    onWarn?: (message: string) => void,
  ): AssetContext => ({
    path,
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
          entry.path,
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
        const importer = importerOf(entry.kind.id, entry.path.split("#", 1)[0] as string);
        const error = e instanceof Error ? e.message : String(e);
        r.outcome = {
          error,
          imported: importer ? { importer: `${importer.id}@${importer.version}` } : {},
        };
        jobs.failed.push({ path: entry.path, error });
      } finally {
        jobs[phase]--;
        jobs.done = jobs.importing + jobs.baking === 0 ? 0 : jobs.done + 1;
      }
    })().then(() => {
      inflight.delete(done);
    });
    inflight.add(done);
  };
  const bind = (ref: string, anonymous = false): [Entry, boolean] => {
    const { kind, path, ref: canonical } = parse(ref);
    const found = byRef.get(canonical);
    if (found) return [found, false];
    if (path.startsWith("#") && !anonymous) {
      throw new RangeError(`No anonymous Asset "${canonical}" was created.`);
    }
    const entry: Entry = {
      handle: entries.length + 1,
      ref: canonical,
      kind,
      path,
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
      if (entry.path.startsWith("#") || entry.releasing || entry.state === "released") continue;
      if (reloaded.has(entry)) continue;
      const file = entry.path.split("#", 1)[0] as string;
      if (
        changed.has(file) ||
        changed.has(`${file}${importSettingsSuffix}`) ||
        entry.imported.dependencies?.some((d) => changed.has(d))
      ) {
        handles.push(store.reload(entry.ref));
      }
    }
    return handles;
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
  /** A change an Asset Source told of; a path still as the App's own change left it is its echo, skipped. */
  const told = (paths: readonly string[]): void => {
    const mine = paths.filter((p) => own.has(p));
    if (mine.length === 0) {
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
      if (changed.length > 0) touched(changed);
    })().then(() => void inflight.delete(checked));
    inflight.add(checked);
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
      if (!parse(ref).path.startsWith("#")) {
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
      const { kind, path, ref: canonical } = parse(ref);
      if (path.includes("#") || authoredKind(path) !== kind || !kind.author) {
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
        makeContext(path, (handle) => void loads.add(handle)),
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
      const { ref, state, generation, pending, error, imported, previewed } = entryOf(handle);
      return {
        ref,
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
      return held && kind.inline?.(held.data, registry);
    },
    async reread(handle) {
      const entry = entryOf(handle);
      // An anonymous Asset has no source; its data is what it holds.
      if (entry.path.startsWith("#")) return entry.data;
      // shortcut: a previewed Asset rereads its file, not the preview; hold the preview's data if a lost device must keep it.
      const [bytes] = await baked(entry);
      // The Assets it refers to are requested only if they never were: one released stays so.
      const ctx = makeContext(entry.path);
      return entry.kind.decode(bytes, {
        ...ctx,
        load: (ref) => store.lookup(ref) ?? ctx.load(ref),
        loadInline(kind, json) {
          const inline = decodeInlineAsset(registry, store.canonical, kind, json);
          return store.lookup(inline.ref) ?? store.loadInline(inline);
        },
      });
    },
    async readChunk(handle, chunkId) {
      const entry = entryOf(handle);
      const [file] = entry.path.split("#") as [string];
      if (file === "") throw new NotFoundError(`Anonymous Asset "${entry.ref}" has no chunks.`);
      return readFileChunk(file, importerOf(entry.kind.id, file), chunkId);
    },
    canonical: (ref) => parse(ref).ref,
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
      const lists = await Promise.all(
        sources.map(async (s) => (await s.list?.())?.map((path) => s.prefix + path) ?? []),
      );
      // A source's file under a longer prefix than its own is shadowed by that prefix's source.
      return lists
        .flatMap((paths, i) => paths.filter((p) => p.startsWith(prefix) && mount(p) === sources[i]))
        .sort();
    },
    read: readFile,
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
      const renamed = new Set<Entry>();
      for (const entry of entries) {
        const [file, name] = entry.path.split("#") as [string, string?];
        if (file !== from) continue;
        const old = entry.ref;
        entry.path = name === undefined ? to : `${to}#${name}`;
        entry.ref = `${entry.kind.id}:${entry.path}`;
        byRef.delete(old);
        byRef.set(entry.ref, entry);
        const { ref, handle, generation } = entry;
        changes.push({ ref, handle, generation, event: "renamed", from: old });
        // Imported data may hold its own path, like a model's Scene its Materials' references.
        if (!entry.releasing && (entry.state !== "released" || entry.pending)) {
          store.reload(entry.ref);
          renamed.add(entry);
        }
      }
      return [...[...renamed].map((e) => e.handle), ...touched([from, to], renamed)];
    },
    async write(path, bytes) {
      const source = mount(path);
      if (!source?.write) throw new RangeError(`No writable Asset Source mounts "${path}".`);
      await owning([[path, fingerprint(bytes)]], () =>
        source.write?.(path.slice(source.prefix.length), bytes),
      );
      return touched([path]);
    },
    async remove(paths) {
      const unmounted = paths.find((p) => !mount(p)?.remove);
      if (unmounted !== undefined) {
        throw new RangeError(`No Asset Source can delete "${unmounted}".`);
      }
      const done: string[] = [];
      try {
        for (const path of paths) {
          const source = mount(path) as AssetSource;
          await owning([[path, ABSENT]], () => source.remove?.(path.slice(source.prefix.length)));
          done.push(path);
        }
      } catch (e) {
        if (done.length > 0) touched(done);
        throw e;
      }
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
      const { ref, importer, error = "" } = assets.info(e.asset);
      const path = ref.slice(ref.indexOf(":") + 1);
      log.error(`Asset "${ref}" failed to load: ${error}`, {
        ref,
        path,
        ...(importer !== undefined && { importer }),
        error,
      });
    }
  },
});
