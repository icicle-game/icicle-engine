import type { Nullable } from "@icicle-engine/types";
import { describeMethod, jsonRpc, runMethod } from "./inspection.ts";
import type { Effect } from "./inspection-method.ts";
import {
  createInspectionClient,
  type HostApp,
  type HostExecutor,
  IcicleError,
  type InspectionMethods,
  type OpenRpcDocument,
  type ProjectManifest,
  type Send,
} from "./protocol-client.ts";
import { closest } from "./registry.ts";
import { type Schema, schema } from "./schema.ts";

/** An operation the Host provides on every client's endpoint, about its Apps rather than in one. */
export interface HostMethod<P = never, R = unknown> {
  /** `host.<snake_case>`. */
  readonly id: string;
  readonly summary: string;
  readonly effect: Effect;
  readonly params: Schema<P>;
  readonly result: Schema<R>;
  handle(params: P): R | Promise<R>;
}

// biome-ignore lint/suspicious/noExplicitAny: a method of any params and result.
type AnyHostMethod = HostMethod<any, unknown>;

/** Infers a Host Method's params and result types from its Schemas. */
export function hostMethod<P, R>(method: HostMethod<P, R>): HostMethod<P, R> {
  return method;
}

type Call<M extends keyof InspectionMethods> = (
  params: InspectionMethods[M]["params"],
) => InspectionMethods[M]["result"] | Promise<InspectionMethods[M]["result"]>;

/** What a Host does for each standard Host Method; it leaves out the ones it cannot do. */
export interface HostHandlers {
  readonly apps: Call<"host.apps">;
  /** Throws `icicle.bad_state` when the Host has no Project open. */
  readonly project: Call<"host.project">;
  readonly createApp?: Call<"host.create_app">;
  readonly disposeApp?: Call<"host.dispose_app">;
  readonly rebuildApp?: Call<"host.rebuild_app">;
  readonly addWindow?: Call<"host.add_window">;
  readonly removeWindow?: Call<"host.remove_window">;
}

const hostApp = schema.raw<HostApp>({
  type: "object",
  properties: {
    appId: { type: "string" },
    mode: { enum: ["edit", "play"] },
    game: { type: "string" },
    executor: { type: "string" },
    generation: { type: "integer" },
    instance: { type: "string" },
    status: { enum: ["running", "paused"] },
    lastError: { type: "string" },
  },
  required: ["appId", "mode", "game", "executor", "generation", "instance", "status"],
});
const appId = schema.object({ appId: schema.string() });
const appWindow = schema.object({ appId: schema.string(), window: schema.string() });
const none = schema.raw<null>({ type: "null" });
const executor = schema.optional(
  schema.union(
    schema.enum("auto", "single", "parallel"),
    schema.object({ module: schema.string(), export: schema.string() }),
  ) as Schema<HostExecutor>,
);

/** The standard Host Methods, with the Host's `handlers`. */
export function hostMethods(handlers: HostHandlers): AnyHostMethod[] {
  const { apps, project, createApp, disposeApp, rebuildApp, addWindow, removeWindow } = handlers;
  const methods: AnyHostMethod[] = [
    hostMethod({
      id: "host.apps",
      summary:
        "Lists the Host's Apps: mode, Game module, generation, the Instance Id of the current build (as its app.info gives it) and status.",
      effect: "read",
      params: schema.object({}),
      result: schema.raw<readonly HostApp[]>({ type: "array", items: hostApp.json }),
      handle: apps,
    }),
    hostMethod({
      id: "host.project",
      summary: "Gives the Project Manifest of the Project the Host has open.",
      effect: "read",
      params: schema.object({}),
      result: schema.raw<ProjectManifest>({ type: "object" }),
      handle: project,
    }),
  ];
  if (createApp) {
    methods.push(
      hostMethod({
        id: "host.create_app",
        summary:
          "Builds and starts an App from the Project's Game module, then loads `scene`, a Project path. `executor` is auto, single, parallel, or {module, export}, a third-party ExecutorFactory whose module is a Project path.",
        effect: "control",
        params: schema.object({
          appId: schema.string(),
          mode: schema.enum("edit", "play"),
          scene: schema.optional(schema.string()),
          paused: schema.optional(schema.boolean()),
          executor,
        }),
        result: hostApp,
        handle: createApp,
      }),
    );
  }
  if (disposeApp) {
    methods.push(
      hostMethod({
        id: "host.dispose_app",
        summary: "Stops and drops an App, even one stuck in a Step.",
        effect: "control",
        params: appId,
        result: none,
        handle: disposeApp,
      }),
    );
  }
  if (rebuildApp) {
    methods.push(
      hostMethod({
        id: "host.rebuild_app",
        summary:
          "Rebuilds an App from the current Game module and carries its World over as a Scene, on `executor` when given (as host.create_app takes it) and on the App's earlier one when not; on failure the old App keeps running and lastError says why.",
        effect: "control",
        params: schema.object({ appId: schema.string(), executor }),
        result: hostApp,
        handle: rebuildApp,
      }),
    );
  }
  if (addWindow) {
    methods.push(
      hostMethod({
        id: "host.add_window",
        summary:
          "Gives the App a Window that presents to a new canvas on the page, as render.add_window adds it; does nothing when it has one by that id. A rebuild of the App keeps its Windows.",
        effect: "control",
        params: appWindow,
        result: none,
        handle: addWindow,
      }),
    );
  }
  if (removeWindow) {
    methods.push(
      hostMethod({
        id: "host.remove_window",
        summary:
          "Removes a Window from the App as render.remove_window does, and frees its canvas, leaving a blank copy in its place on the page.",
        effect: "control",
        params: appWindow,
        result: none,
        handle: removeWindow,
      }),
    );
  }
  return methods;
}

export interface HostServeOptions {
  /** Refuses Host Methods that are not `read` with `icicle.forbidden`. */
  readonly readOnly?: boolean;
}

/** Whether a message is or holds a request that the Host, not the App, must answer. */
function forHost(message: string): boolean {
  let parsed: unknown;
  try {
    parsed = JSON.parse(message);
  } catch {
    return false;
  }
  return (Array.isArray(parsed) ? parsed : [parsed]).some((r) => {
    const method = (r as Nullable<{ method?: unknown }>)?.method;
    return typeof method === "string" && (method === "rpc.discover" || method.startsWith("host."));
  });
}

/**
 * One client's endpoint: the Host answers its `methods`, and every other message goes on to the
 * client's App, when it has one. `rpc.discover` lists both.
 */
export function serveHost(
  methods: readonly AnyHostMethod[],
  app?: Send,
  { readOnly = false }: HostServeOptions = {},
): Send {
  const byId = new Map(methods.map((m) => [m.id, m]));
  const client = app && createInspectionClient(app);
  const answer = jsonRpc(async (method, params) => {
    const m = byId.get(method);
    if (m) return runMethod(m, params, readOnly, () => m.handle(params));
    if (method === "rpc.discover") {
      const doc: OpenRpcDocument = client
        ? await client.call("rpc.discover")
        : { openrpc: "1.3.2", info: { title: "icicle", version: "0.0.0" }, methods: [] };
      const own = methods.map((m) => describeMethod(m, "icicle.host"));
      const all = [...doc.methods, ...own].toSorted((a, b) => (a.name < b.name ? -1 : 1));
      return { ...doc, methods: all };
    }
    if (!client) {
      throw new IcicleError("icicle.method_not_found", `Method "${method}" is not a Host Method.`, {
        candidates: closest(method, [...byId.keys()]),
        hint: "This endpoint has no App: create one with host.create_app, then call it at its appId.",
      });
    }
    return client.call(method, params as never);
  });
  // A message the App alone answers goes to it whole, so a batch still runs between two Steps.
  return (message) => (app && !forHost(message) ? app(message) : answer(message));
}
