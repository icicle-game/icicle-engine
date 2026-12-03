import type { Nullable, Optional } from "@icicle-engine/types";
import { describeMethod, jsonRpc, runMethod } from "./inspection.ts";
import type { Declared, Effect } from "./inspection-method.ts";
import {
  createInspectionClient,
  type HostApp,
  type HostAppsChanged,
  type HostWindowState,
  type InspectionMethods,
  type OpenRpcDocument,
  type ProjectInfo,
  type Send,
} from "./protocol-client.ts";
import { invalidParams, unknownMethod } from "./protocol-error.ts";
import { type Schema, schema } from "./schema.ts";

/** An operation the Host provides on every client's endpoint, about its Apps rather than in one. */
export interface HostMethod<P = never, R = unknown> {
  /** `host.<snake_case>`. */
  readonly id: string;
  readonly summary: string;
  readonly effect: Effect;
  readonly params: Schema<P>;
  readonly result: Schema<R>;
  handle(params: NoInfer<P>): NoInfer<R> | Promise<NoInfer<R>>;
}

// biome-ignore lint/suspicious/noExplicitAny: a method of any params and result.
type AnyHostMethod = HostMethod<any, unknown>;

/** A Host Method, its Schemas checked against `InspectionMethods` when it is declared there. */
function hostMethod<const I extends string, P, R>(
  method: HostMethod<P, R> & { readonly id: I } & Declared<I, P, R>,
): HostMethod<P, R> {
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
  readonly openProject?: Call<"host.open_project">;
  readonly closeProject?: Call<"host.close_project">;
  readonly createApp?: Call<"host.create_app">;
  readonly disposeApp?: Call<"host.dispose_app">;
  readonly rebuildApp?: Call<"host.rebuild_app">;
  readonly addWindow?: Call<"host.add_window">;
  readonly removeWindow?: Call<"host.remove_window">;
  readonly window?: Call<"host.window">;
  readonly windowControl?: Call<"host.window_control">;
  readonly setInputFocus?: Call<"host.set_input_focus">;
  readonly importFiles?: Call<"host.import_files">;
  readonly reveal?: Call<"host.reveal">;
  readonly openCode?: Call<"host.open_code">;
  readonly pickFiles?: Call<"host.pick_files">;
}

const hostApp = schema.raw<HostApp>({
  type: "object",
  properties: {
    appId: { type: "string" },
    mode: { enum: ["edit", "play"] },
    role: { enum: ["game", "editor"] },
    game: { type: "string" },
    executor: { type: "string" },
    generation: { type: "integer" },
    instance: { type: "string" },
    status: { enum: ["running", "paused"] },
    lastError: { type: "string" },
    codeChanges: { type: "integer" },
  },
  required: ["appId", "mode", "role", "game", "executor", "generation", "instance", "status"],
});
const appId = schema.object({ appId: schema.string() });
const appWindow = schema.object({ appId: schema.string(), window: schema.string() });
const none = schema.raw<null>({ type: "null" });
const executor = schema.optional(
  schema.union(
    schema.enum("auto", "single", "parallel"),
    schema.object({ module: schema.string(), export: schema.string() }),
  ),
);

/** The standard Host Methods, with the Host's `handlers`. */
export function hostMethods(handlers: HostHandlers): AnyHostMethod[] {
  const { apps, project, openProject, closeProject, createApp, disposeApp, rebuildApp } = handlers;
  const { addWindow, removeWindow, window, windowControl, setInputFocus } = handlers;
  const { importFiles, reveal, openCode, pickFiles } = handlers;
  const methods: AnyHostMethod[] = [
    hostMethod({
      id: "host.apps",
      summary:
        "Lists the Host's Apps: mode, role (game, or editor for the Editor App), Game module, generation, the Instance Id of the current build (as its app.info gives it), status, and codeChanges, how often its Game's source files changed since that build, which host.rebuild_app takes in. A client that takes notifications hears host.apps_changed with the same list.",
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
      result: schema.raw<ProjectInfo>({ type: "object" }),
      handle: project,
    }),
  ];
  if (openProject) {
    methods.push(
      hostMethod({
        id: "host.open_project",
        summary:
          "Opens the Project at `path` on the Host and starts its `main` App; restores the prior Project if opening fails.",
        effect: "control",
        params: schema.object({ path: schema.string() }),
        result: schema.raw<ProjectInfo>({ type: "object" }),
        handle: openProject,
      }),
    );
  }
  if (closeProject) {
    methods.push(
      hostMethod({
        id: "host.close_project",
        summary: "Closes the currently open Project and disposes its Game Apps.",
        effect: "control",
        params: schema.object({}),
        result: none,
        handle: closeProject,
      }),
    );
  }
  if (createApp) {
    methods.push(
      hostMethod({
        id: "host.create_app",
        summary:
          "Builds and starts an App from the Project's Game module, then loads `scene`, a Project path, or the World of the App `sceneFrom`, saved in memory and never written to a file; not both. `executor` is auto, single, parallel, or {module, export}, a third-party ExecutorFactory whose module is a Project path.",
        effect: "control",
        params: schema.object({
          appId: schema.string(),
          mode: schema.enum("edit", "play"),
          scene: schema.optional(schema.string()),
          sceneFrom: schema.optional(schema.string()),
          paused: schema.optional(schema.boolean()),
          executor,
        }),
        result: hostApp,
        handle(params) {
          if (params.scene !== undefined && params.sceneFrom !== undefined) {
            throw invalidParams("sceneFrom", "must be left out when scene is given");
          }
          return createApp(params);
        },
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
  if (window) {
    methods.push(
      hostMethod({
        id: "host.window",
        summary:
          "Gives the native window's size in logical pixels, scale factor, whether it is maximized, minimized, full-screen and focused, and inputFocus, the App Window its keyboard and pointer go to.",
        effect: "read",
        params: schema.object({}),
        result: schema.raw<HostWindowState>({ type: "object" }),
        handle: window,
      }),
    );
  }
  if (windowControl) {
    methods.push(
      hostMethod({
        id: "host.window_control",
        summary:
          "Minimizes, maximizes or closes the native window, shows it full screen, restores it from minimized, maximized or full screen, or resizes it to width and height in logical pixels. start_move and start_resize (with edge) begin an OS move or resize and are done only while a pointer button is held; otherwise done is false.",
        effect: "control",
        params: schema.object({
          action: schema.enum(
            "minimize",
            "maximize",
            "fullscreen",
            "restore",
            "close",
            "resize",
            "start_move",
            "start_resize",
          ),
          width: schema.optional(schema.integer()),
          height: schema.optional(schema.integer()),
          edge: schema.optional(schema.enum("n", "s", "e", "w", "ne", "nw", "se", "sw")),
        }),
        result: schema.object({ done: schema.boolean() }),
        handle: windowControl,
      }),
    );
  }
  if (setInputFocus) {
    methods.push(
      hostMethod({
        id: "host.set_input_focus",
        summary:
          "Hands the native window's keyboard and pointer to Window `window` of App `appId`, with pointer coordinates mapped from `rect`, where the Window shows in the native window in logical pixels. A pointer press outside `rect`, the Host's reserved Shift+F1, or disposing the App hands them back to the App that presents the native window.",
        effect: "control",
        params: schema.object({
          appId: schema.string(),
          window: schema.string(),
          rect: schema.optional(
            schema.object({
              x: schema.number(),
              y: schema.number(),
              width: schema.number(),
              height: schema.number(),
            }),
          ),
        }),
        result: none,
        handle: setInputFocus,
      }),
    );
  }
  if (importFiles) {
    methods.push(
      hostMethod({
        id: "host.import_files",
        summary:
          "Copies the files at absolute paths into folder, a directory of the Project's assets or code by its path from the Project root, naming a copy whose name is taken name-2, name-3 and so on. imported gives each copy's Asset Path, failed each file it could not copy and why.",
        effect: "control",
        params: schema.object({ paths: schema.array(schema.string()), folder: schema.string() }),
        result: schema.object({
          imported: schema.array(schema.object({ source: schema.string(), path: schema.string() })),
          failed: schema.array(schema.object({ source: schema.string(), error: schema.string() })),
        }),
        handle: importFiles,
      }),
    );
  }
  if (reveal) {
    methods.push(
      hostMethod({
        id: "host.reveal",
        summary:
          "Shows the file or directory at path, relative to root ('' for the root itself), in the system's file manager on the Host's screen, selected in its folder where the file manager can. root is the Project root by default, or themes, the folder of the user's Editor Theme files, made if missing; no other folder can be shown.",
        effect: "control",
        params: schema.object({
          path: schema.string(),
          root: schema.optional(schema.enum("project", "themes")),
        }),
        result: none,
        handle: reveal,
      }),
    );
  }
  if (openCode) {
    methods.push(
      hostMethod({
        id: "host.open_code",
        summary:
          "Opens the Script or Shader at path, an Asset Path, in the code editor on the Host's screen: the program ICICLE_CODE_EDITOR names, else Visual Studio Code, else the system's own.",
        effect: "control",
        params: schema.object({ path: schema.string() }),
        result: none,
        handle: openCode,
      }),
    );
  }
  if (pickFiles) {
    methods.push(
      hostMethod({
        id: "host.pick_files",
        summary:
          "Opens the system's file dialog on the Host's screen and waits for the user: paths are the absolute paths of the files they picked (several with multiple), or of one folder with folder true, and none when they cancel.",
        effect: "control",
        params: schema.object({
          folder: schema.optional(schema.boolean()),
          multiple: schema.optional(schema.boolean()),
        }),
        result: schema.object({ paths: schema.array(schema.string()) }),
        handle: pickFiles,
      }),
    );
  }
  return methods;
}

/** The `host.apps_changed` notification that the Host's Apps are now `apps`. */
export function appsChanged(apps: readonly HostApp[]): string {
  const notification: HostAppsChanged = { method: "host.apps_changed", params: { apps } };
  return JSON.stringify({ jsonrpc: "2.0", ...notification });
}

export interface HostServeOptions {
  /** Refuses Host Methods that are not `read` with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /** Ends the endpoint: every later call fails with `icicle.disconnected`. */
  readonly signal?: Optional<AbortSignal>;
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
  { readOnly = false, signal }: HostServeOptions = {},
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
      throw unknownMethod(method, byId.keys(), {
        hint: "This endpoint has no App: create one with host.create_app, then call it at its appId.",
      });
    }
    return client.call(method, params as never);
  }, signal);
  // A message the App alone answers goes to it whole, so a batch still runs between two Steps.
  return (message) =>
    app && !signal?.aborted && !forHost(message) ? app(message) : answer(message);
}
