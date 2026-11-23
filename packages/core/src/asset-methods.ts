import type { App } from "./app.ts";
import { type AssetStore, AssetsResource, assetPath, parseAssetRef } from "./asset.ts";
import { assetReferrers, unreferencedAssets } from "./asset-referrers.ts";
import type { InspectionMethod } from "./inspection.ts";
import { IcicleError, type InspectionMethods, type JsonValue } from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { schema } from "./schema.ts";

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

/** The canonical Asset Path of a source file, failing at `path` for a bad one or one with a `#` name. */
function filePath(given: string): string {
  const path = param("path", () => assetPath(given));
  if (path.includes("#")) throw invalid("path", "names an Asset inside a file, not a file");
  return path;
}

/** The Handle of a requested Asset, failing with icicle.unknown_name for a reference none has. */
function requested(app: App, ref: string): number {
  const store = storeOf(app);
  const refs = store.refs();
  const handle = refs.indexOf(param("ref", () => store.canonical(ref))) + 1;
  if (handle === 0) {
    throw new IcicleError("icicle.unknown_name", `No Asset "${ref}" has been requested.`, {
      candidates: closest(ref, refs),
      hint: "Loading it, or setting an asset field to it, requests it.",
    });
  }
  return handle;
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
    }),
    handle({ ref }, app) {
      const handle = requested(app, ref);
      return { handle, ...storeOf(app).info(handle) };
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
    handle: ({ kind }, app) => ({ refs: unreferencedAssets(app.world, kind) }),
  } satisfies InspectionMethod<Params<"asset.unreferenced">, Result<"asset.unreferenced">>,
  {
    id: "asset.changes",
    summary:
      "Reads, from a cursor, each load or release that took effect: the Asset, the generation of the request, and whether it loaded, failed, reloaded or was released.",
    effect: "read",
    params: schema.object({ since: schema.optional(schema.integer()) }),
    result: schema.object({
      events: schema.array(
        schema.object({
          ref: schema.string(),
          handle: schema.integer(),
          generation: schema.integer(),
          event: schema.enum("loaded", "failed", "reloaded", "released"),
          error: schema.optional(schema.string()),
        }),
      ),
      cursor: schema.integer(),
    }),
    handle: ({ since = 0 }, app) => storeOf(app).changes(since),
  } satisfies InspectionMethod<Params<"asset.changes">, Result<"asset.changes">>,
  {
    id: "asset.file",
    summary:
      "Imports a source file afresh: the Importer that claims it, its Import Settings, why the import failed, and its Assets, those it imports to and those requested of it, with kind and state.",
    effect: "read",
    params: schema.object({ path: schema.string() }),
    result: schema.object({
      path: schema.string(),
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
      // shortcut: imports the file on every call; keep the last import per file if large glTFs make it slow.
      const found = await store.importFile(path);
      const { importer, settings, result, error } = found ?? {};
      const kindOf = importer?.kindOf ?? (() => importer?.produces[0] as string);
      const assets = Object.keys(result?.assets ?? {}).map((name) => ({
        path: name === "" ? path : `${path}#${name}`,
        kind: kindOf(name),
      }));
      const refs = store.refs();
      // Then the Assets requested of the file that the import did not make, as when it fails.
      for (const ref of refs) {
        const { kind, path: asset } = parseAssetRef(ref);
        const listed = assets.some((a) => a.kind === kind && a.path === asset);
        if (asset.split("#", 1)[0] === path && !listed) assets.push({ path: asset, kind });
      }
      return {
        path,
        ...(importer && { importer: `${importer.id}@${importer.version}` }),
        ...(settings !== undefined && { settings: settings as JsonValue }),
        ...(error !== undefined && { error }),
        ...(result && { dependencies: [...result.reads] }),
        ...(result && result.warnings.length > 0 && { warnings: [...result.warnings] }),
        assets: assets.map((a) => {
          const handle = refs.indexOf(`${a.kind}:${a.path}`) + 1;
          return { ...a, ...(handle > 0 && { state: store.info(handle).state }) };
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
      "Drops a requested Asset's data at the start of a Step; its Handle stays, and a load before then undoes the release.",
    effect: "write",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({ handle: schema.integer(), generation: schema.integer() }),
    handle({ ref }, app) {
      const store = storeOf(app);
      const refs = store.refs();
      const handle = refs.indexOf(param("ref", () => store.canonical(ref))) + 1;
      if (handle === 0) {
        throw new IcicleError(
          "icicle.invalid_params",
          'Invalid params: "ref" names no requested Asset.',
          {
            path: "ref",
            candidates: closest(ref, refs),
          },
        );
      }
      store.release(ref);
      return { handle, generation: store.info(handle).generation };
    },
  } satisfies InspectionMethod<Params<"asset.release">, Result<"asset.release">>,
  {
    id: "asset.write",
    summary:
      "Writes a source file, given as JSON or base64 bytes, through the Asset Source that mounts its path.",
    effect: "write",
    params: schema.object({
      path: schema.string(),
      json: schema.optional(json),
      base64: schema.optional(schema.string()),
    }),
    result: schema.literal(null),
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
          ? new TextEncoder().encode(`${JSON.stringify(params.json, null, 2)}\n`)
          : param("base64", () =>
              Uint8Array.from(atob(params.base64 as string), (c) => c.charCodeAt(0)),
            );
      try {
        await storeOf(app).write(path, bytes);
      } catch (e) {
        // The store's RangeError means no Asset Source may write the path.
        if (e instanceof RangeError) throw new IcicleError("icicle.forbidden", e.message);
        throw e;
      }
      return null;
    },
  } satisfies InspectionMethod<Params<"asset.write">, Result<"asset.write">>,
] as never;
