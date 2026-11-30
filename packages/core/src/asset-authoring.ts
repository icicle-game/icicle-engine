import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import {
  AssetKindKind,
  type AssetSource,
  type AssetStore,
  AssetsResource,
  assetSources,
  authoredKindOf,
  enabledOf,
  endsIn,
  idHolderOf,
  isSidecar,
  longestClaim,
  mountIn,
  sidecarSuffixes,
} from "./asset.ts";
import type { AssetIdProblem, AssignedId, AssignIdsOptions } from "./asset-assign.ts";
import { isAssetId, isPassedOver, withAssetId } from "./asset-id.ts";
import {
  type AssetRefParts,
  assetPath,
  collectStrings,
  refParts,
  rewriteStrings,
  withCanonicalRefs,
} from "./asset-ref.ts";
import { movedCode, movedPage, type PathMoves } from "./code-paths.ts";
import { assetIdSuffix, ImporterKind, importSettings, importSettingsSuffix } from "./importer.ts";
import type { HostFiles } from "./plugin.ts";
import { projectManifestFile } from "./project.ts";
import { IcicleError, type JsonObject, type JsonValue } from "./protocol-client.ts";
import { conflict, invalidParams, unknownName } from "./protocol-error.ts";
import type { Registry } from "./registry.ts";
import { parseToml, TomlValueError, tomlText } from "./toml.ts";
import { isObject } from "./value-codec.ts";
import { mergePatch } from "./world-methods.ts";

const utf8 = new TextEncoder();
const decoder = new TextDecoder();
/** Keeps what text that is written back starts with. */
const exact = new TextDecoder("utf-8", { ignoreBOM: true });

const gameCode = /\.[cm]?[jt]sx?$/;
const page = /\.html?$/;
const skippedDir = (segment: string) =>
  segment.startsWith(".") || segment === "node_modules" || segment === "dist";

/**
 * The reference strings among a TOML document's values, each once in the order first found. Throws
 * when the text is not TOML.
 */
function documentRefs(text: string): string[] {
  const found = new Set<string>();
  collectStrings(parseToml(text), found);
  return [...found].filter((s) => refParts(s) !== undefined);
}

/**
 * The document with each reference that `to` maps (given its parts) replaced by the reference it
 * returns, as {@link rewriteStrings} replaces strings; undefined when none changed.
 */
function replaceRefs(text: string, to: (ref: AssetRefParts) => Optional<string>): Optional<string> {
  return rewriteStrings(text, (s) => {
    const ref = refParts(s);
    return ref && to(ref);
  });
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
 * The lines of the Game's code matching `match`: in the TypeScript and JavaScript files under the
 * Project Manifest's `code`, skipping dot directories, `node_modules` and `dist`, by Project path
 * and 1-based line. None without `files` or a `code` directory.
 */
export async function gameCodeMentions(
  files: Optional<HostFiles>,
  match: (line: string) => boolean,
): Promise<GameMention[]> {
  if (!files) return [];
  let dir: unknown;
  try {
    ({ code: dir } = parseToml(decoder.decode(await files.read(projectManifestFile))));
  } catch {
    return [];
  }
  if (typeof dir !== "string") return [];
  const code = (await files.list(dir))
    .filter((p) => gameCode.test(p) && !p.split("/").slice(0, -1).some(skippedDir))
    .sort()
    .map((p) => `${dir}/${p}`);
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

/**
 * What moving files does to the code that names them by relative paths: its new texts, by Asset Path
 * where it is, where those paths are in code and pages in a way that cannot be rewritten, and where
 * the ones are that can.
 */
async function codePathMoves(
  app: App,
  moves: PathMoves,
): Promise<{
  rewrites: RefHolder[];
  mentions: { file: string; line: number }[];
  rewritten: { file: string; line: number }[];
}> {
  const store = storeOf(app);
  const sources = assetSources(app.registry);
  const rewrites: RefHolder[] = [];
  const rewritten: { file: string; line: number }[] = [];
  const mentions: { file: string; line: number }[] = [];
  const tell = (file: string, lines: readonly number[]) =>
    mentions.push(...lines.map((line) => ({ file: moves.to(file) ?? file, line })));
  for (const file of moves.files) {
    if (file.startsWith("@") || !(gameCode.test(file) || page.test(file))) continue;
    const source = exact.decode(await store.readRaw(file));
    if (page.test(file)) {
      tell(file, movedPage(file, source, moves));
      continue;
    }
    const { text, lines, told } = movedCode(file, source, moves);
    tell(file, lines);
    if (text === undefined) continue;
    if (!mountIn(sources, file)?.write) tell(file, told);
    else {
      rewrites.push({ file, text, refs: [] });
      rewritten.push(...told.map((line) => ({ file, line })));
    }
  }
  // What the Project has outside its directories is only told of.
  const files = app.host.files;
  const others = (await files?.list("").catch(() => [])) ?? [];
  for (const file of others.sort()) {
    const dirs = file.split("/").slice(0, -1);
    if (moves.files.has(file) || dirs.some((d) => skippedDir(d) || d === "baked")) continue;
    if (!page.test(file) && !gameCode.test(file)) continue;
    const text = decoder.decode(await (files as HostFiles).read(file));
    if (page.test(file)) tell(file, movedPage(file, text, moves));
    else tell(file, movedCode(file, text, moves).told);
  }
  return { rewrites, mentions, rewritten };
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
      text = exact.decode(await read());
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
  const held = await Promise.all([
    ...(prefix === "" && files
      ? [holder(projectManifestFile, () => files.read(projectManifestFile), true)]
      : []),
    ...(await store.list(prefix))
      .filter((p) => {
        const kind = authoredKindOf(registry, p);
        return p.endsWith(importSettingsSuffix) || (kind !== undefined && !kind.code);
      })
      .map((p) => holder(p, () => store.readRaw(p))),
  ]);
  return held.filter((h) => h !== undefined);
}

/** The references whose file is among `only`. */
function scanRefs(
  store: AssetStore,
  holders: readonly RefHolder[],
  only: ReadonlySet<string>,
): { file: string; ref: string }[] {
  const target = (ref: string) => store.fileOf((refParts(ref) as AssetRefParts).target);
  return holders.flatMap(({ file, refs }) =>
    refs.filter((ref) => only.has(target(ref) as string)).map((ref) => ({ file, ref })),
  );
}

export const storeOf = (app: App): AssetStore => app.world.resource(AssetsResource) as AssetStore;

/** `f()`, failing with icicle.invalid_params at `key` when it throws. */
export function param<T>(key: string, f: () => T): T {
  try {
    return f();
  } catch (e) {
    throw invalidParams(key, `is invalid: ${(e as Error).message}`);
  }
}

/**
 * The canonical Asset Path of a file given by its path or Asset Id, failing at `key` for a bad one,
 * one with a `#` name, or an id no file has.
 */
export function assetFilePath(store: AssetStore, given: string, key = "path"): string {
  const path = param(key, () => assetPath(given));
  if (path.includes("#")) throw invalidParams(key, "names an Asset inside a file, not a file");
  if (!isAssetId(path)) return path;
  const file = store.ids.pathOf(path);
  if (file === undefined) throw unknownName("Asset Id", path, [], key);
  return file;
}

/** Fails at `key` when no Asset is found at `path`, for a directory it is in. */
export function refusePassedOver(path: string, key: string): void {
  if (!path.split("/").slice(0, -1).some(isPassedOver)) return;
  throw invalidParams(key, "is in a dot directory or node_modules, where no Asset is found");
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
  options?: { readonly create?: Optional<boolean> },
): Promise<ReloadedAsset[]> {
  const store = storeOf(app);
  try {
    return reloadsOf(store, await store.write(path, bytes, options));
  } catch (e) {
    // The store's RangeError means no Asset Source may write the path.
    if (e instanceof RangeError) throw new IcicleError("icicle.forbidden", e.message);
    throw e;
  }
}

const jsonBytes = (value: JsonValue): Uint8Array =>
  utf8.encode(`${JSON.stringify(value, null, 2)}\n`);

/**
 * The file's bytes for `value`: the canonical text of the Asset Kind authoring `path`, or of the
 * Import Settings of a file an Importer claims; else TOML for a file that is TOML by its ending and
 * indented JSON for any other. A value they cannot hold fails at `key`.
 */
export function authorAssetBytes(
  registry: Registry,
  path: string,
  value: JsonValue,
  key = "json",
): Uint8Array {
  const kind = authoredKindOf(registry, path);
  const source = path.endsWith(importSettingsSuffix)
    ? path.slice(0, -importSettingsSuffix.length)
    : undefined;
  const importer =
    source === undefined ? undefined : longestClaim(enabledOf(registry, ImporterKind), source);
  const isToml = (kind && !kind.code) || isSidecar(path) || endsIn(path, ".toml");
  if (!isToml) return jsonBytes(value);
  const what = kind?.author
    ? `a "${kind.id}" file`
    : source !== undefined
      ? `the Import Settings of "${source}"`
      : `"${path}"`;
  if (!isObject(value)) throw invalidParams(key, `must be an object to write ${what}`);
  try {
    return kind?.author
      ? kind.author(value, registry)
      : utf8.encode(tomlText(value, importer?.settings.json));
  } catch (e) {
    if (!(e instanceof TomlValueError)) throw e;
    throw invalidParams(`${key}.${e.path}`, e.message.slice(e.path.length + 2));
  }
}

/** Reads an authored Asset, Import Settings or `.json` file, parsed into JSON. */
export async function readAssetDocument(app: App, path: string): Promise<JsonValue> {
  const store = storeOf(app);
  const clean = assetFilePath(store, path);
  if (
    !authoredKindOf(app.registry, clean)?.author &&
    !clean.endsWith(importSettingsSuffix) &&
    !clean.endsWith(".json")
  ) {
    throw invalidParams(
      "path",
      "is not a document: no authored Asset, Import Settings or .json file",
    );
  }
  const bytes = await store.read(clean).catch(async (e: Error) => {
    if (e?.name !== "NotFoundError") throw e;
    throw unknownName("file", path, await store.list(""), "path");
  });
  try {
    const text = decoder.decode(bytes);
    return clean.endsWith(".json") ? JSON.parse(text) : parseToml(text);
  } catch (e) {
    throw new IcicleError("icicle.bad_state", `Cannot read "${clean}": ${(e as Error).message}`);
  }
}

export type BrokenAssetReason =
  | "unknown_kind"
  | "unknown_id"
  | "duplicate_id"
  | "path_ref"
  | "missing_file"
  | "missing_asset"
  | "wrong_kind";

export interface BrokenAssetRef {
  readonly file: string;
  /** The line of the Game's code that holds it, 1-based. */
  readonly line?: Optional<number>;
  readonly ref: string;
  readonly reason: BrokenAssetReason;
  /** The Asset Path of the file it names, or where its id was last. */
  readonly path?: Optional<string>;
  /** The reference to write instead of one by path. */
  readonly fix?: Optional<string>;
  /** For a duplicate id, every file with it; for a missing Asset, the names its file makes. */
  readonly candidates?: Optional<readonly string[]>;
}

/** A reference by Asset Id in code, as a string holds it. */
const codeRef =
  /(?<![\w.-])[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)+:[a-z0-9]{10}(?:#[^"'`\s$]*)?(?![\w.-])/g;

/**
 * Lists what keeps references in authored Assets, Import Settings and (without a prefix) the Project
 * Manifest and the Game's code from naming an Asset: ones by the path of a file that takes an id, of
 * an id no file or several have, of no registered kind, no file, or no Asset of their kind that their
 * file makes; and the files that have an id of another's.
 */
export async function brokenAssetRefs(app: App, prefix = ""): Promise<BrokenAssetRef[]> {
  const store = storeOf(app);
  const kinds = new Set(enabledOf(app.registry, AssetKindKind).map((k) => k.id));
  const listed = new Set(await store.list(""));
  const there = new Map<string, Promise<boolean>>();
  type Made = Optional<{ names: string[]; kindOf: (name: string) => string }>;
  const made = new Map<string, Promise<Made>>();
  // A file that cannot be read is there, if broken in another way.
  const fileThere = (file: string) =>
    listed.has(file) || assetFileExists(store, file).catch(() => true);
  const makes = async (file: string): Promise<Made> => {
    const found = await store.importFile(file);
    if (!found) return { names: [], kindOf: () => "" };
    const { importer, result } = found;
    return (
      result && {
        names: Object.keys(result.assets),
        kindOf: (name) => importer.kindOf?.(name) ?? (importer.produces[0] as string),
      }
    );
  };
  const check = async (ref: string): Promise<Optional<Omit<BrokenAssetRef, "file" | "ref">>> => {
    const { kind, target, name } = refParts(ref) as AssetRefParts;
    if (!kinds.has(kind)) return { reason: "unknown_kind" };
    const path = store.fileOf(target);
    if (path === undefined) {
      const holders = store.ids.holdersOf(target);
      if (holders.length > 1) return { reason: "duplicate_id", candidates: holders };
      const last = store.ids.lastPathOf(target);
      return { reason: "unknown_id", ...(last !== undefined && { path: last }) };
    }
    if (!there.has(path)) there.set(path, Promise.resolve(fileThere(path)));
    if (!(await there.get(path))) return { reason: "missing_file", path };
    if (name === "") {
      const owner = authoredKindOf(app.registry, path);
      if (owner && owner.id !== kind) return { reason: "wrong_kind", path };
    } else {
      if (!made.has(path)) made.set(path, makes(path));
      const assets = await made.get(path);
      if (assets && !assets.names.includes(name.slice(1))) {
        const candidates = assets.names.filter((n) => n !== "").map((n) => `#${n}`);
        return { reason: "missing_asset", path, ...(candidates.length > 0 && { candidates }) };
      }
      if (assets && assets.kindOf(name.slice(1)) !== kind) return { reason: "wrong_kind", path };
    }
    if (path !== target || !store.takesId(path)) return undefined;
    const fix = store.canonical(ref);
    return { reason: "path_ref", path, ...(fix !== ref && { fix }) };
  };
  const broken: BrokenAssetRef[] = [];
  for (const id of store.ids.duplicates()) {
    const holders = store.ids.holdersOf(id);
    for (const file of holders) {
      if (file.startsWith(prefix)) {
        broken.push({ file, ref: id, reason: "duplicate_id", candidates: holders });
      }
    }
  }
  const holders = await refHolders(store, app.registry, app.host.files, prefix);
  for (const { file, refs } of holders) {
    for (const ref of refs) {
      const why = await check(ref);
      if (why) broken.push({ file, ref, ...why });
    }
  }
  if (prefix !== "") return broken;
  const code = await gameCodeMentions(app.host.files, (line) => line.search(codeRef) >= 0);
  for (const { file, line, text } of code) {
    for (const [ref] of text.matchAll(codeRef)) {
      const parts = refParts(ref);
      if (!parts || !isAssetId(parts.target) || !kinds.has(parts.kind)) continue;
      const why = await check(ref);
      if (why) broken.push({ file, line, ref, ...why });
    }
  }
  return broken;
}

export interface AssignAssetIdsResult {
  readonly assigned: readonly AssignedId[];
  readonly problems: readonly AssetIdProblem[];
  /** The files whose references by path are by id now, the Project Manifest's file name among them. */
  readonly rewritten: readonly string[];
}

/**
 * Gives each file that takes an Asset Id and has none its id, and each copy one of its own, then
 * makes the references by path in authored Assets, Import Settings and the Project Manifest ones by
 * id; with `paths`, only gives those files ids.
 */
export async function assignAssetIds(
  app: App,
  options: AssignIdsOptions = {},
): Promise<AssignAssetIdsResult> {
  const store = storeOf(app);
  const { assigned, problems } = await store.assignIds(options);
  if (options.dryRun || options.paths) return { assigned, problems, rewritten: [] };
  const holders = await refHolders(store, app.registry, app.host.files);
  const unchanged: AssetIdProblem[] = [];
  const rewrites = holders.flatMap((h) => {
    try {
      return rewriteHolders([h], (text) =>
        replaceRefs(text, (ref) => {
          const given = `${ref.kind}:${ref.target}${ref.name}`;
          const path = store.fileOf(ref.target);
          return path === ref.target && store.ids.idOf(path) !== undefined
            ? store.canonical(given)
            : undefined;
        }),
      );
    } catch (e) {
      // One whose text is the problem already is told of.
      if (problems.some((p) => p.path === h.file)) return [];
      unchanged.push({ path: h.file, problem: `keeps its references: ${(e as Error).message}` });
      return [];
    }
  });
  for (const r of rewrites) await writeHolder(app, r)();
  return {
    assigned,
    problems: [...problems, ...unchanged],
    rewritten: rewrites.map((r) => r.file).sort(),
  };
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
  const store = storeOf(app);
  const clean = assetFilePath(store, path);
  const run = async (): Promise<ConfigureAssetResult> => {
    const importer = longestClaim(enabledOf(app.registry, ImporterKind), clean);
    if (!importer) throw invalidParams("path", "is a file no Importer claims");
    const current = await importSettings(importer, clean, store.read);
    const settings = withCanonicalRefs(
      mergePatch(current as JsonValue, patch, "patch"),
      store.canonical,
    );
    const sidecar = `${clean}${importSettingsSuffix}`;
    const reloaded = await writeAssetFile(
      app,
      sidecar,
      authorAssetBytes(app.registry, sidecar, settings, "patch"),
    );
    const defaults = importer.defaults as JsonObject;
    return { settings: { ...defaults, ...(settings as JsonObject) }, reloaded };
  };
  const done = (configuring.get(store) ?? Promise.resolve()).catch(() => {}).then(run);
  configuring.set(store, done);
  return done;
}

/** The file and those of `existing` that belong to it. */
const filesOf = (existing: ReadonlySet<string>, file: string): string[] => [
  file,
  ...sidecarSuffixes.map((suffix) => file + suffix).filter((p) => existing.has(p)),
];

/** Fails at `key` when `path` is a directory an Asset Source serves. */
function refuseMount(sources: readonly AssetSource[], path: string, key: string): void {
  if (sources.some((s) => s.prefix === `${path}/`)) {
    throw invalidParams(key, "is a directory the Project's Assets are in, which stays");
  }
}

export interface MoveAssetResult {
  readonly moved: { from: string; to: string }[];
  readonly rewritten: string[];
  readonly project: boolean;
  readonly mentions: { file: string; line: number }[];
}

/**
 * Moves a file (with what is beside it) or a directory. References to them by path become ones by id,
 * in place, and relative paths of imports in code, theirs and others', become what they are after.
 */
export async function moveAsset(app: App, from: string, to: string): Promise<MoveAssetResult> {
  const store = storeOf(app);
  const src = assetFilePath(store, from, "from");
  const dst = assetFilePath(store, to, "to");
  const all = await store.list("");
  const existing = new Set(all);
  const isDir = !existing.has(src);
  const files = isDir ? all.filter((p) => p.startsWith(`${src}/`)) : filesOf(existing, src);
  if (files.length === 0) throw unknownName("file or directory", from, all, "from");
  if (dst === src || dst.startsWith(`${src}/`))
    throw invalidParams("to", "is where it is, or inside it");
  const target = (file: string): Optional<string> =>
    isDir
      ? file.startsWith(`${src}/`)
        ? dst + file.slice(src.length)
        : undefined
      : [src, ...sidecarSuffixes.map((suffix) => src + suffix)].includes(file)
        ? dst + file.slice(src.length)
        : undefined;
  const moved = files.map((f) => ({ from: f, to: target(f) as string }));
  const importers = enabledOf(app.registry, ImporterKind);
  const claim = (f: string) => authoredKindOf(app.registry, f) ?? longestClaim(importers, f);
  const taken = (p: string) => existing.has(p) || all.some((q) => q.startsWith(`${p}/`));
  if (taken(dst)) throw conflict("to", "names a file or directory that exists");
  const sources = assetSources(app.registry);
  refuseMount(sources, src, "from");
  for (const m of moved) {
    refusePassedOver(m.to, "to");
    if (taken(m.to)) throw conflict("to", `would replace "${m.to}"`);
    const [was, now] = [claim(m.from), claim(m.to)];
    if (was !== now) {
      const name = (c: typeof was) => (c ? `"${c.id}"` : "nothing");
      throw invalidParams(
        "to",
        `would be claimed by ${name(now)}, not ${name(was)} as "${m.from}" is`,
      );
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
  // A file without an id gets one first, so references by id hold wherever it goes from then on.
  const lacking = files.filter((f) => store.takesId(f) && store.ids.idOf(f) === undefined);
  const plan = await store.assignIds({ paths: lacking, dryRun: true });
  const ids = new Map(plan.assigned.flatMap((a) => (a.copyOf ? [] : [[a.path, a.id]])));
  const idFor = (path: string) => store.ids.idOf(path) ?? ids.get(path);
  const rewrites = rewriteHolders(await refHolders(store, app.registry, hostFiles), (t) =>
    replaceRefs(t, ({ kind, target: path, name }) => {
      const to = target(path);
      return to === undefined ? undefined : `${kind}:${idFor(path) ?? to}${name}`;
    }),
  );
  const paths = { files: existing, to: (p: string) => (p === src && isDir ? dst : target(p)) };
  const code = await codePathMoves(app, paths);
  const { problems } = await store.assignIds({ paths: [...ids.keys()] });
  for (const path of ids.keys()) {
    if (store.ids.idOf(path) === undefined) {
      const why = problems.map((p) => `"${p.path}" ${p.problem}`).join("; ");
      throw new IcicleError("icicle.bad_state", `Cannot move "${path}": ${why}.`);
    }
    const holder = idHolderOf(path, authoredKindOf(app.registry, path));
    if (holder === path || existing.has(holder)) continue;
    moved.push({ from: holder, to: `${target(path)}${holder.slice(path.length)}` });
  }
  // An id beside code goes ahead of it, so code looked for by its id is never at its old path.
  const ahead = (m: { from: string }) => Number(!m.from.endsWith(assetIdSuffix));
  moved.sort((a, b) => ahead(a) - ahead(b));
  // Every rewrite first, the files that move included, written where they are; then the moves.
  await inSteps("move", [
    ...[...rewrites, ...code.rewrites].map(
      (r) => [{ write: r.file }, writeHolder(app, r)] as const,
    ),
    ...moved.map((m) => [{ move: m.from, to: m.to }, () => store.move(m.from, m.to)] as const),
  ]);
  return {
    moved,
    rewritten: [...rewrites, ...code.rewrites]
      .filter((r) => !r.project)
      .map((r) => target(r.file) ?? r.file)
      .sort(),
    project: rewrites.some((r) => r.project),
    mentions: inOrder([...code.mentions, ...(await gamePathMentions(hostFiles, files))]),
  };
}

/** Each once, by file and line. */
function inOrder(mentions: readonly { file: string; line: number }[]) {
  const once = new Map(mentions.map((m) => [`${m.file}:${m.line}`, m]));
  return [...once.values()].sort((a, b) =>
    a.file === b.file ? a.line - b.line : a.file < b.file ? -1 : 1,
  );
}

/**
 * Copies a file, with its Import Settings, to `to`; the relative imports of copied code stay what they
 * import. Fails when either copy's path is taken.
 */
export async function copyAsset(
  app: App,
  from: string,
  to: string,
): Promise<{ copied: { from: string; to: string }[] }> {
  const store = storeOf(app);
  const existing = new Set(await store.list(""));
  const src = assetFilePath(store, from, "from");
  const dst = assetFilePath(store, to, "to");
  refusePassedOver(dst, "to");
  if (!existing.has(src)) throw unknownName("file", from, existing, "from");
  const copied = filesOf(existing, src).map((from) => ({ from, to: dst + from.slice(src.length) }));
  const taken = (p: string) => existing.has(p) || [...existing].some((q) => q.startsWith(`${p}/`));
  if (copied.some((c) => taken(c.to)))
    throw conflict("to", "names a file or directory that exists");
  // What is beside it first, so the copy imports with them; the copy gets an Asset Id of its own.
  for (const c of [...copied].reverse()) {
    let bytes = await store.read(c.from);
    if (gameCode.test(c.from)) {
      const to = (p: string) => (p === src ? dst : undefined);
      const { text } = movedCode(src, exact.decode(bytes), { files: existing, to });
      if (text !== undefined) bytes = utf8.encode(text);
    }
    await writeAssetFile(app, c.to, bytes, { create: true });
  }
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
  const clean = assetFilePath(store, path);
  const all = await store.list("");
  const deleted = all.includes(clean)
    ? filesOf(new Set(all), clean)
    : all.filter((p) => p.startsWith(`${clean}/`));
  if (deleted.length === 0) throw unknownName("file or directory", path, all, "path");
  const sources = assetSources(app.registry);
  refuseMount(sources, clean, "path");
  for (const file of deleted) {
    if (!mountIn(sources, file)?.remove) {
      throw new IcicleError("icicle.bad_state", `No Asset Source can delete "${file}".`);
    }
  }
  const gone = new Set(deleted);
  const holders = (await refHolders(store, app.registry, app.host.files)).filter(
    (h) => !gone.has(h.file),
  );
  const broken = scanRefs(store, holders, gone);
  const ids = deleted.flatMap((file) => store.ids.idOf(file) ?? []);
  // What code imports of it is what a move of it would change.
  const imports = await codePathMoves(app, {
    files: new Set(all),
    to: (p) => (gone.has(p) || p === clean ? `.deleted/${p}` : undefined),
  });
  const mentions = inOrder([
    ...[...imports.mentions, ...imports.rewritten].filter(
      ({ file }) => !file.startsWith(".deleted/") && !gone.has(file),
    ),
    ...(await gamePathMentions(app.host.files, [...deleted, ...ids])),
  ]);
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
  const {
    kind: id,
    target: source,
    name: hashName,
  } = refParts(canonical) ?? {
    kind: "",
    target: "",
    name: "",
  };
  const file = store.fileOf(source);
  const name = hashName.slice(1);
  if (name === "" || file === undefined) {
    throw invalidParams("ref", "names no Asset imported from a source file");
  }
  const kind = enabledOf(app.registry, AssetKindKind).find((k) => k.id === id);
  if (!kind?.author || !kind.extensions?.length) {
    throw invalidParams("ref", `is of kind "${id}", which has no authored file format`);
  }
  const dst = assetFilePath(store, to, "to");
  refusePassedOver(dst, "to");
  if (authoredKindOf(app.registry, dst) !== kind) {
    const endings = kind.extensions.map((e) => `"${e}"`).join(" or ");
    throw invalidParams("to", `must end with ${endings}, as "${id}" files do`);
  }
  if (await assetFileExists(store, dst)) throw conflict("to", "names a file that exists");
  const found = await store.importFile(file);
  if (!found) throw invalidParams("ref", "names no Asset imported from a source file");
  if (!found.result)
    throw invalidParams("ref", `names a file that does not import: ${found.error}`);
  const { assets } = found.result;
  const bytes = Object.hasOwn(assets, name) ? assets[name] : undefined;
  const { importer } = found;
  if (!bytes || (importer.kindOf?.(name) ?? importer.produces[0]) !== id) {
    const known = Object.keys(assets).map((n) => `${id}:${source}#${n}`);
    throw unknownName("Asset", canonical, known, "ref");
  }
  let authored: Uint8Array;
  try {
    authored = kind.author(JSON.parse(decoder.decode(bytes)), app.registry);
  } catch (e) {
    const why = (e as Error).message;
    throw new IcicleError(
      "icicle.bad_state",
      `Cannot write "${canonical}" as a "${id}" file: ${why}`,
    );
  }
  // Chosen first, so a rewrite that fails leaves no file.
  const fresh = store.takesId(dst) ? store.newId() : undefined;
  if (fresh !== undefined) authored = utf8.encode(withAssetId(decoder.decode(authored), fresh));
  const target = `${id}:${fresh ?? dst}`;
  const rewrites = rewriteHolders(await refHolders(store, app.registry, app.host.files), (t) =>
    replaceRefs(t, (r) => {
      const ref = `${r.kind}:${r.target}${r.name}`;
      return r.kind === id && store.canonical(ref) === canonical ? target : undefined;
    }),
  );
  await writeAssetFile(app, dst, authored, { create: true });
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
