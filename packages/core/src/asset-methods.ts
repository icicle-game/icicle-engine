import type { App } from "./app.ts";
import {
  type AssetHandle,
  AssetKindKind,
  authoredKindOf,
  enabledOf,
  parseAssetRef,
} from "./asset.ts";
import {
  assetFileExists,
  assetFilePath,
  authorAssetBytes,
  brokenAssetRefs,
  configureAsset,
  copyAsset,
  deleteAsset,
  extractAsset,
  invalid,
  moveAsset,
  param,
  readAssetDocument,
  storeOf,
  writeAssetFile,
} from "./asset-authoring.ts";
import { assetReferrers, cascadeRelease, unreferencedAssets } from "./asset-referrers.ts";
import { ImporterKind } from "./importer.ts";
import { type DefinedMethod, defineMethod } from "./inspection-method.ts";
import { IcicleError, type JsonObject, type JsonValue } from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { schema } from "./schema.ts";
import { isObject } from "./value-codec.ts";

const json = schema.raw<JsonValue>({});

const reloadedSchema = schema.array(
  schema.object({ ref: schema.string(), generation: schema.integer() }),
);

/** The Handle of a requested Asset, failing with icicle.unknown_name for a reference none has. */
function requested(app: App, ref: string): AssetHandle {
  const store = storeOf(app);
  const handle = param("ref", () => store.lookup(ref));
  if (handle === undefined) {
    throw new IcicleError("icicle.unknown_name", `No Asset "${ref}" has been requested.`, {
      candidates: closest(
        ref,
        store.entries().map((e) => e.ref),
      ),
      hint: "Loading it, or setting an asset field to it, requests it.",
    });
  }
  return handle;
}

export const assetMethods: readonly DefinedMethod[] = [
  defineMethod({
    id: "asset.list",
    summary: "Lists the Asset Paths of the source files under a prefix, sorted.",
    effect: "read",
    params: schema.object({ prefix: schema.optional(schema.string()) }),
    result: schema.object({ paths: schema.array(schema.string()) }),
    handle: async ({ prefix = "" }, app) => ({ paths: await storeOf(app).list(prefix) }),
  }),
  defineMethod({
    id: "asset.jobs",
    summary:
      "Counts the Asset loads and reloads under way: those reading their bytes, from Baked Data, a plain file or an import of the source file (importing), and those decoding them (baking); how many of the running batch finished (done, 0 once none runs); and the Asset Paths and errors of those that failed in the running batch, or else the last one.",
    effect: "read",
    params: schema.empty(),
    result: schema.object({
      importing: schema.integer(),
      baking: schema.integer(),
      done: schema.integer(),
      failed: schema.array(schema.object({ path: schema.string(), error: schema.string() })),
    }),
    handle: (_, app) => storeOf(app).jobs(),
  }),
  defineMethod({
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
  }),
  defineMethod({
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
  }),
  defineMethod({
    id: "asset.unreferenced",
    summary:
      "Lists, sorted, the ready Assets nothing refers to, of one Asset Kind if given; releasing them leaves no referrer without its Asset.",
    effect: "read",
    params: schema.object({ kind: schema.optional(schema.string()) }),
    result: schema.object({ refs: schema.array(schema.string()) }),
    handle({ kind }, app) {
      const kinds = enabledOf(app.registry, AssetKindKind).map((k) => k.id);
      if (kind !== undefined && !kinds.includes(kind)) {
        throw new IcicleError("icicle.unknown_name", `No Asset Kind is registered as "${kind}".`, {
          path: "kind",
          candidates: closest(kind, kinds),
        });
      }
      return { refs: unreferencedAssets(app.world, kind) };
    },
  }),
  defineMethod({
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
  }),
  defineMethod({
    id: "asset.file_changes",
    summary:
      "Reads, from a cursor, the Asset Paths of the files added, changed or removed, as the Asset Sources told of them or the App wrote them.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({ paths: schema.array(schema.string()), cursor: schema.integer() }),
    handle: ({ since = 0 }, app) => storeOf(app).fileChanges(since),
  }),
  defineMethod({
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
      const path = assetFilePath(params.path);
      const store = storeOf(app);
      // shortcut: rehashes the files its import read on every call; keep the last result per file if large glTFs make it slow.
      const found = await store.importFile(path);
      const { importer, settings, result, error } = found ?? {};
      const kindOf = importer?.kindOf ?? (() => importer?.produces[0] as string);
      const assets = Object.keys(result?.assets ?? {}).map((name) => ({
        path: name === "" ? path : `${path}#${name}`,
        kind: kindOf(name),
      }));
      const authored = authoredKindOf(app.registry, path)?.id;
      if (authored !== undefined) assets.push({ path, kind: authored });
      const requestedHere = new Map<string, AssetHandle>();
      // Then the Assets requested of the file that the import did not make, as when it fails.
      for (const { handle, ref } of store.entries()) {
        const { kind, path: asset } = parseAssetRef(ref);
        if (asset.split("#", 1)[0] !== path) continue;
        requestedHere.set(ref, handle);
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
  }),
  defineMethod({
    id: "asset.importers",
    summary:
      "Lists the Importers: the file endings each claims, the Asset Kinds it produces, and its Import Settings schema and defaults.",
    effect: "read",
    params: schema.empty(),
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
      importers: enabledOf(app.registry, ImporterKind).map((i) => ({
        id: i.id,
        version: i.version,
        extensions: [...i.extensions],
        produces: [...i.produces],
        settings: i.settings.json,
        defaults: i.defaults as JsonValue,
      })),
    }),
  }),
  defineMethod({
    id: "asset.kinds",
    summary: "Lists the Asset Kinds and the file endings of the authored files each claims.",
    effect: "read",
    params: schema.empty(),
    result: schema.object({
      kinds: schema.array(
        schema.object({ id: schema.string(), extensions: schema.array(schema.string()) }),
      ),
    }),
    handle: (_, app) => ({
      kinds: enabledOf(app.registry, AssetKindKind).map((k) => ({
        id: k.id,
        extensions: [...(k.extensions ?? [])],
      })),
    }),
  }),
  defineMethod({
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
  }),
  defineMethod({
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
  }),
  defineMethod({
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
            candidates: closest(
              ref,
              store.entries().map((e) => e.ref),
            ),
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
  }),
  defineMethod({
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
      const path = assetFilePath(params.path);
      if ("json" in params === "base64" in params) {
        throw new IcicleError(
          "icicle.invalid_params",
          "Invalid params: give exactly one of json and base64.",
        );
      }
      const bytes =
        params.base64 === undefined
          ? authorAssetBytes(app.registry, path, params.json as JsonValue)
          : param("base64", () =>
              Uint8Array.from(atob(params.base64 as string), (c) => c.charCodeAt(0)),
            );
      // shortcut: a file made between this read and the write is replaced; calls of one App run in order, so only another writer can race it.
      if (params.create && (await assetFileExists(storeOf(app), path))) {
        throw invalid("path", "names a file that exists");
      }
      return { reloaded: await writeAssetFile(app, path, bytes) };
    },
  }),
  defineMethod({
    id: "asset.preview",
    summary:
      "Gives an authored Asset, such as a Material of a .imaterial file, data decoded from JSON in place of its file's, requesting it if it was not; it takes effect at the start of a Step as a reload does, the file stays as it is, and asset.info marks it previewed. Any later reload reads the file again.",
    effect: "write",
    params: schema.object({ ref: schema.string(), json }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    async handle(params, app) {
      const store = storeOf(app);
      const ref = param("ref", () => store.canonical(params.ref));
      const { kind: id, path } = parseAssetRef(ref);
      const kind = authoredKindOf(app.registry, path);
      if (path.includes("#") || kind?.id !== id || !kind.author) {
        throw invalid("ref", "names no authored Asset: a file its Asset Kind claims and writes");
      }
      let handle: AssetHandle;
      try {
        handle = await store.previewJson(ref, params.json);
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
      return { handle, generation: store.info(handle).generation };
    },
  }),
  defineMethod({
    id: "asset.read",
    summary:
      "Reads an authored Asset, such as a .iscene or .imaterial, an Import Settings file or a .json file, parsed into JSON: a .json file as JSON, any other as TOML, or as JSON when it starts with {.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({ json }),
    handle: async ({ path }, app) => ({ json: await readAssetDocument(app, path) }),
  }),
  defineMethod({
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
    handle: ({ path, patch }, app) => configureAsset(app, path, patch),
  }),
  defineMethod({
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
    handle: ({ from, to }, app) => moveAsset(app, from, to),
  }),
  defineMethod({
    id: "asset.copy",
    summary:
      "Copies a file, with its Import Settings, to a new Asset Path; the copy imports as a file of its own. Fails when the new path, or that of its Import Settings, names a file or directory that exists.",
    effect: "write",
    params: schema.object({ from: schema.string(), to: schema.string() }),
    result: schema.object({
      copied: schema.array(schema.object({ from: schema.string(), to: schema.string() })),
    }),
    handle: ({ from, to }, app) => copyAsset(app, from, to),
  }),
  defineMethod({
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
    handle: ({ ref, to }, app) => extractAsset(app, ref, to),
  }),
  defineMethod({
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
    handle: ({ path, dryRun }, app) => deleteAsset(app, path, { dryRun }),
  }),
  defineMethod({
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
    handle: async ({ prefix = "" }, app) => ({ broken: await brokenAssetRefs(app, prefix) }),
  }),
] as never;
