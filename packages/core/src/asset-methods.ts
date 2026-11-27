import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import {
  type AssetContext,
  AssetKindKind,
  type AssetStore,
  AssetsResource,
  assetPath,
  decodeInlineAsset,
  longestClaim,
  parseAssetRef,
} from "./asset.ts";
import { assetReferrers, cascadeRelease, unreferencedAssets } from "./asset-referrers.ts";
import {
  gameMentions,
  type RefHolder,
  refHolders,
  refParts,
  replaceRefs,
  rewriteRefs,
  scanRefs,
} from "./asset-refs.ts";
import { importSettingsSuffix } from "./importer.ts";
import type { InspectionMethod } from "./inspection.ts";
import type { HostFiles } from "./plugin.ts";
import { projectManifestFile } from "./project.ts";
import {
  IcicleError,
  type InspectionMethods,
  type JsonObject,
  type JsonValue,
} from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { isObject } from "./scene.ts";
import { schema } from "./schema.ts";
import { parseDocument, TomlValueError, tomlText } from "./toml.ts";
import { mergePatch } from "./world-methods.ts";

type Params<M extends keyof InspectionMethods> = InspectionMethods[M]["params"];
type Result<M extends keyof InspectionMethods> = InspectionMethods[M]["result"];

const storeOf = (app: App): AssetStore => app.world.resource(AssetsResource) as AssetStore;

const invalid = (key: string, message: string): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${key}" ${message}.`, { path: key });

/** `f()`, failing with icicle.invalid_params at `key` when it throws. */
function param<T>(key: string, f: () => T): T {
  try {
    return f();
  } catch (e) {
    throw invalid(key, `is invalid: ${(e as Error).message.replace(/\.$/, "")}`);
  }
}

const json = schema.raw<JsonValue>({});

/** The canonical Asset Path of a file, failing at `key` for a bad one or one with a `#` name. */
function filePath(given: string, key = "path"): string {
  const path = param(key, () => assetPath(given));
  if (path.includes("#")) throw invalid(key, "names an Asset inside a file, not a file");
  return path;
}

const utf8 = new TextEncoder();

/** Whether the file exists; rejects when it cannot be read for another reason. */
const exists = (store: AssetStore, path: string): Promise<boolean> =>
  store.read(path).then(
    () => true,
    (e) => {
      if ((e as Optional<Error>)?.name === "NotFoundError") return false;
      throw e;
    },
  );

/** The holders `rewrite` changes, with their new text; icicle.bad_state when one cannot be rewritten. */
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

/** Writes a rewritten holder back: the Project Manifest through the Host's files, any other file through the Assets. */
const writeHolder = (app: App, h: RefHolder) => () =>
  h.project
    ? (app.host.files as HostFiles).write(projectManifestFile, utf8.encode(h.text))
    : storeOf(app).write(h.file, utf8.encode(h.text));

type Step = { write: string } | { move: string; to: string };

/**
 * Runs the steps in order after those `done` lists; when one fails, icicle.bad_state whose
 * `details.done` lists the steps that finished.
 */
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

/** Moves files and rewrites the references to them, as asset.move does. */
async function move(app: App, params: Params<"asset.move">): Promise<Result<"asset.move">> {
  const store = storeOf(app);
  const from = filePath(params.from, "from");
  const to = filePath(params.to, "to");
  const all = await store.list("");
  const exists = new Set(all);
  const isDir = !exists.has(from);
  const sidecar = `${from}${importSettingsSuffix}`;
  const files = isDir
    ? all.filter((p) => p.startsWith(`${from}/`))
    : [from, ...(exists.has(sidecar) ? [sidecar] : [])];
  if (files.length === 0) throw invalid("from", "names no file, nor a directory with files");
  if (to === from || to.startsWith(`${from}/`)) throw invalid("to", "is where it is, or inside it");
  const target = (file: string): Optional<string> =>
    isDir
      ? file.startsWith(`${from}/`)
        ? to + file.slice(from.length)
        : undefined
      : file === from
        ? to
        : file === sidecar
          ? `${to}${importSettingsSuffix}`
          : undefined;
  const moved = files.map((f) => ({ from: f, to: target(f) as string }));
  const claim = (f: string) => store.authoredKind(f) ?? longestClaim(store.importers(), f);
  const taken = (p: string) => exists.has(p) || all.some((q) => q.startsWith(`${p}/`));
  if (taken(to)) throw invalid("to", "names a file or directory that exists");
  for (const m of moved) {
    if (taken(m.to)) throw invalid("to", `would replace "${m.to}"`);
    const [was, now] = [claim(m.from), claim(m.to)];
    if (was !== now) {
      const name = (c: typeof was) => (c ? `"${c.id}"` : "nothing");
      throw invalid("to", `would be claimed by ${name(now)}, not ${name(was)} as "${m.from}" is`);
    }
    const source = store.mount(m.from);
    if (!source?.move || !source.write || store.mount(m.to) !== source) {
      throw new IcicleError(
        "icicle.bad_state",
        `No Asset Source can move "${m.from}" to "${m.to}".`,
      );
    }
  }
  const hostFiles = app.host.files;
  const rewrites = rewriteHolders(await refHolders(store, hostFiles), (t) =>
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
    mentions: await gameMentions(hostFiles, files),
  };
}

/** Deletes files and lists the references they leave broken, as asset.delete does. */
async function remove(app: App, params: Params<"asset.delete">): Promise<Result<"asset.delete">> {
  const store = storeOf(app);
  const path = filePath(params.path);
  const all = await store.list("");
  const sidecar = `${path}${importSettingsSuffix}`;
  const deleted = all.includes(path)
    ? [path, ...(all.includes(sidecar) ? [sidecar] : [])]
    : all.filter((p) => p.startsWith(`${path}/`));
  if (deleted.length === 0) throw invalid("path", "names no file, nor a directory with files");
  for (const file of deleted) {
    if (!store.mount(file)?.remove) {
      throw new IcicleError("icicle.bad_state", `No Asset Source can delete "${file}".`);
    }
  }
  const gone = new Set(deleted);
  const holders = (await refHolders(store, app.host.files)).filter((h) => !gone.has(h.file));
  const result = {
    deleted,
    broken: scanRefs(holders, gone),
    mentions: await gameMentions(app.host.files, deleted),
    reloaded: [] as { ref: string; generation: number }[],
  };
  if (params.dryRun) return result;
  // The store reloads the requested Assets the files fed: those of the deleted files fail.
  const handles = await store.remove(deleted).catch(async (e: Error) => {
    const missing = await Promise.all(
      deleted.map((file) =>
        exists(store, file).then(
          (there) => !there,
          () => false,
        ),
      ),
    );
    throw new IcicleError("icicle.bad_state", `The delete stopped part way: ${e.message}`, {
      details: { done: deleted.filter((_, i) => missing[i]) },
    });
  });
  result.reloaded = reloadsOf(store, handles);
  return result;
}

/** The references that name no registered kind, no file, or no Asset its file makes. */
async function brokenRefs(app: App, prefix: string): Promise<Result<"asset.broken_refs">> {
  const store = storeOf(app);
  const kinds = new Set(
    app.registry.entries(AssetKindKind).flatMap((e) => (e.enabled ? [e.id] : [])),
  );
  const listed = new Set(await store.list(""));
  const there = new Map<string, Promise<boolean>>();
  const made = new Map<string, Promise<Optional<string[]>>>();
  // A file that cannot be read is there, if broken in another way.
  const fileThere = (file: string) => listed.has(file) || exists(store, file).catch(() => true);
  const names = async (file: string) => {
    const found = await store.importFile(file);
    if (!found) return [];
    return found.result && Object.keys(found.result.assets);
  };
  const broken: Result<"asset.broken_refs">["broken"] = [];
  for (const { file, ref } of scanRefs(await refHolders(store, app.host.files, prefix))) {
    const { kind, file: target, name } = refParts(ref) as NonNullable<ReturnType<typeof refParts>>;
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
  return { broken };
}

/** The Handle of a requested Asset, failing with icicle.unknown_name for a reference none has. */
function requested(app: App, ref: string): number {
  const store = storeOf(app);
  const handle = param("ref", () => store.lookup(ref));
  if (handle === undefined) {
    throw new IcicleError("icicle.unknown_name", `No Asset "${ref}" has been requested.`, {
      candidates: closest(ref, store.refs()),
      hint: "Loading it, or setting an asset field to it, requests it.",
    });
  }
  return handle;
}

type Reloaded = { ref: string; generation: number }[];

/** The reference and generation of each Handle a change reloaded. */
const reloadsOf = (store: AssetStore, handles: readonly number[]): Reloaded =>
  handles.map((h) => {
    const { ref, generation } = store.info(h);
    return { ref, generation };
  });

const reloadedSchema = schema.array(
  schema.object({ ref: schema.string(), generation: schema.integer() }),
);

/** Writes a source file, failing with icicle.forbidden where no Asset Source may write it. */
async function write(app: App, path: string, bytes: Uint8Array): Promise<Reloaded> {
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
  new TextEncoder().encode(`${JSON.stringify(value, null, 2)}\n`);

/**
 * The file's bytes for `value`, given as the param `param`: the canonical text of the Asset Kind
 * authoring the path, or of the Import Settings of a file an Importer claims; else JSON.
 */
function authored(app: App, path: string, value: JsonValue, param = "json"): Uint8Array {
  const store = storeOf(app);
  const kind = store.authoredKind(path);
  const source = path.endsWith(importSettingsSuffix)
    ? path.slice(0, -importSettingsSuffix.length)
    : undefined;
  const importer = source === undefined ? undefined : longestClaim(store.importers(), source);
  if (!kind?.author && !importer) return jsonBytes(value);
  const what = kind?.author ? `a "${kind.id}" file` : `the Import Settings of "${source}"`;
  if (!isObject(value)) throw invalid(param, `must be an object to write ${what}`);
  try {
    return kind?.author
      ? kind.author(value, app.registry)
      : utf8.encode(tomlText(value, importer?.settings.json));
  } catch (e) {
    if (!(e instanceof TomlValueError)) throw e;
    throw invalid(`${param}.${e.path}`, e.message.slice(e.path.length + 2));
  }
}

/** An authored Asset, Import Settings or `.json` file, parsed, as asset.read gives it. */
async function readDocument(app: App, path: string): Promise<JsonValue> {
  const store = storeOf(app);
  if (
    !store.authoredKind(path)?.author &&
    !path.endsWith(importSettingsSuffix) &&
    !path.endsWith(".json")
  ) {
    throw invalid("path", "is not a document: no authored Asset, Import Settings or .json file");
  }
  const bytes = await store.read(path).catch((e: Error) => {
    if (e?.name === "NotFoundError") throw invalid("path", "names no file");
    throw e;
  });
  try {
    const text = new TextDecoder().decode(bytes);
    return path.endsWith(".json") ? JSON.parse(text) : parseDocument(text);
  } catch (e) {
    throw new IcicleError("icicle.bad_state", `Cannot read "${path}": ${(e as Error).message}`);
  }
}

/** Decodes `json` as the data of an authored Asset and gives the Asset it, as asset.preview does. */
async function preview(
  app: App,
  params: Params<"asset.preview">,
): Promise<Result<"asset.preview">> {
  const store = storeOf(app);
  const ref = param("ref", () => store.canonical(params.ref));
  const { kind: id, path } = parseAssetRef(ref);
  const kind = store.authoredKind(path);
  if (path.includes("#") || kind?.id !== id || !kind.author) {
    throw invalid("ref", "names no authored Asset: a file its Asset Kind claims and writes");
  }
  const loads: number[] = [];
  const ctx: AssetContext = {
    path,
    load: (r) => {
      const handle = store.load(r);
      loads.push(handle);
      return handle;
    },
    loadInline: (k, value) => {
      const handle = store.loadInline(decodeInlineAsset(app.registry, store.canonical, k, value));
      loads.push(handle);
      return handle;
    },
    warn: () => {},
    registry: app.registry,
  };
  let data: unknown;
  try {
    data = await kind.decode(utf8.encode(JSON.stringify(params.json)), ctx);
  } catch (e) {
    const { message, issues } = e as Error & { issues?: unknown };
    throw new IcicleError(
      "icicle.invalid_params",
      `Invalid params: "json" is invalid: ${message}`,
      {
        path: "json",
        ...(Array.isArray(issues) && { details: { issues } }),
      },
    );
  }
  const refs = store.refs();
  const handle = store.preview(
    ref,
    data,
    loads.map((h) => refs[h - 1] as string),
  );
  return { handle, generation: store.info(handle).generation };
}

/** The last asset.configure of each App's Assets, which the next one waits for. */
const configuring = new WeakMap<AssetStore, Promise<unknown>>();

/** Merges the patch into a source file's Import Settings and writes them, after the configure before it. */
function configure(
  app: App,
  path: string,
  patch: JsonObject,
): Promise<{ settings: JsonValue; reloaded: Reloaded }> {
  const store = storeOf(app);
  const run = async () => {
    const found = await store.settings(path);
    if (!found) throw invalid("path", "is a file no Importer claims");
    const settings = mergePatch(found.settings as JsonValue, patch, "patch");
    const sidecar = `${path}${importSettingsSuffix}`;
    const reloaded = await write(app, sidecar, authored(app, sidecar, settings, "patch"));
    const defaults = found.importer.defaults as JsonObject;
    return { settings: { ...defaults, ...(settings as JsonObject) }, reloaded };
  };
  const done = (configuring.get(store) ?? Promise.resolve()).catch(() => {}).then(run);
  configuring.set(store, done);
  return done;
}

const decoder = new TextDecoder();

/** Writes an imported Asset as an authored file and points references and its import at it, as asset.extract does. */
async function extract(
  app: App,
  params: Params<"asset.extract">,
): Promise<Result<"asset.extract">> {
  const store = storeOf(app);
  const ref = param("ref", () => store.canonical(params.ref));
  const { kind: id, path } = parseAssetRef(ref);
  const hash = path.indexOf("#");
  if (hash <= 0) throw invalid("ref", "names no Asset imported from a source file");
  const [file, name] = [path.slice(0, hash), path.slice(hash + 1)];
  const kind = app.registry.entries(AssetKindKind).find((e) => e.enabled && e.id === id)?.value;
  if (!kind?.author || !kind.extensions?.length) {
    throw invalid("ref", `is of kind "${id}", which has no authored file format`);
  }
  const to = filePath(params.to, "to");
  if (store.authoredKind(to) !== kind) {
    const endings = kind.extensions.map((e) => `"${e}"`).join(" or ");
    throw invalid("to", `must end with ${endings}, as "${id}" files do`);
  }
  if (await exists(store, to)) throw invalid("to", "names a file that exists");
  const found = await store.importFile(file);
  if (!found) throw invalid("ref", "names no Asset imported from a source file");
  if (!found.result) throw invalid("ref", `names a file that does not import: ${found.error}`);
  const bytes = found.result.assets[name];
  const { importer } = found;
  if (!bytes || (importer.kindOf?.(name) ?? importer.produces[0]) !== id) {
    throw invalid("ref", `names no Asset "${file}" imports to`);
  }
  let authored: Uint8Array;
  try {
    authored = kind.author(parseDocument(decoder.decode(bytes)), app.registry);
  } catch (e) {
    const why = (e as Error).message;
    throw new IcicleError("icicle.bad_state", `Cannot write "${ref}" as a "${id}" file: ${why}`);
  }
  const target = `${id}:${to}`;
  const rewrites = rewriteHolders(await refHolders(store, app.host.files), (t) =>
    replaceRefs(t, (r) => (`${r.kind}:${r.file}${r.name}` === ref ? target : undefined)),
  );
  await write(app, to, authored);
  const patch = importer.remap?.(name, target);
  let settings: Optional<JsonValue>;
  const remap = async () => {
    settings = patch && (await configure(app, file, patch)).settings;
  };
  await inSteps(
    "extract",
    [
      ...rewrites.map((r) => [{ write: r.file }, writeHolder(app, r)] as const),
      ...(patch ? [[{ write: `${file}${importSettingsSuffix}` }, remap] as const] : []),
    ],
    [{ write: to }],
  );
  return {
    path: to,
    rewritten: rewrites.map((r) => r.file).sort(),
    ...(settings !== undefined && { settings }),
  };
}

export const assetMethods: readonly InspectionMethod<never, unknown>[] = [
  {
    id: "asset.list",
    summary: "Lists the Asset Paths of the source files under a prefix, sorted.",
    effect: "read",
    params: schema.object({ prefix: schema.optional(schema.string()) }),
    result: schema.object({ paths: schema.array(schema.string()) }),
    handle: async ({ prefix = "" }, app) => ({ paths: await storeOf(app).list(prefix) }),
  } satisfies InspectionMethod<Params<"asset.list">, Result<"asset.list">>,
  {
    id: "asset.info",
    summary:
      "Describes a requested Asset: its Handle, its state, why it failed, and the import that made it.",
    effect: "read",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({
      ref: schema.string(),
      handle: schema.integer(),
      state: schema.enum("loading", "ready", "failed", "released"),
      generation: schema.integer(),
      pending: schema.boolean(),
      error: schema.optional(schema.string()),
      importer: schema.optional(schema.string()),
      settings: schema.optional(json),
      dependencies: schema.optional(schema.array(schema.string())),
      subAssets: schema.optional(schema.array(schema.string())),
      warnings: schema.optional(schema.array(schema.string())),
      cached: schema.optional(schema.literal(true)),
      previewed: schema.optional(schema.literal(true)),
      details: schema.optional(json),
    }),
    handle({ ref }, app) {
      const store = storeOf(app);
      const handle = requested(app, ref);
      const info = store.info(handle);
      const { kind } = parseAssetRef(info.ref);
      const describe = app.registry.entries(AssetKindKind).find((e) => e.id === kind)
        ?.value.describe;
      const details = info.state === "ready" ? describe?.(store.get(handle)) : undefined;
      return { handle, ...info, ...(details !== undefined && { details }) };
    },
  } satisfies InspectionMethod<Params<"asset.info">, Result<"asset.info">>,
  {
    id: "asset.referrers",
    summary:
      "Lists what refers to a requested Asset: Entity fields, Scene Instance subtrees included, Resource fields, and the Assets whose data loaded it.",
    effect: "read",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({
      referrers: schema.array(
        schema.union(
          schema.object({
            entity: schema.integer(),
            sceneId: schema.optional(schema.string()),
            component: schema.string(),
            field: schema.string(),
          }),
          schema.object({ resource: schema.string(), field: schema.string() }),
          schema.object({ asset: schema.string() }),
        ),
      ),
    }),
    handle: ({ ref }, app) => ({ referrers: assetReferrers(app.world, requested(app, ref)) }),
  } satisfies InspectionMethod<Params<"asset.referrers">, Result<"asset.referrers">>,
  {
    id: "asset.unreferenced",
    summary:
      "Lists, sorted, the ready Assets nothing refers to, of one Asset Kind if given; releasing them leaves no referrer without its Asset.",
    effect: "read",
    params: schema.object({ kind: schema.optional(schema.string()) }),
    result: schema.object({ refs: schema.array(schema.string()) }),
    handle({ kind }, app) {
      const kinds = app.registry
        .entries(AssetKindKind)
        .filter((e) => e.enabled)
        .map((e) => e.id);
      if (kind !== undefined && !kinds.includes(kind)) {
        throw new IcicleError("icicle.unknown_name", `No Asset Kind is registered as "${kind}".`, {
          path: "kind",
          candidates: closest(kind, kinds),
        });
      }
      return { refs: unreferencedAssets(app.world, kind) };
    },
  } satisfies InspectionMethod<Params<"asset.unreferenced">, Result<"asset.unreferenced">>,
  {
    id: "asset.changes",
    summary:
      "Reads, from a cursor, each load or release that took effect: the Asset, the generation of the request, and whether it loaded, failed, reloaded or was released; and each rename asset.move made, with the reference it had before.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({
      events: schema.array(
        schema.object({
          ref: schema.string(),
          handle: schema.integer(),
          generation: schema.integer(),
          event: schema.enum("loaded", "failed", "reloaded", "released", "renamed"),
          error: schema.optional(schema.string()),
          from: schema.optional(schema.string()),
        }),
      ),
      cursor: schema.integer(),
    }),
    handle: ({ since = 0 }, app) => storeOf(app).changes(since),
  } satisfies InspectionMethod<Params<"asset.changes">, Result<"asset.changes">>,
  {
    id: "asset.file_changes",
    summary:
      "Reads, from a cursor, the Asset Paths of the files added, changed or removed, as the Asset Sources told of them or the App wrote them.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({ paths: schema.array(schema.string()), cursor: schema.integer() }),
    handle: ({ since = 0 }, app) => storeOf(app).fileChanges(since),
  } satisfies InspectionMethod<Params<"asset.file_changes">, Result<"asset.file_changes">>,
  {
    id: "asset.file",
    summary:
      "Imports a source file afresh: the Importer that claims it, its Import Settings, why the import failed, and its Assets, those it imports to and those requested of it, with kind and state. For a file an Asset Kind claims, that kind, and the file as its Asset.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({
      path: schema.string(),
      kind: schema.optional(schema.string()),
      importer: schema.optional(schema.string()),
      settings: schema.optional(json),
      error: schema.optional(schema.string()),
      dependencies: schema.optional(schema.array(schema.string())),
      warnings: schema.optional(schema.array(schema.string())),
      assets: schema.array(
        schema.object({
          path: schema.string(),
          kind: schema.string(),
          state: schema.optional(schema.enum("loading", "ready", "failed", "released")),
        }),
      ),
    }),
    async handle(params, app) {
      const path = filePath(params.path);
      const store = storeOf(app);
      // shortcut: rehashes the files its import read on every call; keep the last result per file if large glTFs make it slow.
      const found = await store.importFile(path);
      const { importer, settings, result, error } = found ?? {};
      const kindOf = importer?.kindOf ?? (() => importer?.produces[0] as string);
      const assets = Object.keys(result?.assets ?? {}).map((name) => ({
        path: name === "" ? path : `${path}#${name}`,
        kind: kindOf(name),
      }));
      const authored = store.authoredKind(path)?.id;
      if (authored !== undefined) assets.push({ path, kind: authored });
      const requestedHere = new Map<string, number>();
      // Then the Assets requested of the file that the import did not make, as when it fails.
      for (const [i, ref] of store.refs().entries()) {
        const { kind, path: asset } = parseAssetRef(ref);
        if (asset.split("#", 1)[0] !== path) continue;
        requestedHere.set(ref, i + 1);
        if (!assets.some((a) => a.kind === kind && a.path === asset)) {
          assets.push({ path: asset, kind });
        }
      }
      return {
        path,
        ...(authored !== undefined && { kind: authored }),
        ...(importer && { importer: `${importer.id}@${importer.version}` }),
        ...(settings !== undefined && { settings: settings as JsonValue }),
        ...(error !== undefined && { error }),
        ...(result && { dependencies: [...result.reads] }),
        ...(result && result.warnings.length > 0 && { warnings: [...result.warnings] }),
        assets: assets.map((a) => {
          const handle = requestedHere.get(`${a.kind}:${a.path}`);
          return { ...a, ...(handle !== undefined && { state: store.info(handle).state }) };
        }),
      };
    },
  } satisfies InspectionMethod<Params<"asset.file">, Result<"asset.file">>,
  {
    id: "asset.importers",
    summary:
      "Lists the Importers: the file endings each claims, the Asset Kinds it produces, and its Import Settings schema and defaults.",
    effect: "read",
    params: schema.object({}),
    result: schema.object({
      importers: schema.array(
        schema.object({
          id: schema.string(),
          version: schema.integer(),
          extensions: schema.array(schema.string()),
          produces: schema.array(schema.string()),
          settings: json,
          defaults: json,
        }),
      ),
    }),
    handle: (_, app) => ({
      importers: storeOf(app)
        .importers()
        .map((i) => ({
          id: i.id,
          version: i.version,
          extensions: [...i.extensions],
          produces: [...i.produces],
          settings: i.settings.json,
          defaults: i.defaults as JsonValue,
        })),
    }),
  } satisfies InspectionMethod<Params<"asset.importers">, Result<"asset.importers">>,
  {
    id: "asset.kinds",
    summary: "Lists the Asset Kinds and the file endings of the authored files each claims.",
    effect: "read",
    params: schema.object({}),
    result: schema.object({
      kinds: schema.array(
        schema.object({ id: schema.string(), extensions: schema.array(schema.string()) }),
      ),
    }),
    handle: (_, app) => ({
      kinds: app.registry
        .entries(AssetKindKind)
        .filter((e) => e.enabled)
        .map((e) => ({ id: e.id, extensions: [...(e.value.extensions ?? [])] })),
    }),
  } satisfies InspectionMethod<Params<"asset.kinds">, Result<"asset.kinds">>,
  {
    id: "asset.load",
    summary:
      "Requests an Asset unless it has been already; its data takes effect at the start of a Step.",
    effect: "write",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    handle({ ref }, app) {
      const handle = param("ref", () => app.assets.load(ref));
      return { handle, generation: app.assets.info(handle).generation };
    },
  } satisfies InspectionMethod<Params<"asset.load">, Result<"asset.load">>,
  {
    id: "asset.reload",
    summary:
      "Reads an Asset again; the new data replaces the old under the same Handle at the start of a Step.",
    effect: "write",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    handle({ ref }, app) {
      const handle = param("ref", () => app.assets.reload(ref));
      return { handle, generation: app.assets.info(handle).generation };
    },
  } satisfies InspectionMethod<Params<"asset.reload">, Result<"asset.reload">>,
  {
    id: "asset.release",
    summary:
      "Drops a requested Asset's data at the start of a Step; its Handle stays, and a load before then undoes the release. With cascade, also releases each dependency its data loaded, transitively, that nothing but Assets of this release refers to, and lists the releases it queued.",
    effect: "write",
    params: schema.object({ ref: schema.string(), cascade: schema.optional(schema.boolean()) }),
    result: schema.object({
      handle: schema.integer(),
      generation: schema.integer(),
      released: schema.optional(schema.array(schema.string())),
    }),
    handle({ ref, cascade }, app) {
      const store = storeOf(app);
      const handle = param("ref", () => store.lookup(ref));
      if (handle === undefined) {
        throw new IcicleError(
          "icicle.invalid_params",
          'Invalid params: "ref" names no requested Asset.',
          {
            path: "ref",
            candidates: closest(ref, store.refs()),
          },
        );
      }
      if (!cascade) {
        store.release(ref);
        return { handle, generation: store.info(handle).generation };
      }
      const released = cascadeRelease(app.world, ref);
      return { handle, generation: store.info(handle).generation, released };
    },
  } satisfies InspectionMethod<Params<"asset.release">, Result<"asset.release">>,
  {
    id: "asset.write",
    summary:
      "Writes a source file, given as JSON or base64 bytes, through the Asset Source that mounts its path; the requested Assets it feeds reload, taking effect at the start of a Step. JSON for a file an Asset Kind authors, such as .iscene or .imaterial, or for the .iimport of a file an Importer claims, is written as its canonical TOML, unchecked. With create, fails when the file exists. Lists the reloads it queued.",
    effect: "write",
    params: schema.object({
      path: schema.string(),
      json: schema.optional(json),
      base64: schema.optional(schema.string()),
      create: schema.optional(schema.literal(true)),
    }),
    result: schema.object({ reloaded: reloadedSchema }),
    async handle(params, app) {
      const path = filePath(params.path);
      if ("json" in params === "base64" in params) {
        throw new IcicleError(
          "icicle.invalid_params",
          "Invalid params: give exactly one of json and base64.",
        );
      }
      const bytes =
        params.base64 === undefined
          ? authored(app, path, params.json as JsonValue)
          : param("base64", () =>
              Uint8Array.from(atob(params.base64 as string), (c) => c.charCodeAt(0)),
            );
      // shortcut: a file made between this read and the write is replaced; calls of one App run in order, so only another writer can race it.
      if (params.create && (await exists(storeOf(app), path))) {
        throw invalid("path", "names a file that exists");
      }
      return { reloaded: await write(app, path, bytes) };
    },
  } satisfies InspectionMethod<Params<"asset.write">, Result<"asset.write">>,
  {
    id: "asset.preview",
    summary:
      "Gives an authored Asset, such as a Material of a .imaterial file, data decoded from JSON in place of its file's, requesting it if it was not; it takes effect at the start of a Step as a reload does, the file stays as it is, and asset.info marks it previewed. Any later reload reads the file again.",
    effect: "write",
    params: schema.object({ ref: schema.string(), json }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    handle: (params, app) => preview(app, params),
  } satisfies InspectionMethod<Params<"asset.preview">, Result<"asset.preview">>,
  {
    id: "asset.read",
    summary:
      "Reads an authored Asset, such as a .iscene or .imaterial, an Import Settings file or a .json file, parsed into JSON: a .json file as JSON, any other as TOML, or as JSON when it starts with {.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({ json }),
    handle: async (params, app) => ({ json: await readDocument(app, filePath(params.path)) }),
  } satisfies InspectionMethod<Params<"asset.read">, Result<"asset.read">>,
  {
    id: "asset.configure",
    summary:
      "Changes a source file's Import Settings by a JSON Merge Patch of those in effect and writes them to its .iimport; an object patches an array item by item, keyed by index. Calls apply one at a time, each over what the one before wrote. The file's requested Assets reload with them, taking effect at the start of a Step; it lists the reloads it queued.",
    effect: "write",
    params: schema.object({
      path: schema.string(),
      patch: schema.raw<JsonObject>({ type: "object" }, (v, path) =>
        isObject(v) ? undefined : { path, message: "must be an object" },
      ),
    }),
    result: schema.object({ settings: json, reloaded: reloadedSchema }),
    handle: (params, app) => configure(app, filePath(params.path), params.patch),
  } satisfies InspectionMethod<Params<"asset.configure">, Result<"asset.configure">>,
  {
    id: "asset.move",
    summary:
      "Moves a file, with its Import Settings, or a directory, then rewrites in place the references to what moved in every authored Asset, Import Settings and the Project Manifest, keeping their formatting; running Assets keep their Handles under the new references. Lists the lines of the Game's code that mention an old path, which it never changes.",
    effect: "write",
    params: schema.object({ from: schema.string(), to: schema.string() }),
    result: schema.object({
      moved: schema.array(schema.object({ from: schema.string(), to: schema.string() })),
      rewritten: schema.array(schema.string()),
      project: schema.boolean(),
      mentions: schema.array(schema.object({ file: schema.string(), line: schema.integer() })),
    }),
    handle: (params, app) => move(app, params),
  } satisfies InspectionMethod<Params<"asset.move">, Result<"asset.move">>,
  {
    id: "asset.extract",
    summary:
      "Writes an imported Asset, such as a model's Material or #scene, as the authored file `to` of its kind, in canonical form, and rewrites in place the references to it in every authored Asset, Import Settings and the Project Manifest. When the source file's Importer can remap the Asset, as the glTF Importer does a Material, also writes that remap to its Import Settings. The requested Assets the written files feed reload, so the model's import refers to the new file from the start of a Step.",
    effect: "write",
    params: schema.object({ ref: schema.string(), to: schema.string() }),
    result: schema.object({
      path: schema.string(),
      rewritten: schema.array(schema.string()),
      settings: schema.optional(json),
    }),
    handle: (params, app) => extract(app, params),
  } satisfies InspectionMethod<Params<"asset.extract">, Result<"asset.extract">>,
  {
    id: "asset.delete",
    summary:
      "Deletes a file, with its Import Settings, or a directory, and lists the references to what it deleted left in the other authored Assets, Import Settings and the Project Manifest, and the lines of the Game's code that mention a deleted path, which it never changes. With dryRun, only lists. Requested Assets of the deleted files reload, and so fail, at the start of a Step.",
    effect: "write",
    params: schema.object({ path: schema.string(), dryRun: schema.optional(schema.boolean()) }),
    result: schema.object({
      deleted: schema.array(schema.string()),
      broken: schema.array(schema.object({ file: schema.string(), ref: schema.string() })),
      mentions: schema.array(schema.object({ file: schema.string(), line: schema.integer() })),
      reloaded: reloadedSchema,
    }),
    handle: (params, app) => remove(app, params),
  } satisfies InspectionMethod<Params<"asset.delete">, Result<"asset.delete">>,
  {
    id: "asset.broken_refs",
    summary:
      "Lists the references, in authored Assets, Import Settings and the Project Manifest (under a prefix if given), that name a file that is missing, an Asset its file does not make, or an Asset Kind none registered.",
    effect: "read",
    params: schema.object({ prefix: schema.optional(schema.string()) }),
    result: schema.object({
      broken: schema.array(
        schema.object({
          file: schema.string(),
          ref: schema.string(),
          reason: schema.enum("missing_file", "missing_asset", "unknown_kind"),
        }),
      ),
    }),
    handle: ({ prefix = "" }, app) => brokenRefs(app, prefix),
  } satisfies InspectionMethod<Params<"asset.broken_refs">, Result<"asset.broken_refs">>,
] as never;
