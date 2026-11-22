import type { App } from "./app.ts";
import { type AssetStore, AssetsResource, assetPath } from "./asset.ts";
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
      error: schema.optional(schema.string()),
      importer: schema.optional(schema.string()),
      settings: schema.optional(json),
      dependencies: schema.optional(schema.array(schema.string())),
      subAssets: schema.optional(schema.array(schema.string())),
      warnings: schema.optional(schema.array(schema.string())),
    }),
    handle({ ref }, app) {
      const store = storeOf(app);
      const refs = store.refs();
      const handle = refs.indexOf(param("ref", () => store.canonical(ref))) + 1;
      if (handle === 0) {
        throw new IcicleError("icicle.unknown_name", `No Asset "${ref}" has been requested.`, {
          candidates: closest(ref, refs),
          hint: "Loading it, or setting an asset field to it, requests it.",
        });
      }
      return { handle, ...store.info(handle) };
    },
  } satisfies InspectionMethod<Params<"asset.info">, Result<"asset.info">>,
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
    id: "asset.reload",
    summary:
      "Reads an Asset again; the new data replaces the old under the same Handle at the start of a Step.",
    effect: "write",
    params: schema.object({ ref: schema.string() }),
    result: schema.object({ handle: schema.integer() }),
    handle: ({ ref }, app) => ({ handle: param("ref", () => app.assets.reload(ref)) }),
  } satisfies InspectionMethod<Params<"asset.reload">, Result<"asset.reload">>,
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
      const path = param("path", () => assetPath(params.path));
      if (path.includes("#")) throw invalid("path", "names an Asset inside a file, not a file");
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
