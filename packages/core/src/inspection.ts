import type { App } from "./app.ts";
import { ComponentKind, fieldsSchema, type JsonObject, jsonSchema } from "./component.ts";
import { logRead } from "./log.ts";
import { MessageKind } from "./message.ts";
import { entityCount, PerfCounterKind, perfRead } from "./perf.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import {
  IcicleError,
  type InspectionMethods,
  type OpenRpcDocument,
  type RegistryReport,
  type ScheduleReport,
  type Send,
} from "./protocol-client.ts";
import { closest, defineKind, type Kind } from "./registry.ts";
import { ResourceKind } from "./resource.ts";
import { sceneMethods } from "./scene.ts";
import { type Schema, schema } from "./schema.ts";
import { worldMethods } from "./world-methods.ts";

/** What calling a method may do: read state, write World or asset data, or control how the App runs. */
export type Effect = "read" | "write" | "control";

/** One operation of the Inspection Protocol; its id is the method name. */
export interface InspectionMethod<P = never, R = unknown> {
  /** `<Namespace>.<snake_case>`, like `world.get_components`. */
  readonly id: string;
  readonly summary: string;
  readonly effect: Effect;
  /** Named params, so always an object Schema. */
  readonly params: Schema<P>;
  readonly result: Schema<R>;
  /** Runs on the App Thread between Steps with params that match `params`. */
  handle(params: P, app: App): R | Promise<R>;
}

// biome-ignore lint/suspicious/noExplicitAny: a method of any params and result.
type AnyMethod = InspectionMethod<any, unknown>;

export { closest } from "./registry.ts";

export const InspectionMethodKind: Kind<AnyMethod> = defineKind<AnyMethod>(
  "icicle.inspection_method",
  {
    verbs: ["add", "replace"],
    check({ id, params }) {
      if (!/^[a-z][a-z0-9]*\.[a-z][a-z0-9_]*$/.test(id)) {
        return "method names look like <Namespace>.<snake_case>, such as world.get_components";
      }
      if (params.json.type !== "object") return "its params must be an object Schema";
      return undefined;
    },
    // Callers of the method keep working only if what they send and get back is unchanged.
    checkReplace(old, next) {
      if (next.effect !== old.effect) return `its effect must stay ${old.effect}`;
      const same = (a: Schema<unknown>, b: Schema<unknown>) =>
        JSON.stringify(a.json) === JSON.stringify(b.json);
      if (!same(old.params, next.params) || !same(old.result, next.result)) {
        return "its params and result Schemas must stay the same";
      }
      return undefined;
    },
  },
);

/** Infers a method's params and result types from its Schemas. */
export function inspectionMethod<P, R>(method: InspectionMethod<P, R>): InspectionMethod<P, R> {
  return method;
}

/** The Inspection Protocol itself; an App answers requests only when it has this Plugin. */
export const InspectionPlugin: Plugin = definePlugin({
  name: "icicle.inspection",
  build(app) {
    app
      .add(InspectionMethodKind, discover)
      .add(InspectionMethodKind, appInfo)
      .add(InspectionMethodKind, logRead)
      .add(InspectionMethodKind, perfRead)
      .add(PerfCounterKind, entityCount);
    for (const m of [
      registrySchema,
      registryReport,
      scheduleReport,
      ...worldMethods,
      ...sceneMethods,
    ]) {
      app.add(InspectionMethodKind, m);
    }
  },
});

const discover = inspectionMethod({
  id: "rpc.discover",
  summary: "Describes every Inspection Method of this App as an OpenRPC document.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<OpenRpcDocument>({ $ref: "https://meta.open-rpc.org/" }),
  handle: (_, app) => ({
    openrpc: "1.3.2",
    info: { title: "icicle", version: "0.0.0" },
    methods: app.registry
      .entries(InspectionMethodKind)
      .toSorted((a, b) => (a.id < b.id ? -1 : 1))
      .map(({ id, plugin, value }) => {
        const { properties = {}, required = [] } = value.params.json as {
          properties?: Record<string, JsonObject>;
          required?: string[];
        };
        return {
          name: id,
          summary: value.summary,
          paramStructure: "by-name" as const,
          params: Object.entries(properties).map(([name, s]) => ({
            name,
            required: required.includes(name),
            schema: s,
          })),
          result: { name: "result", schema: value.result.json },
          "x-icicle-effect": value.effect,
          "x-icicle-plugin": plugin,
        };
      }),
  }),
});

const appInfo = inspectionMethod({
  id: "app.info",
  summary: "Describes how the App was built: its mode, edit or play.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({ mode: schema.enum("edit", "play") }),
  handle: (_, app) => ({ mode: app.mode }),
});

export interface ServeOptions {
  /** Refuses `write` and `control` methods with `icicle.forbidden`. */
  readonly readOnly?: boolean;
}

const schemas = schema.raw<Record<string, JsonObject>>({
  type: "object",
  additionalProperties: { type: "object" },
});
const registrySchema: InspectionMethod<
  InspectionMethods["registry.schema"]["params"],
  InspectionMethods["registry.schema"]["result"]
> = {
  id: "registry.schema",
  summary: "Gives the JSON Schema of every registered Component, Resource and Message by name.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({ components: schemas, resources: schemas, messages: schemas }),
  handle(_, app) {
    const byId = <T extends { readonly id: string }>(kind: Kind<T>, of: (x: T) => JsonObject) =>
      Object.fromEntries(app.registry.entries(kind).map((e) => [e.id, of(e.value)]));
    return {
      components: byId(ComponentKind, jsonSchema),
      resources: byId(ResourceKind, (r) => ({
        ...(r.object
          ? { $schema: "https://json-schema.org/draft/2020-12/schema", title: r.id }
          : fieldsSchema(r.id, r.fields)),
        "x-icicle": { version: r.version, object: r.object, state: r.state },
      })),
      messages: byId(MessageKind, (m) => fieldsSchema(m.id, m.fields)),
    };
  },
};

const report = schema.raw<never>({ type: "object" });
const registryReport: InspectionMethod<Record<never, never>, RegistryReport> = {
  id: "registry.report",
  summary:
    "Gives the Registry Report: resolved Plugins and their configs, and every Registry Entry.",
  effect: "read",
  params: schema.object({}),
  result: report,
  handle: (_, app) => app.registryReport(),
};
const scheduleReport: InspectionMethod<Record<never, never>, ScheduleReport> = {
  id: "schedule.report",
  summary:
    "Gives the Schedule Report: each Schedule's Systems in order, their Access and conflicts.",
  effect: "read",
  params: schema.object({}),
  result: report,
  handle: (_, app) => app.scheduleReport(),
};

/** Answers JSON-RPC 2.0 messages for `app`; every transport passes its messages through this. */
export function serveInspection(app: App, { readOnly = false }: ServeOptions = {}): Send {
  const entries = app.registry.entries(InspectionMethodKind);
  if (!entries.some((e) => e.plugin === InspectionPlugin.name)) {
    throw new Error(
      `The App has no Inspection Protocol: add ${InspectionPlugin.name} to its Plugins.`,
    );
  }
  const methods = new Map(entries.map((e) => [e.id, e.value]));

  const call = async (method: string, params: unknown): Promise<unknown> => {
    if (app.stepping) {
      throw new IcicleError("icicle.busy", "The App is in the middle of a Step.", {
        hint: "Inspection Methods run between Steps; call them from outside Systems.",
      });
    }
    const m = methods.get(method);
    if (!m) {
      throw new IcicleError("icicle.method_not_found", `Method "${method}" is not registered.`, {
        candidates: closest(method, [...methods.keys()]),
        hint: "Call rpc.discover to list every method.",
      });
    }
    if (readOnly && m.effect !== "read") {
      throw new IcicleError(
        "icicle.forbidden",
        `Method "${method}" is a ${m.effect} method, and this connection is read-only.`,
      );
    }
    const mismatch = m.params.check(params, "");
    if (mismatch) {
      const where = mismatch.path ? `"${mismatch.path}"` : "params";
      const message = `Invalid params: ${where} ${mismatch.message}.`;
      throw new IcicleError("icicle.invalid_params", message, { path: mismatch.path });
    }
    try {
      return (await m.handle(params, app)) ?? null;
    } catch (e) {
      if (e instanceof IcicleError) throw e;
      const message = `Method "${method}" failed: ${e instanceof Error ? e.message : String(e)}`;
      throw new IcicleError("icicle.method_failed", message);
    }
  };

  /** The response to one request, or nothing for a notification. */
  const answer = async (request: unknown): Promise<object | undefined> => {
    const r = request as Record<string, unknown> | null;
    const id = r?.id;
    const valid =
      typeof r === "object" &&
      r !== null &&
      !Array.isArray(r) &&
      r.jsonrpc === "2.0" &&
      typeof r.method === "string" &&
      (id === undefined || id === null || typeof id === "string" || typeof id === "number");
    if (!valid) return failure(null, invalidRequest);
    try {
      const result = await call(r.method as string, r.params ?? {});
      return id === undefined ? undefined : { jsonrpc: "2.0", id, result };
    } catch (e) {
      return id === undefined ? undefined : failure(id, e as IcicleError);
    }
  };

  return async (message) => {
    let request: unknown;
    try {
      request = JSON.parse(message);
    } catch (e) {
      const error = new IcicleError("icicle.parse_error", `Parse error: ${(e as Error).message}`);
      return JSON.stringify(failure(null, error));
    }
    if (!Array.isArray(request)) {
      const response = await answer(request);
      return response && JSON.stringify(response);
    }
    if (request.length === 0) return JSON.stringify(failure(null, invalidRequest));
    // One at a time, in order, so no Step runs between the requests of a batch.
    const responses = [];
    for (const item of request) {
      const response = await answer(item);
      if (response) responses.push(response);
    }
    return responses.length > 0 ? JSON.stringify(responses) : undefined;
  };
}

const invalidRequest = new IcicleError(
  "icicle.invalid_request",
  'Invalid request: send {"jsonrpc":"2.0","method":…,"params"?:{…},"id"?:…} or a non-empty array of them.',
);

function failure(id: unknown, e: IcicleError): object {
  const { code, kind, message, hint, path, candidates, details } = e;
  return {
    jsonrpc: "2.0",
    id,
    error: { code, message, data: { kind, hint, path, candidates, details } },
  };
}
