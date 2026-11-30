import type { App } from "./app.ts";
import { type AssetHandle, AssetKindKind, authoredKindOf, enabledOf } from "./asset.ts";
import {
  assetFileExists,
  assetFilePath,
  assignAssetIds,
  authorAssetBytes,
  brokenAssetRefs,
  configureAsset,
  copyAsset,
  deleteAsset,
  extractAsset,
  moveAsset,
  param,
  readAssetDocument,
  refusePassedOver,
  storeOf,
  writeAssetFile,
} from "./asset-authoring.ts";
import { isAssetId } from "./asset-id.ts";
import { assetPath, parseAssetRef, splitName, withCanonicalRefs } from "./asset-ref.ts";
import { assetReferrers, cascadeRelease, unreferencedAssets } from "./asset-referrers.ts";
import { ImporterKind, importSettingsSuffix } from "./importer.ts";
import { defineMethod } from "./inspection-method.ts";
import type { JsonObject, JsonValue } from "./protocol-client.ts";
import { conflict, invalidParams, unknownName } from "./protocol-error.ts";
import type { Registrable } from "./registry.ts";
import { schema } from "./schema.ts";
import { isObject } from "./value-codec.ts";

const json = schema.raw<JsonValue>({});

const look = schema.optional(
  schema.object({
    label: schema.optional(schema.string()),
    icon: schema.optional(schema.string()),
    hue: schema.optional(schema.string()),
  }),
);

const reloadedSchema = schema.array(
  schema.object({ ref: schema.string(), generation: schema.integer() }),
);

/** The Handle of a requested Asset, failing with icicle.unknown_name for a reference none has. */
function requested(app: App, ref: string): AssetHandle {
  const store = storeOf(app);
  const handle = param("ref", () => store.lookup(ref));
  if (handle === undefined) {
    const known = store.entries().map((e) => e.ref);
    throw unknownName("requested Asset", ref, known, "ref", {
      hint: "Loading it, or setting an asset field to it, requests it.",
    });
  }
  return handle;
}

export const assetMethods: readonly Registrable[] = [
  defineMethod({
    id: "asset.list",
    summary:
      "Lists the source files under a prefix, sorted by Asset Path: each with its Asset Id, if it has one, and for a file an Asset Kind claims, that kind.",
    effect: "read",
    params: schema.object({ prefix: schema.optional(schema.string()) }),
    result: schema.object({
      files: schema.array(
        schema.object({
          path: schema.string(),
          id: schema.optional(schema.string()),
          kind: schema.optional(schema.string()),
        }),
      ),
    }),
    async handle({ prefix = "" }, app) {
      const store = storeOf(app);
      const paths = await store.list(prefix);
      return {
        files: paths.map((path) => {
          const id = store.ids.idOf(path);
          const kind = authoredKindOf(app.registry, path)?.id;
          return { path, ...(id !== undefined && { id }), ...(kind !== undefined && { kind }) };
        }),
      };
    },
  }),
  defineMethod({
    id: "asset.resolve",
    summary:
      "Says which Asset a reference, by Asset Id or Asset Path, or a bare id or path names: its canonical reference, when an Asset Kind is known, the id and path of its file, absent when there is none, and the kind. Of an id whose file is gone, lastPath is where it was.",
    effect: "read",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({
      ref: schema.optional(schema.string()),
      id: schema.optional(schema.string()),
      path: schema.optional(schema.string()),
      kind: schema.optional(schema.string()),
      lastPath: schema.optional(schema.string()),
    }),
    async handle(params, app) {
      const store = storeOf(app);
      await store.refreshIds();
      const given = params.ref.includes(":")
        ? parseAssetRef(param("ref", () => store.canonical(params.ref)))
        : { kind: undefined, path: param("ref", () => assetPath(params.ref)) };
      const [target, name] = splitName(given.path);
      if (target === "") return { ref: params.ref, kind: given.kind };
      const id = isAssetId(target) ? target : store.ids.idOf(target);
      const file = store.fileOf(target);
      const kind =
        given.kind ??
        (file !== undefined && name === "" ? authoredKindOf(app.registry, file)?.id : undefined);
      const lastPath = file === undefined ? store.ids.lastPathOf(target) : undefined;
      return {
        ...(kind !== undefined && { ref: `${kind}:${id ?? target}${name}`, kind }),
        ...(id !== undefined && { id }),
        ...(file !== undefined && { path: file + name }),
        ...(lastPath !== undefined && { lastPath: lastPath + name }),
      };
    },
  }),
  defineMethod({
    id: "asset.assign_ids",
    summary:
      "Gives each file an Asset Kind or Importer claims an Asset Id when it has none, at the start of an authored file or of a source file's Import Settings, or in a `.uid` file beside code, and each copy of a file one of its own, then rewrites in place the references by path in authored Assets, Import Settings and the Project Manifest as ones by id. With paths, only gives those files ids; with dryRun, only lists; with fix, of files that came with one id the one with the shortest path keeps it. Lists the files it gave ids, those whose ids it could not settle and why, and the files it rewrote.",
    effect: "write",
    params: schema.object({
      paths: schema.optional(schema.array(schema.string())),
      dryRun: schema.optional(schema.boolean()),
      fix: schema.optional(schema.boolean()),
    }),
    result: schema.object({
      assigned: schema.array(
        schema.object({
          path: schema.string(),
          id: schema.string(),
          copyOf: schema.optional(schema.string()),
          restored: schema.optional(schema.literal(true)),
        }),
      ),
      problems: schema.array(schema.object({ path: schema.string(), problem: schema.string() })),
      rewritten: schema.array(schema.string()),
    }),
    handle: ({ paths, ...options }, app) =>
      assignAssetIds(app, {
        ...options,
        ...(paths && { paths: paths.map((p) => assetFilePath(storeOf(app), p, "paths")) }),
      }),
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
      "Describes a requested Asset: its canonical reference, its Asset Path and the Asset Id of its file, its Handle, its state, why it failed, and the import that made it.",
    effect: "read",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({
      ref: schema.string(),
      path: schema.optional(schema.string()),
      id: schema.optional(schema.string()),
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
      const describe = app.registry.entry(AssetKindKind, kind)?.value.describe;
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
        throw unknownName("Asset Kind", kind, kinds, "kind");
      }
      return { refs: unreferencedAssets(app.world, kind) };
    },
  }),
  defineMethod({
    id: "asset.changes",
    summary:
      "Reads, from a cursor, each load or release that took effect: the Asset, the generation of the request, and whether it loaded, failed, reloaded or was released; and each rename of one by path, when its file got an Asset Id or moved without one, with the reference it had before.",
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
    handle: ({ since }, app) => storeOf(app).changes(since),
  }),
  defineMethod({
    id: "asset.file_changes",
    summary:
      "Reads, from a cursor, the Asset Paths of the files added, changed or removed, as the Asset Sources told of them or the App wrote them.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({ paths: schema.array(schema.string()), cursor: schema.integer() }),
    handle: ({ since }, app) => storeOf(app).fileChanges(since),
  }),
  defineMethod({
    id: "asset.file",
    summary:
      "Imports a source file afresh: the Importer that claims it, its Import Settings, why the import failed, and its Assets, those it imports to and those requested of it, with kind and state. For a file an Asset Kind claims, that kind, and the file as its Asset.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({
      path: schema.string(),
      id: schema.optional(schema.string()),
      kind: schema.optional(schema.string()),
      importer: schema.optional(schema.string()),
      settings: schema.optional(json),
      error: schema.optional(schema.string()),
      dependencies: schema.optional(schema.array(schema.string())),
      warnings: schema.optional(schema.array(schema.string())),
      assets: schema.array(
        schema.object({
          ref: schema.string(),
          path: schema.string(),
          kind: schema.string(),
          state: schema.optional(schema.enum("loading", "ready", "failed", "released")),
        }),
      ),
    }),
    async handle(params, app) {
      const store = storeOf(app);
      const path = assetFilePath(store, params.path);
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
        const { kind } = parseAssetRef(ref);
        const asset = store.info(handle).path;
        if (asset?.split("#", 1)[0] !== path) continue;
        requestedHere.set(ref, handle);
        if (!assets.some((a) => a.kind === kind && a.path === asset)) {
          assets.push({ path: asset, kind });
        }
      }
      const id = store.ids.idOf(path);
      return {
        path,
        ...(id !== undefined && { id }),
        ...(authored !== undefined && { kind: authored }),
        ...(importer && { importer: `${importer.id}@${importer.version}` }),
        ...(settings !== undefined && { settings: settings as JsonValue }),
        ...(error !== undefined && { error }),
        ...(result && { dependencies: [...result.reads] }),
        ...(result && result.warnings.length > 0 && { warnings: [...result.warnings] }),
        assets: assets.map((a) => {
          const ref = `${a.kind}:${id ?? path}${a.path.slice(path.length)}`;
          const handle = requestedHere.get(ref);
          return { ref, ...a, ...(handle !== undefined && { state: store.info(handle).state }) };
        }),
      };
    },
  }),
  defineMethod({
    id: "asset.importers",
    summary:
      "Lists the Importers: the file endings each claims, the Asset Kinds it produces, the look it declares, and its Import Settings schema and defaults.",
    effect: "read",
    params: schema.empty(),
    result: schema.object({
      importers: schema.array(
        schema.object({
          id: schema.string(),
          version: schema.integer(),
          extensions: schema.array(schema.string()),
          produces: schema.array(schema.string()),
          look,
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
        ...(i.look && { look: i.look }),
        settings: i.settings.json,
        defaults: i.defaults as JsonValue,
      })),
    }),
  }),
  defineMethod({
    id: "asset.kinds",
    summary:
      "Lists the Asset Kinds, the file endings of the authored files each claims, and the look it declares.",
    effect: "read",
    params: schema.empty(),
    result: schema.object({
      kinds: schema.array(
        schema.object({ id: schema.string(), extensions: schema.array(schema.string()), look }),
      ),
    }),
    handle: (_, app) => ({
      kinds: enabledOf(app.registry, AssetKindKind).map((k) => ({
        id: k.id,
        extensions: [...(k.extensions ?? [])],
        ...(k.look && { look: k.look }),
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
      const handle = requested(app, ref);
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
      "Writes a source file, given as JSON, text or base64 bytes, through the Asset Source that mounts its path; the requested Assets it feeds reload, taking effect at the start of a Step. JSON for a file an Asset Kind claims, such as a .scene or .material, or for a .import, .uid or .toml file is written as TOML, in the canonical text of a kind that has one and of the .import of a file an Importer claims, unchecked; any other as JSON. References by path in the JSON are written by id. A file keeps its Asset Id; with create, it gets a new one, and the write fails when the file exists. Lists the reloads it queued.",
    effect: "write",
    params: schema.object({
      path: schema.string(),
      json: schema.optional(json),
      text: schema.optional(schema.string()),
      base64: schema.optional(schema.string()),
      create: schema.optional(schema.literal(true)),
    }),
    result: schema.object({ reloaded: reloadedSchema }),
    async handle(params, app) {
      const store = storeOf(app);
      const path = assetFilePath(store, params.path);
      if (["json", "text", "base64"].filter((key) => key in params).length !== 1) {
        throw invalidParams("", "must give exactly one of json, text and base64");
      }
      const bytes =
        params.text !== undefined
          ? new TextEncoder().encode(params.text)
          : params.base64 === undefined
            ? authorAssetBytes(
                app.registry,
                path,
                // Only what holds references to Assets: a string of another file may merely look like one.
                store.takesId(path) || path.endsWith(importSettingsSuffix)
                  ? withCanonicalRefs(params.json as JsonValue, store.canonical)
                  : (params.json as JsonValue),
              )
            : param("base64", () =>
                Uint8Array.from(atob(params.base64 as string), (c) => c.charCodeAt(0)),
              );
      if (params.create) refusePassedOver(path, "path");
      // shortcut: a file made between this read and the write is replaced; calls of one App run in order, so only another writer can race it.
      if (params.create && (await assetFileExists(store, path))) {
        throw conflict("path", "names a file that exists");
      }
      return { reloaded: await writeAssetFile(app, path, bytes, { create: params.create }) };
    },
  }),
  defineMethod({
    id: "asset.preview",
    summary:
      "Gives an authored Asset, such as a Material of a .material file, data decoded from JSON in place of its file's, requesting it if it was not; it takes effect at the start of a Step as a reload does, the file stays as it is, and asset.info marks it previewed. Any later reload reads the file again.",
    effect: "write",
    params: schema.object({ ref: schema.string(), json }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    async handle(params, app) {
      const store = storeOf(app);
      const ref = param("ref", () => store.canonical(params.ref));
      const { kind: id, path } = parseAssetRef(ref);
      const file = path.includes("#") ? undefined : store.fileOf(path);
      const kind = file === undefined ? undefined : authoredKindOf(app.registry, file);
      if (kind?.id !== id || !kind.author) {
        throw invalidParams(
          "ref",
          "names no authored Asset: a file its Asset Kind claims and writes",
        );
      }
      let handle: AssetHandle;
      try {
        handle = await store.previewJson(ref, params.json);
      } catch (e) {
        const { message, issues } = e as Error & { issues?: unknown };
        throw invalidParams("json", `is invalid: ${message}`, {
          ...(Array.isArray(issues) && { details: { issues } }),
        });
      }
      return { handle, generation: store.info(handle).generation };
    },
  }),
  defineMethod({
    id: "asset.read",
    summary:
      "Reads an authored Asset, such as a .scene or .material, an Import Settings file or a .json file, parsed into JSON: a .json file as JSON, any other as TOML.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({ json }),
    handle: async ({ path }, app) => ({ json: await readAssetDocument(app, path) }),
  }),
  defineMethod({
    id: "asset.configure",
    summary:
      "Changes a source file's Import Settings by a JSON Merge Patch of those in effect and writes them to its .import; an object patches an array item by item, keyed by index. Calls apply one at a time, each over what the one before wrote. The file's requested Assets reload with them, taking effect at the start of a Step; it lists the reloads it queued.",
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
      "Moves a file, with its Import Settings and the file of its id, or a directory. Its Asset Id, which a file without one gets first, goes with it, so references hold and running Assets keep their Handles; references to it by path in authored Assets, Import Settings and the Project Manifest are rewritten by id in place, keeping their formatting. Relative paths in the imports of code, the moved code's own and others', are rewritten to name the same files. Lists the lines of code and HTML that name a moved file in another way, such as by an old path or a path put together at run time, which it never changes.",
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
      "Copies a file, with its Import Settings, to a new Asset Path; the copy has an Asset Id of its own, and the relative imports of copied code stay what they import. Fails when the new path, or that of a file beside it, names a file or directory that exists.",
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
      "Writes an imported Asset, such as a model's Material or #scene, as the authored file `to` of its kind, in canonical form with an Asset Id of its own, and rewrites in place the references to it in every authored Asset, Import Settings and the Project Manifest. When the source file's Importer can remap the Asset, as the glTF Importer does a Material, also writes that remap to its Import Settings. The requested Assets the written files feed reload, so the model's import refers to the new file from the start of a Step.",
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
      "Deletes a file, with its Import Settings and the file of its id, or a directory, and lists the references to what it deleted left in the other authored Assets, Import Settings and the Project Manifest, and the lines of the Game's code that mention a deleted path, which it never changes. With dryRun, only lists. Requested Assets of the deleted files reload, and so fail, at the start of a Step.",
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
      "Lists the references, in authored Assets, Import Settings, the Project Manifest and by id in the Game's code (only files under a prefix if given), that name an Asset Kind none registered, an Asset Id no file or several have, a file by path that takes an id (with the reference to write instead), a file that is missing, an Asset its file does not make, or one of another kind; and the files with an id another has too.",
    effect: "read",
    params: schema.object({ prefix: schema.optional(schema.string()) }),
    result: schema.object({
      broken: schema.array(
        schema.object({
          file: schema.string(),
          line: schema.optional(schema.integer()),
          ref: schema.string(),
          reason: schema.enum(
            "unknown_kind",
            "unknown_id",
            "duplicate_id",
            "path_ref",
            "missing_file",
            "missing_asset",
            "wrong_kind",
          ),
          path: schema.optional(schema.string()),
          fix: schema.optional(schema.string()),
          candidates: schema.optional(schema.array(schema.string())),
        }),
      ),
    }),
    handle: async ({ prefix = "" }, app) => ({ broken: await brokenAssetRefs(app, prefix) }),
  }),
];
