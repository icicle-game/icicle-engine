import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import {
  AssetKindKind,
  type AssetStore,
  AssetsResource,
  assetPath,
  assetSources,
  authoredKindOf,
  enabledOf,
  longestClaim,
  mountIn,
  parseAssetRef,
} from "./asset.ts";
import { ImporterKind, importSettings, importSettingsSuffix } from "./importer.ts";
import type { HostFiles } from "./plugin.ts";
import { projectManifestFile } from "./project.ts";
import { IcicleError, type JsonObject, type JsonValue } from "./protocol-client.ts";
import type { Registry } from "./registry.ts";
import { parseDocument, TomlValueError, tomlText } from "./toml.ts";
import { isObject } from "./value-codec.ts";
import { mergePatch } from "./world-methods.ts";

const utf8 = new TextEncoder();
const decoder = new TextDecoder();

/** A namespaced Asset Kind id and a colon, as every reference string starts. */
const refStart = /^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+:/;
const gameCode = /\.(ts|tsx|js|mjs)$/;
const skippedDir = (segment: string) =>
  segment.startsWith(".") || segment === "node_modules" || segment === "dist";

export interface AssetRefParts {
  readonly kind: string;
  readonly file: string;
  readonly name: string;
}

/**
 * A reference string to a file's Asset as its kind, its file's canonical Asset Path, and its `#`
 * name (with the `#`, or `""`); undefined for any other string, anonymous references included.
 */
export function refParts(s: string): Optional<AssetRefParts> {
  if (!refStart.test(s)) return undefined;
  try {
    const { kind, path } = parseAssetRef(s);
    if (path.startsWith("#")) return undefined;
    const hash = path.indexOf("#");
    return hash < 0
      ? { kind, file: path, name: "" }
      : { kind, file: path.slice(0, hash), name: path.slice(hash) };
  } catch {
    return undefined;
  }
}

function collectStrings(value: JsonValue, found: Set<string>): void {
  if (typeof value === "string") found.add(value);
  else if (Array.isArray(value)) for (const v of value) collectStrings(v, found);
  else if (value !== null && typeof value === "object") {
    for (const v of Object.values(value)) collectStrings(v, found);
  }
}

/**
 * The reference strings among a document's values, each once in the order first found: TOML, or
 * JSON when it starts with "{". Throws when the text is neither.
 */
export function documentRefs(text: string): string[] {
  const found = new Set<string>();
  collectStrings(parseDocument(text), found);
  return [...found].filter((s) => refParts(s) !== undefined);
}

/** `value` with each string `to` maps replaced. */
function mapStrings(value: JsonValue, to: ReadonlyMap<string, string>): JsonValue {
  if (typeof value === "string") return to.get(value) ?? value;
  if (Array.isArray(value)) return value.map((v) => mapStrings(v, to));
  if (value !== null && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, mapStrings(v, to)]));
  }
  return value;
}

/**
 * The document with each reference to a file that `moved` maps rewritten to the new file, quoted
 * tokens replaced in the text itself so formatting and comments stay; undefined when none changed.
 * Throws when the text does not parse, or when the replacement would change other values too.
 */
export function rewriteRefs(
  text: string,
  moved: (file: string) => Optional<string>,
): Optional<string> {
  return rewriteStrings(text, (s) => {
    const ref = refParts(s);
    const file = ref && moved(ref.file);
    return ref && file !== undefined ? `${ref.kind}:${file}${ref.name}` : undefined;
  });
}

/**
 * The document with each reference that `to` maps (given its parts) replaced by the reference it
 * returns, as {@link rewriteStrings} replaces strings; undefined when none changed.
 */
export function replaceRefs(
  text: string,
  to: (ref: AssetRefParts) => Optional<string>,
): Optional<string> {
  return rewriteStrings(text, (s) => {
    const ref = refParts(s);
    return ref && to(ref);
  });
}

/**
 * The document with each string value that `to` maps replaced, as {@link replaceRefs} replaces
 * references; undefined when none changed.
 */
export function rewriteStrings(
  text: string,
  to: (s: string) => Optional<string>,
): Optional<string> {
  const before = parseDocument(text);
  const found = new Set<string>();
  collectStrings(before, found);
  const map = new Map<string, string>();
  for (const s of found) {
    const into = to(s);
    if (into !== undefined && into !== s) map.set(s, into);
  }
  if (map.size === 0) return undefined;
  let after = text;
  for (const [from, into] of map) {
    for (const q of ['"', "'"]) after = after.split(`${q}${from}${q}`).join(`${q}${into}${q}`);
  }
  const expected = JSON.stringify(mapStrings(before, map));
  if (JSON.stringify(parseDocument(after)) !== expected) {
    throw new Error("replacing its references would change other values");
  }
  return after;
}

/** A line of Game code matching a scan predicate. */
export interface GameMention {
  /** Relative to the Project root, with `/` separators. */
  readonly file: string;
  /** 1-based. */
  readonly line: number;
  readonly text: string;
}

/**
 * The lines of the Game's code matching `match`: in `.ts`, `.tsx`, `.js` and `.mjs` files under
 * the directory of `gamePath` (or the Project Manifest's `game` when omitted), skipping dot
 * directories, `node_modules` and `dist`, by Project path and 1-based line. None without `files`
 * or a `game` path.
 */
export async function gameCodeMentions(
  files: Optional<HostFiles>,
  match: (line: string) => boolean,
  gamePath?: string,
): Promise<GameMention[]> {
  if (!files) return [];
  let game: unknown = gamePath;
  if (game === undefined) {
    try {
      const manifest = parseDocument(decoder.decode(await files.read(projectManifestFile)));
      game = (manifest as { game?: unknown }).game;
    } catch {
      return [];
    }
  }
  if (typeof game !== "string") return [];
  const dir = game
    .split("/")
    .slice(0, -1)
    .filter((s) => s !== "" && s !== ".")
    .join("/");
  const code = (await files.list(dir))
    .filter((p) => gameCode.test(p) && !p.split("/").slice(0, -1).some(skippedDir))
    .sort()
    .map((p) => (dir === "" ? p : `${dir}/${p}`));
  const mentions: GameMention[] = [];
  for (const file of code) {
    const lines = decoder.decode(await files.read(file)).split("\n");
    for (const [i, line] of lines.entries()) {
      if (match(line)) mentions.push({ file, line: i + 1, text: line.trim() });
    }
  }
  return mentions;
}

async function gamePathMentions(
  files: Optional<HostFiles>,
  paths: readonly string[],
): Promise<{ file: string; line: number }[]> {
  if (paths.length === 0) return [];
  const found = await gameCodeMentions(files, (line) => paths.some((p) => line.includes(p)));
  return found.map(({ file, line }) => ({ file, line }));
}

interface RefHolder {
  readonly file: string;
  readonly project?: true;
  readonly text: string;
  readonly refs: readonly string[];
}

async function refHolders(
  store: AssetStore,
  registry: Registry,
  files: Optional<HostFiles>,
  prefix = "",
): Promise<RefHolder[]> {
  const holder = async (file: string, read: () => Promise<Uint8Array>, project?: true) => {
    let text: string;
    try {
      text = decoder.decode(await read());
    } catch (e) {
      // The Host's files promise no NotFoundError, so a Project Manifest that cannot be read is none.
      if (project || (e as Optional<Error>)?.name === "NotFoundError") return undefined;
      throw e;
    }
    let refs: string[] = [];
    try {
      refs = documentRefs(text);
    } catch {
      // It does not parse: it keeps no references, and rewriting it throws.
    }
    return { file, ...(project && { project }), text, refs };
  };
  const paths = (await store.list(prefix)).filter(
    (p) => p.endsWith(importSettingsSuffix) || authoredKindOf(registry, p) !== undefined,
  );
  const held = await Promise.all([
    ...(prefix === "" && files
      ? [holder(projectManifestFile, () => files.read(projectManifestFile), true)]
      : []),
    ...paths.map((p) => holder(p, () => store.read(p))),
  ]);
  return held.filter((h) => h !== undefined);
}

function scanRefs(
  holders: readonly RefHolder[],
  only?: ReadonlySet<string>,
): { file: string; ref: string }[] {
  return holders.flatMap(({ file, refs }) =>
    refs
      .filter((ref) => !only || only.has(refParts(ref)?.file as string))
      .map((ref) => ({ file, ref })),
  );
}

export const storeOf = (app: App): AssetStore => app.world.resource(AssetsResource) as AssetStore;

export const invalid = (key: string, message: string): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${key}" ${message}.`, { path: key });

/** `f()`, failing with icicle.invalid_params at `key` when it throws. */
export function param<T>(key: string, f: () => T): T {
  try {
    return f();
  } catch (e) {
    throw invalid(key, `is invalid: ${(e as Error).message.replace(/\.$/, "")}`);
  }
}

/** The canonical Asset Path of a file, failing at `key` for a bad one or one with a `#` name. */
export function assetFilePath(given: string, key = "path"): string {
  const path = param(key, () => assetPath(given));
  if (path.includes("#")) throw invalid(key, "names an Asset inside a file, not a file");
  return path;
}

/** Whether the file exists; rejects when it cannot be read for another reason. */
export const assetFileExists = (store: AssetStore, path: string): Promise<boolean> =>
  store.read(path).then(
    () => true,
    (e) => {
      if ((e as Optional<Error>)?.name === "NotFoundError") return false;
      throw e;
    },
  );

function rewriteHolders(
  holders: readonly RefHolder[],
  rewrite: (text: string) => Optional<string>,
): RefHolder[] {
  return holders.flatMap((h) => {
    let text: Optional<string>;
    try {
      text = rewrite(h.text);
    } catch (e) {
      const why = (e as Error).message;
      throw new IcicleError("icicle.bad_state", `Cannot rewrite "${h.file}": ${why}.`);
    }
    return text === undefined ? [] : [{ ...h, text }];
  });
}

const writeHolder = (app: App, h: RefHolder) => () =>
  h.project
    ? (app.host.files as HostFiles).write(projectManifestFile, utf8.encode(h.text))
    : storeOf(app).write(h.file, utf8.encode(h.text));

type Step = { write: string } | { move: string; to: string };

async function inSteps(
  verb: string,
  steps: readonly (readonly [Step, () => Promise<unknown>])[],
  done: Step[] = [],
): Promise<void> {
  for (const [step, act] of steps) {
    try {
      await act();
    } catch (e) {
      throw new IcicleError(
        "icicle.bad_state",
        `The ${verb} stopped part way: ${(e as Error).message}`,
        { details: { done }, hint: "asset.broken_refs lists the references left to fix." },
      );
    }
    done.push(step);
  }
}

export interface ReloadedAsset {
  readonly ref: string;
  readonly generation: number;
}

const reloadsOf = (store: AssetStore, handles: readonly number[]): ReloadedAsset[] =>
  handles.map((h) => {
    const { ref, generation } = store.info(h);
    return { ref, generation };
  });

/** Writes a source file, failing with icicle.forbidden where no Asset Source may write it. */
export async function writeAssetFile(
  app: App,
  path: string,
  bytes: Uint8Array,
): Promise<ReloadedAsset[]> {
  const store = storeOf(app);
  try {
    return reloadsOf(store, await store.write(path, bytes));
  } catch (e) {
    // The store's RangeError means no Asset Source may write the path.
    if (e instanceof RangeError) throw new IcicleError("icicle.forbidden", e.message);
    throw e;
  }
}

const jsonBytes = (value: JsonValue): Uint8Array =>
  utf8.encode(`${JSON.stringify(value, null, 2)}\n`);

export interface AuthorAssetOptions {
  readonly param?: Optional<string>;
  /** Format when neither an Asset Kind's `author` nor a claiming Importer matches; `"json"` by default. */
  readonly fallback?: Optional<"json" | "toml">;
}

/**
 * The file's bytes for `value`: the canonical text of the Asset Kind authoring `path`, or of the
 * Import Settings of a file an Importer claims; else indented JSON (or plain TOML when `fallback`
 * is `"toml"`).
 */
export function authorAssetBytes(
  registry: Registry,
  path: string,
  value: JsonValue,
  options: AuthorAssetOptions = {},
): Uint8Array {
  const key = options.param ?? "json";
  const kind = authoredKindOf(registry, path);
  const source = path.endsWith(importSettingsSuffix)
    ? path.slice(0, -importSettingsSuffix.length)
    : undefined;
  const importer =
    source === undefined ? undefined : longestClaim(enabledOf(registry, ImporterKind), source);
  if (!kind?.author && !importer && options.fallback !== "toml") return jsonBytes(value);
  const what = kind?.author
    ? `a "${kind.id}" file`
    : source !== undefined
      ? `the Import Settings of "${source}"`
      : `"${path}"`;
  if (!isObject(value)) throw invalid(key, `must be an object to write ${what}`);
  try {
    return kind?.author
      ? kind.author(value, registry)
      : utf8.encode(tomlText(value, importer?.settings.json));
  } catch (e) {
    if (!(e instanceof TomlValueError)) throw e;
    throw invalid(`${key}.${e.path}`, e.message.slice(e.path.length + 2));
  }
}

/** Reads an authored Asset, Import Settings or `.json` file, parsed into JSON. */
export async function readAssetDocument(app: App, path: string): Promise<JsonValue> {
  const clean = assetFilePath(path);
  const store = storeOf(app);
  if (
    !authoredKindOf(app.registry, clean)?.author &&
    !clean.endsWith(importSettingsSuffix) &&
    !clean.endsWith(".json")
  ) {
    throw invalid("path", "is not a document: no authored Asset, Import Settings or .json file");
  }
  const bytes = await store.read(clean).catch((e: Error) => {
    if (e?.name === "NotFoundError") throw invalid("path", "names no file");
    throw e;
  });
  try {
    const text = decoder.decode(bytes);
    return clean.endsWith(".json") ? JSON.parse(text) : parseDocument(text);
  } catch (e) {
    throw new IcicleError("icicle.bad_state", `Cannot read "${clean}": ${(e as Error).message}`);
  }
}

export type BrokenAssetReason = "missing_file" | "missing_asset" | "unknown_kind";

export interface BrokenAssetRef {
  readonly file: string;
  readonly ref: string;
  readonly reason: BrokenAssetReason;
}

/**
 * Lists references in authored Assets, Import Settings and (without a prefix) the Project Manifest
 * that name no registered kind, no file, or no Asset its file makes.
 */
export async function brokenAssetRefs(app: App, prefix = ""): Promise<BrokenAssetRef[]> {
  const store = storeOf(app);
  const kinds = new Set(enabledOf(app.registry, AssetKindKind).map((k) => k.id));
  const listed = new Set(await store.list(""));
  const there = new Map<string, Promise<boolean>>();
  const made = new Map<string, Promise<Optional<string[]>>>();
  // A file that cannot be read is there, if broken in another way.
  const fileThere = (file: string) =>
    listed.has(file) || assetFileExists(store, file).catch(() => true);
  const names = async (file: string) => {
    const found = await store.importFile(file);
    if (!found) return [];
    return found.result && Object.keys(found.result.assets);
  };
  const broken: BrokenAssetRef[] = [];
  for (const { file, ref } of scanRefs(
    await refHolders(store, app.registry, app.host.files, prefix),
  )) {
    const { kind, file: target, name } = refParts(ref) as AssetRefParts;
    if (!kinds.has(kind)) {
      broken.push({ file, ref, reason: "unknown_kind" });
      continue;
    }
    if (!there.has(target)) there.set(target, Promise.resolve(fileThere(target)));
    if (!(await there.get(target))) {
      broken.push({ file, ref, reason: "missing_file" });
      continue;
    }
    if (name === "") continue;
    if (!made.has(target)) made.set(target, names(target));
    const assets = await made.get(target);
    if (assets && !assets.includes(name.slice(1)))
      broken.push({ file, ref, reason: "missing_asset" });
  }
  return broken;
}

export interface ConfigureAssetResult {
  readonly settings: JsonValue;
  readonly reloaded: ReloadedAsset[];
}

/** The last configureAsset call of each App's Assets, which the next one waits for. */
const configuring = new WeakMap<AssetStore, Promise<unknown>>();

/** Merges `patch` into a source file's Import Settings and writes them, serialized per App. */
export function configureAsset(
  app: App,
  path: string,
  patch: JsonObject,
): Promise<ConfigureAssetResult> {
  const clean = assetFilePath(path);
  const store = storeOf(app);
  const run = async (): Promise<ConfigureAssetResult> => {
    const importer = longestClaim(enabledOf(app.registry, ImporterKind), clean);
    if (!importer) throw invalid("path", "is a file no Importer claims");
    const current = await importSettings(importer, clean, store.read);
    const settings = mergePatch(current as JsonValue, patch, "patch");
    const sidecar = `${clean}${importSettingsSuffix}`;
    const reloaded = await writeAssetFile(
      app,
      sidecar,
      authorAssetBytes(app.registry, sidecar, settings, { param: "patch" }),
    );
    const defaults = importer.defaults as JsonObject;
    return { settings: { ...defaults, ...(settings as JsonObject) }, reloaded };
  };
  const done = (configuring.get(store) ?? Promise.resolve()).catch(() => {}).then(run);
  configuring.set(store, done);
  return done;
}

export interface MoveAssetResult {
  readonly moved: { from: string; to: string }[];
  readonly rewritten: string[];
  readonly project: boolean;
  readonly mentions: { file: string; line: number }[];
}

/** Moves a file (with its Import Settings) or a directory and rewrites references to them in place. */
export async function moveAsset(app: App, from: string, to: string): Promise<MoveAssetResult> {
  const store = storeOf(app);
  const src = assetFilePath(from, "from");
  const dst = assetFilePath(to, "to");
  const all = await store.list("");
  const existing = new Set(all);
  const isDir = !existing.has(src);
  const sidecar = `${src}${importSettingsSuffix}`;
  const files = isDir
    ? all.filter((p) => p.startsWith(`${src}/`))
    : [src, ...(existing.has(sidecar) ? [sidecar] : [])];
  if (files.length === 0) throw invalid("from", "names no file, nor a directory with files");
  if (dst === src || dst.startsWith(`${src}/`)) throw invalid("to", "is where it is, or inside it");
  const target = (file: string): Optional<string> =>
    isDir
      ? file.startsWith(`${src}/`)
        ? dst + file.slice(src.length)
        : undefined
      : file === src
        ? dst
        : file === sidecar
          ? `${dst}${importSettingsSuffix}`
          : undefined;
  const moved = files.map((f) => ({ from: f, to: target(f) as string }));
  const importers = enabledOf(app.registry, ImporterKind);
  const claim = (f: string) => authoredKindOf(app.registry, f) ?? longestClaim(importers, f);
  const taken = (p: string) => existing.has(p) || all.some((q) => q.startsWith(`${p}/`));
  if (taken(dst)) throw invalid("to", "names a file or directory that exists");
  const sources = assetSources(app.registry);
  for (const m of moved) {
    if (taken(m.to)) throw invalid("to", `would replace "${m.to}"`);
    const [was, now] = [claim(m.from), claim(m.to)];
    if (was !== now) {
      const name = (c: typeof was) => (c ? `"${c.id}"` : "nothing");
      throw invalid("to", `would be claimed by ${name(now)}, not ${name(was)} as "${m.from}" is`);
    }
    const source = mountIn(sources, m.from);
    if (!source?.move || !source.write || mountIn(sources, m.to) !== source) {
      throw new IcicleError(
        "icicle.bad_state",
        `No Asset Source can move "${m.from}" to "${m.to}".`,
      );
    }
  }
  const hostFiles = app.host.files;
  const rewrites = rewriteHolders(await refHolders(store, app.registry, hostFiles), (t) =>
    rewriteRefs(t, target),
  );
  // Every rewrite first, the files that move included, written where they are; then the moves.
  await inSteps("move", [
    ...rewrites.map((r) => [{ write: r.file }, writeHolder(app, r)] as const),
    ...moved.map((m) => [{ move: m.from, to: m.to }, () => store.move(m.from, m.to)] as const),
  ]);
  return {
    moved,
    rewritten: rewrites
      .filter((r) => !r.project)
      .map((r) => target(r.file) ?? r.file)
      .sort(),
    project: rewrites.some((r) => r.project),
    mentions: await gamePathMentions(hostFiles, files),
  };
}

/** Copies a file, with its Import Settings, to `to`; fails when either copy's path is taken. */
export async function copyAsset(
  app: App,
  from: string,
  to: string,
): Promise<{ copied: { from: string; to: string }[] }> {
  const store = storeOf(app);
  const src = assetFilePath(from, "from");
  const dst = assetFilePath(to, "to");
  const existing = new Set(await store.list(""));
  if (!existing.has(src)) throw invalid("from", "names no file");
  const sidecar = `${src}${importSettingsSuffix}`;
  const copied = [
    { from: src, to: dst },
    ...(existing.has(sidecar) ? [{ from: sidecar, to: `${dst}${importSettingsSuffix}` }] : []),
  ];
  const taken = (p: string) => existing.has(p) || [...existing].some((q) => q.startsWith(`${p}/`));
  if (copied.some((c) => taken(c.to))) throw invalid("to", "names a file or directory that exists");
  // The Import Settings first, so the copy imports with them.
  for (const c of [...copied].reverse()) await writeAssetFile(app, c.to, await store.read(c.from));
  return { copied };
}

export interface DeleteAssetOptions {
  readonly dryRun?: Optional<boolean>;
}

export interface DeleteAssetResult {
  readonly deleted: string[];
  readonly broken: { file: string; ref: string }[];
  readonly mentions: { file: string; line: number }[];
  readonly reloaded: ReloadedAsset[];
}

/** Deletes a file (with its Import Settings) or a directory and reports broken references and code mentions. */
export async function deleteAsset(
  app: App,
  path: string,
  options: DeleteAssetOptions = {},
): Promise<DeleteAssetResult> {
  const store = storeOf(app);
  const clean = assetFilePath(path);
  const all = await store.list("");
  const sidecar = `${clean}${importSettingsSuffix}`;
  const deleted = all.includes(clean)
    ? [clean, ...(all.includes(sidecar) ? [sidecar] : [])]
    : all.filter((p) => p.startsWith(`${clean}/`));
  if (deleted.length === 0) throw invalid("path", "names no file, nor a directory with files");
  const sources = assetSources(app.registry);
  for (const file of deleted) {
    if (!mountIn(sources, file)?.remove) {
      throw new IcicleError("icicle.bad_state", `No Asset Source can delete "${file}".`);
    }
  }
  const gone = new Set(deleted);
  const holders = (await refHolders(store, app.registry, app.host.files)).filter(
    (h) => !gone.has(h.file),
  );
  const broken = scanRefs(holders, gone);
  const mentions = await gamePathMentions(app.host.files, deleted);
  if (options.dryRun) return { deleted, broken, mentions, reloaded: [] };
  // The store reloads the requested Assets the files fed: those of the deleted files fail.
  const handles = await store.remove(deleted).catch(async (e: Error) => {
    const missing = await Promise.all(
      deleted.map((file) =>
        assetFileExists(store, file).then(
          (there) => !there,
          () => false,
        ),
      ),
    );
    throw new IcicleError("icicle.bad_state", `The delete stopped part way: ${e.message}`, {
      details: { done: deleted.filter((_, i) => missing[i]) },
    });
  });
  return { deleted, broken, mentions, reloaded: reloadsOf(store, handles) };
}

export interface ExtractAssetResult {
  readonly path: string;
  readonly rewritten: string[];
  readonly settings?: Optional<JsonValue>;
}

/** Writes an imported Asset as an authored file and points references and its import at it. */
export async function extractAsset(app: App, ref: string, to: string): Promise<ExtractAssetResult> {
  const store = storeOf(app);
  const canonical = param("ref", () => store.canonical(ref));
  const { kind: id, path } = parseAssetRef(canonical);
  const hash = path.indexOf("#");
  if (hash <= 0) throw invalid("ref", "names no Asset imported from a source file");
  const [file, name] = [path.slice(0, hash), path.slice(hash + 1)];
  const kind = enabledOf(app.registry, AssetKindKind).find((k) => k.id === id);
  if (!kind?.author || !kind.extensions?.length) {
    throw invalid("ref", `is of kind "${id}", which has no authored file format`);
  }
  const dst = assetFilePath(to, "to");
  if (authoredKindOf(app.registry, dst) !== kind) {
    const endings = kind.extensions.map((e) => `"${e}"`).join(" or ");
    throw invalid("to", `must end with ${endings}, as "${id}" files do`);
  }
  if (await assetFileExists(store, dst)) throw invalid("to", "names a file that exists");
  const found = await store.importFile(file);
  if (!found) throw invalid("ref", "names no Asset imported from a source file");
  if (!found.result) throw invalid("ref", `names a file that does not import: ${found.error}`);
  const { assets } = found.result;
  const bytes = Object.hasOwn(assets, name) ? assets[name] : undefined;
  const { importer } = found;
  if (!bytes || (importer.kindOf?.(name) ?? importer.produces[0]) !== id) {
    throw invalid("ref", `names no Asset "${file}" imports to`);
  }
  let authored: Uint8Array;
  try {
    authored = kind.author(parseDocument(decoder.decode(bytes)), app.registry);
  } catch (e) {
    const why = (e as Error).message;
    throw new IcicleError(
      "icicle.bad_state",
      `Cannot write "${canonical}" as a "${id}" file: ${why}`,
    );
  }
  const target = `${id}:${dst}`;
  const rewrites = rewriteHolders(await refHolders(store, app.registry, app.host.files), (t) =>
    replaceRefs(t, (r) => (`${r.kind}:${r.file}${r.name}` === canonical ? target : undefined)),
  );
  await writeAssetFile(app, dst, authored);
  const patch = importer.remap?.(name, target);
  let settings: Optional<JsonValue>;
  const remap = async () => {
    settings = patch && (await configureAsset(app, file, patch)).settings;
  };
  await inSteps(
    "extract",
    [
      ...rewrites.map((r) => [{ write: r.file }, writeHolder(app, r)] as const),
      ...(patch ? [[{ write: `${file}${importSettingsSuffix}` }, remap] as const] : []),
    ],
    [{ write: dst }],
  );
  return {
    path: dst,
    rewritten: rewrites.map((r) => r.file).sort(),
    ...(settings !== undefined && { settings }),
  };
}
