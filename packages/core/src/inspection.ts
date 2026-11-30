import type { Nullable, Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import { assetMethods } from "./asset-methods.ts";
import { ComponentKind, fieldsSchema, type JsonObject, jsonSchema } from "./component.ts";
import { componentSnippetMethods } from "./component-snippet.ts";
import { pausedOf, RedrawRequest } from "./driver.ts";
import {
  type AnyMethod,
  type Connection,
  defineMethod,
  InspectionMethodKind,
} from "./inspection-method.ts";
import { logRead } from "./log.ts";
import { MessageKind } from "./message.ts";
import { entityCount, perfProfile, perfProfiles, perfRead } from "./perf.ts";
import { type AddressedPlugin, definePlugin, type Plugin } from "./plugin.ts";
import {
  callEffect,
  IcicleError,
  type OpenRpcDocument,
  type RegistryReport,
  type ScheduleReport,
  type Send,
} from "./protocol-client.ts";
import { closest, type Kind, type Verb } from "./registry.ts";
import { ResourceKind } from "./resource.ts";
import { schema } from "./schema.ts";
import { pollSubscriptions, subscribe, unsubscribe } from "./subscription.ts";
import { Time } from "./time.ts";
import { sceneMethods, worldMethods } from "./world-methods.ts";

export {
  type Connection,
  type DefinedMethod,
  defineMethod,
  type Effect,
  type InspectionMethod,
  InspectionMethodKind,
  type MethodOf,
  type MethodSpec,
  replaceMethod,
} from "./inspection-method.ts";

/** The Inspection Protocol itself; an App answers requests only when it has this Plugin. */
export const InspectionPlugin: Plugin = definePlugin({
  name: "icicle.inspection",
  register: () => [
    discover,
    appInfo,
    logRead,
    perfRead,
    perfProfile,
    perfProfiles,
    entityCount,
    registrySchema,
    registryReport,
    scheduleReport,
    subscribe,
    unsubscribe,
    worldMethods,
    sceneMethods,
    componentSnippetMethods,
    assetMethods,
  ],
});

/** InspectionPlugin by address, so Task Pool Workers can import it again. */
export const addressedInspectionPlugin: AddressedPlugin = {
  module: import.meta.url,
  export: "InspectionPlugin",
  plugin: InspectionPlugin,
};

const discover = defineMethod({
  id: "rpc.discover",
  summary: "Describes every Inspection Method of this App as an OpenRPC document.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<OpenRpcDocument>({ $ref: "https://meta.open-rpc.org/" }),
  handle: (_, app) => ({
    openrpc: "1.3.2",
    info: { title: "icicle", version: "0.0.0" },
    methods: app.registry
      .entries(InspectionMethodKind)
      .toSorted((a, b) => (a.id < b.id ? -1 : 1))
      .map(({ plugin, value }) => describeMethod(value, plugin)),
  }),
});

/** A method's entry in `rpc.discover`. */
export function describeMethod(
  method: Pick<AnyMethod, "id" | "summary" | "effect" | "writeParams" | "params" | "result">,
  plugin: string,
): OpenRpcDocument["methods"][number] {
  const { properties = {}, required = [] } = method.params.json as {
    properties?: Record<string, JsonObject>;
    required?: string[];
  };
  return {
    name: method.id,
    summary: method.summary,
    paramStructure: "by-name" as const,
    params: Object.entries(properties).map(([name, s]) => ({
      name,
      required: required.includes(name),
      schema: s,
    })),
    result: { name: "result", schema: method.result.json },
    "x-icicle-effect": method.effect,
    ...(method.writeParams && { "x-icicle-write-params": method.writeParams }),
    "x-icicle-plugin": plugin,
  };
}

const appInfo = defineMethod({
  id: "app.info",
  summary:
    "Describes the App: its Instance Id, new for every App built, so a rebuilt App under the same appId has another; its mode, edit or play, the seed it was built with, the Host it runs on, such as browser or node, the Executor it was built with, such as single or parallel, the threads that Executor runs Systems on, whether its Driver has paused it (absent when nothing drives it), the Steps it has run and the simulated seconds they covered.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    instance: schema.string(),
    mode: schema.enum("edit", "play"),
    seed: schema.integer(),
    host: schema.optional(schema.string()),
    executor: schema.string(),
    threads: schema.integer(),
    paused: schema.optional(schema.boolean()),
    frame: schema.integer(),
    time: schema.number(),
  }),
  handle: (_, app) => {
    const paused = pausedOf(app);
    const time = app.world.resource(Time);
    const { plugins, executor } = app.registryReport();
    return {
      instance: app.instance,
      mode: app.mode,
      seed: plugins.find((p) => p.name === "icicle.app")?.config.seed as number,
      ...(app.host.name !== undefined && { host: app.host.name }),
      executor: executor.kind,
      threads: app.threads,
      ...(paused !== undefined && { paused }),
      frame: time.frame,
      time: time.elapsed,
    };
  },
});

export interface ServeOptions {
  /** Refuses `write` and `control` calls with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /** Sends this client one JSON-RPC notification; without it, the client cannot `rpc.subscribe`. */
  readonly notify?: Optional<(message: string) => void>;
  /** Ends the connection: its subscriptions are read no more, and later calls fail with `icicle.disconnected`. */
  readonly signal?: Optional<AbortSignal>;
}

const schemas = schema.raw<Record<string, JsonObject>>({
  type: "object",
  additionalProperties: { type: "object" },
});
const registrySchema = defineMethod({
  id: "registry.schema",
  summary: "Gives the JSON Schema of every registered Component, Resource and Message by name.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({ components: schemas, resources: schemas, messages: schemas }),
  handle(_, app) {
    const byId = <T extends { readonly id: string }, V extends Verb>(
      kind: Kind<T, V>,
      of: (x: T, plugin: string) => JsonObject,
    ) => Object.fromEntries(app.registry.entries(kind).map((e) => [e.id, of(e.value, e.plugin)]));
    return {
      components: byId(ComponentKind, (c, plugin) => {
        const s = jsonSchema(c);
        return { ...s, "x-icicle": { ...(s["x-icicle"] as JsonObject), plugin } };
      }),
      resources: byId(ResourceKind, (r, plugin) => ({
        ...(r.object
          ? { $schema: "https://json-schema.org/draft/2020-12/schema", title: r.id }
          : fieldsSchema(r.id, r.fields)),
        "x-icicle": { version: r.version, object: r.object, state: r.state, plugin },
      })),
      messages: byId(MessageKind, (m) => fieldsSchema(m.id, m.fields)),
    };
  },
});

const registryReport = defineMethod({
  id: "registry.report",
  summary:
    "Gives the Registry Report: resolved Plugins and their configs, and every Registry Entry.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<RegistryReport>({ type: "object" }),
  handle: (_, app) => app.registryReport(),
});
const scheduleReport = defineMethod({
  id: "schedule.report",
  summary:
    "Gives the Schedule Report: each Schedule's Systems in order, their Access and conflicts.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<ScheduleReport>({ type: "object" }),
  handle: (_, app) => app.scheduleReport(),
});

/** Answers JSON-RPC 2.0 messages for `app`; every transport passes its messages through this. */
export function serveInspection(
  app: App,
  { readOnly = false, notify, signal }: ServeOptions = {},
): Send {
  const entries = app.registry.entries(InspectionMethodKind);
  if (!entries.some((e) => e.plugin === InspectionPlugin.name)) {
    throw new Error(
      `The App has no Inspection Protocol: add ${InspectionPlugin.name} to its Plugins.`,
    );
  }
  const methods = new Map(entries.map((e) => [e.id, e.value]));
  const connection: Connection = {
    notify:
      notify && ((method, params) => notify(JSON.stringify({ jsonrpc: "2.0", method, params }))),
    signal,
  };

  return jsonRpc(async (method, params) => {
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
    try {
      return await runMethod(m, params, readOnly, () => m.handle(params, app, connection));
    } finally {
      if (callEffect(m.effect, m.writeParams, params) !== "read") {
        pollSubscriptions(app);
        // A paused App shows the change at the next frame.
        app.world.resource(RedrawRequest)?.request();
      }
    }
  }, signal);
}

/** Checks access and params, then runs `handle`. */
export async function runMethod(
  m: Pick<AnyMethod, "id" | "effect" | "writeParams" | "params">,
  params: unknown,
  readOnly: boolean,
  handle: () => unknown,
): Promise<unknown> {
  const effect = callEffect(m.effect, m.writeParams, params);
  if (readOnly && effect !== "read") {
    const message = `This call of "${m.id}" is a ${effect}, and this connection is read-only.`;
    throw new IcicleError("icicle.forbidden", message, {
      ...(m.effect === "read" && {
        hint: `Without "${m.writeParams?.join('" and "')}" it is a read.`,
      }),
    });
  }
  const mismatch = m.params.check(params, "");
  if (mismatch) {
    const where = mismatch.path ? `"${mismatch.path}"` : "params";
    const message = `Invalid params: ${where} ${mismatch.message}.`;
    throw new IcicleError("icicle.invalid_params", message, { path: mismatch.path });
  }
  return (await handle()) ?? null;
}

/**
 * Answers JSON-RPC 2.0 messages, single or batched, by calling `call` for each request; any error
 * but an IcicleError becomes `icicle.method_failed`. Once `signal` aborts, every request fails with
 * `icicle.disconnected`.
 */
export function jsonRpc(
  call: (method: string, params: unknown) => Promise<unknown>,
  signal?: AbortSignal,
): Send {
  /** The response to one request, or nothing for a notification. */
  const answer = async (request: unknown): Promise<Optional<object>> => {
    const r = request as Nullable<Record<string, unknown>>;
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
      if (signal?.aborted) {
        throw new IcicleError("icicle.disconnected", "This connection has ended.");
      }
      const result = await call(r.method as string, r.params ?? {});
      return id === undefined ? undefined : { jsonrpc: "2.0", id, result };
    } catch (e) {
      if (id === undefined) return undefined;
      if (e instanceof IcicleError) return failure(id, e);
      const message = `Method "${r.method}" failed: ${e instanceof Error ? e.message : String(e)}`;
      return failure(id, new IcicleError("icicle.method_failed", message));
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
