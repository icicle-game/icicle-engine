import { readFile } from "node:fs/promises";
import { basename, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import {
  callEffect,
  createInspectionClient,
  type Effect,
  IcicleError,
  type InspectionClient,
  type JsonObject,
  type Optional,
} from "@icicle-engine/core/protocol-client";
import {
  type AppInputs,
  connectHttp,
  type InProcessServing,
  openProject,
  type RunOptions,
  readRunScript,
  runHeadless,
  serveInProcess,
  toRunError,
  untilSignal,
} from "@icicle-engine/host-node";
import { type CallToolResult, fromJsonSchema, McpServer } from "@modelcontextprotocol/server";
import {
  type ServeStdioOptions,
  StdioServerTransport,
  serveStdio,
} from "@modelcontextprotocol/server/stdio";

export interface McpOptions {
  /**
   * The Project directory, or the path of a Game module: the App to start. With `url`, what
   * screenshot links resolve against and icicle_run runs; without one, there is no icicle_run.
   */
  readonly project?: Optional<string>;
  /**
   * A running App's Inspection Protocol endpoint instead of starting one: the Relay's
   * `http://127.0.0.1:5173/__icicle/rpc/<appId>` for a page's or the Editor's App, or the URL
   * `icicle serve --http` prints. `auto` or `auto/<appId>` takes it from the Project's Endpoint
   * File at every call.
   */
  readonly url?: Optional<string>;
  /**
   * Rejects write and control methods, in icicle_call and in icicle_run's Run Script. A Relay url
   * without an appId keeps to the App it reached at the first call, and fails once that App is
   * gone or rebuilt.
   */
  readonly readOnly?: Optional<boolean>;
  /** Milliseconds to wait for each answer from the App before failing with `icicle.timeout`. */
  readonly timeout?: Optional<number>;
  /** How the App this server starts, and each icicle_run's, is built: its mode, Scene, seed and so on. */
  readonly app?: Optional<Omit<AppInputs, "game">>;
  /** MCP server transport; defaults to a `StdioServerTransport` over process stdio. */
  readonly transport?: Optional<ServeStdioOptions["transport"]>;
}

export interface McpServerOptions {
  /** Project directory or Game module path for `icicle_run`; omit to leave out `icicle_run`. */
  readonly project?: Optional<string>;
  /** Base directory for resolving screenshot, thumbnail, and Run Script paths; defaults to `process.cwd()`. */
  readonly root?: Optional<string>;
  /** Rejects write and control methods in `icicle_call` and `icicle_run`. */
  readonly readOnly?: Optional<boolean>;
  /** App build options forwarded to `icicle_run`. */
  readonly app?: Optional<Omit<AppInputs, "game">>;
  /** Resolves an Inspection Client for another App id on the same Host (e.g. `"editor"`, `"play"`). */
  readonly connectApp?: Optional<(appId: string) => InspectionClient>;
}

export interface McpHandle {
  /** Resolves once the MCP transport has closed and any in-process App has been disposed. */
  readonly closed: Promise<void>;
  /** Closes the MCP transport and disposes any in-process App. */
  close(): Promise<void>;
}

type RunScript = Exclude<RunOptions["script"], Optional<string>>;

/** The MCP tool annotations of the widest effect a tool can reach. */
const hints = (effect: Effect) => ({
  readOnlyHint: effect === "read",
  destructiveHint: effect === "write",
});

/** Targets `appId` on the same HTTP endpoint or `auto` Endpoint File as `url`. */
function appEndpointUrl(url: string, appId: string): string {
  if (url === "auto" || url.startsWith("auto/")) return `auto/${appId}`;
  const replaced = url.replace(/\/__icicle\/rpc(?:\/[^/]+)?$/, `/__icicle/rpc/${appId}`);
  return replaced === url ? `${url.replace(/\/$/, "")}/${appId}` : replaced;
}

/**
 * Starts the Project's App, paused, or connects to the running App at `url`, and serves MCP on
 * stdio (or the given transport) with tools that reach it only through the Inspection Protocol.
 */
export async function serveMcp({
  project,
  url,
  readOnly = false,
  timeout,
  app = {},
  transport: givenTransport,
}: McpOptions): Promise<McpHandle> {
  // Host IO, like a screenshot's path, is relative to the Project, else to the working directory.
  const root =
    (project !== undefined && (await openProject(project, { baked: false }))?.root) ||
    process.cwd();
  const clientOptions = timeout === undefined ? {} : { timeout };
  let serving: Optional<InProcessServing>;
  let client: InspectionClient;
  const appClients = new Map<string, InspectionClient>();
  let connectApp: Optional<(appId: string) => InspectionClient>;
  if (url !== undefined) {
    client = createInspectionClient(
      connectHttp(url, { project: root, pin: readOnly }),
      clientOptions,
    );
    connectApp = (appId) => {
      let targeted = appClients.get(appId);
      if (!targeted) {
        targeted = createInspectionClient(
          connectHttp(appEndpointUrl(url, appId), { project: root, pin: readOnly }),
          clientOptions,
        );
        appClients.set(appId, targeted);
      }
      return targeted;
    };
  } else if (project !== undefined) {
    const inProcess = await serveInProcess({ ...app, game: project, readOnly });
    serving = inProcess;
    client = createInspectionClient(inProcess.send, clientOptions);
    connectApp = (appId) => {
      let targeted = appClients.get(appId);
      if (!targeted) {
        targeted = createInspectionClient(inProcess.connect(appId), clientOptions);
        appClients.set(appId, targeted);
      }
      return targeted;
    };
  } else {
    throw new IcicleError("icicle.invalid_input", "Name the Project, or a running App's url.");
  }

  const transport = givenTransport ?? new StdioServerTransport();
  const handle = serveStdio(
    () => createMcpServer(client, { project, root, readOnly, app, connectApp }),
    { transport },
  );

  const ended = Promise.withResolvers<void>();
  let closing: Optional<Promise<void>>;
  const shutdown = (): Promise<void> => {
    closing ??= (async () => {
      try {
        await handle.close();
      } finally {
        await serving?.close();
        ended.resolve();
      }
    })();
    return closing;
  };
  const onTransportClose = transport.onclose;
  transport.onclose = () => {
    onTransportClose?.();
    void shutdown();
  };
  return { closed: untilSignal(ended.promise, shutdown), close: shutdown };
}

/**
 * Fails with `icicle.forbidden` unless every one of `calls` is a read, as the App's rpc.discover
 * says. A method the App lacks passes, so the App's error names the close matches.
 */
async function requireReads(
  client: InspectionClient,
  calls: readonly { readonly call: string; readonly params?: unknown }[],
): Promise<void> {
  const { methods } = await client.call("rpc.discover");
  for (const { call, params } of calls) {
    const m = methods.find(({ name }) => name === call);
    const effect = m && callEffect(m["x-icicle-effect"], m["x-icicle-write-params"], params);
    if (effect === undefined || effect === "read") continue;
    const message = `The server is read-only, and this call of ${call} is a ${effect}.`;
    throw new IcicleError("icicle.forbidden", message);
  }
}

/** Refuses write and control calls before they reach the App, whatever the endpoint allows. */
function readOnlyClient(client: InspectionClient): InspectionClient {
  return {
    async call(method, params) {
      await requireReads(client, [{ call: method, params }]);
      return client.call(method, params);
    },
  };
}

const json = (value: unknown): CallToolResult => ({
  content: [{ type: "text", text: JSON.stringify(value) }],
});

/** Runs a tool, turning what it throws into an error result an agent can act on. */
const guarded =
  <A>(handle: (args: A) => Promise<CallToolResult>) =>
  async (args: A): Promise<CallToolResult> => {
    try {
      return await handle(args);
    } catch (e) {
      return { ...json(toRunError(e)), isError: true };
    }
  };

/**
 * Builds an MCP server exposing the Inspection Protocol meta-tools (`icicle_apps`,
 * `icicle_discover`, `icicle_call`, `icicle_screenshot`, `icicle_thumbnail`, and `icicle_run` when
 * `project` is set).
 */
export function createMcpServer(
  rawClient: InspectionClient,
  options: McpServerOptions = {},
): McpServer {
  const { project, root = process.cwd(), readOnly = false, app = {}, connectApp } = options;
  const client = readOnly ? readOnlyClient(rawClient) : rawClient;
  const wrappedApps = new Map<string, InspectionClient>();
  const clientFor = (appId?: string): InspectionClient => {
    if (appId === undefined) return client;
    if (!connectApp) {
      throw new IcicleError(
        "icicle.invalid_input",
        `Cannot route to appId "${appId}": this MCP server is bound to a single endpoint.`,
      );
    }
    let targeted = wrappedApps.get(appId);
    if (!targeted) {
      const raw = connectApp(appId);
      targeted = readOnly ? readOnlyClient(raw) : raw;
      wrappedApps.set(appId, targeted);
    }
    return targeted;
  };
  const server = new McpServer({ name: "icicle-engine", version: "0.0.0" });
  /** The result of a method that drew a PNG: its preview as the image, an optional file link, and the rest. */
  const image = (result: unknown): CallToolResult => {
    const { preview, ...written } = result as {
      path?: Optional<string>;
      preview: { base64: string };
    };
    const file = written.path !== undefined ? resolve(root, written.path) : undefined;
    return {
      content: [
        { type: "image", mimeType: "image/png", data: preview.base64 },
        ...(file !== undefined
          ? [
              {
                type: "resource_link" as const,
                uri: pathToFileURL(file).href,
                name: basename(file),
                mimeType: "image/png",
              },
            ]
          : []),
        { type: "text", text: JSON.stringify(written) },
      ],
      structuredContent: written,
    };
  };

  server.registerTool(
    "icicle_apps",
    {
      description:
        "Lists every running App on the connected Host (e.g. main, play, editor) with its appId, mode, role, status, and instance id.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<Record<string, never>>({
        type: "object",
        properties: {},
      }),
    },
    guarded(async () => json(await client.call("host.apps", {}))),
  );

  server.registerTool(
    "icicle_discover",
    {
      description:
        "Lists the running App's Inspection Methods, each with its summary, its effect (read, write or control) and the params that make a read method's call a write. Name one method to get its params and result JSON Schemas. Pass appId to target another App on the Host (e.g. editor, play).",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{ method?: string; appId?: string }>({
        type: "object",
        properties: {
          method: { type: "string", description: "A method name, like world.query." },
          appId: { type: "string", description: "Optional target App id from icicle_apps." },
        },
      }),
    },
    guarded(async ({ method, appId }) => {
      const { methods } = await clientFor(appId).call("rpc.discover");
      if (method === undefined)
        return json(
          methods.map((m) => ({
            name: m.name,
            summary: m.summary,
            effect: m["x-icicle-effect"],
            writeParams: m["x-icicle-write-params"],
          })),
        );
      const found = methods.find((m) => m.name === method);
      if (!found) {
        throw new IcicleError("icicle.method_not_found", `Method "${method}" is not registered.`, {
          hint: "Call icicle_discover without method to list every method.",
        });
      }
      return json(found);
    }),
  );

  server.registerTool(
    "icicle_call",
    {
      description: `Calls one Inspection Method on the running App and returns its result. Writes take effect at once; the App is paused until app.step or app.resume. Pass appId to target another App on the Host (e.g. editor, play).${readOnly ? " Read-only: write and control methods are rejected." : ""}`,
      annotations: hints(readOnly ? "read" : "write"),
      inputSchema: fromJsonSchema<{ method: string; params?: JsonObject; appId?: string }>({
        type: "object",
        properties: {
          method: { type: "string", description: "A method name from icicle_discover." },
          params: { type: "object", description: "The method's params, by name." },
          appId: { type: "string", description: "Optional target App id from icicle_apps." },
        },
        required: ["method"],
      }),
    },
    guarded(async ({ method, params, appId }) =>
      json(await clientFor(appId).call(method, params as never)),
    ),
  );

  server.registerTool(
    "icicle_screenshot",
    {
      description:
        "Screenshots the last frame, of a Step or a Redraw, with render.screenshot: returns a preview at most 256 pixels a side, a link to the full PNG file in .icicle/out/, and its pixel statistics.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{
        name?: string;
        view?: string;
        window?: string;
        messages?: boolean;
        appId?: string;
      }>({
        type: "object",
        properties: {
          name: {
            type: "string",
            description: "Names the file .icicle/out/<name>.png; frame-<frame> by default.",
          },
          view: {
            type: "string",
            description: "A View id from render.view_info; the whole window by default.",
          },
          window: {
            type: "string",
            description: "A Window id from render.view_info; main by default.",
          },
          messages: {
            type: "boolean",
            description: "Whether to include on-screen debug messages; true by default.",
          },
          appId: { type: "string", description: "Optional target App id from icicle_apps." },
        },
        additionalProperties: false,
      }),
    },
    guarded(async ({ appId, ...params }) =>
      image(
        await clientFor(appId).call("render.screenshot", { ...params, inline: "preview" } as never),
      ),
    ),
  );

  server.registerTool(
    "icicle_thumbnail",
    {
      description:
        "Draws a ready Asset's Thumbnail with render.thumbnail: returns it as an image, an optional link to its PNG file, and its generation and pixel hash. Request the Asset with asset.load and step until asset.info says it is ready first.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{ ref: string; size?: number; file?: false; appId?: string }>({
        type: "object",
        properties: {
          ref: {
            type: "string",
            description: "<Asset Kind>:<Asset Id or Asset Path>, like icicle.texture:assets/a.png.",
          },
          size: {
            type: "integer",
            minimum: 1,
            maximum: 256,
            description: "The longest side in pixels; 128 by default.",
          },
          file: {
            const: false,
            description: "Pass false to skip writing a PNG file to disk and return preview only.",
          },
          appId: { type: "string", description: "Optional target App id from icicle_apps." },
        },
        required: ["ref"],
        additionalProperties: false,
      }),
    },
    guarded(async ({ appId, ...params }) =>
      image(await clientFor(appId).call("render.thumbnail", { ...params, inline: "preview" })),
    ),
  );

  if (project === undefined) return server;
  server.registerTool(
    "icicle_run",
    {
      description:
        "A Headless run of the Project in a fresh App, apart from the running one: runs the Run Script's calls at their frames and returns the Run Result, with the World Hash, failed expects and errors.",
      annotations: hints(readOnly ? "read" : "write"),
      inputSchema: fromJsonSchema<{
        script: RunScript | string;
        frames?: number;
        seed?: number;
        dt?: number;
        scene?: string;
        mode?: "edit" | "play";
      }>({
        type: "object",
        properties: {
          script: {
            type: ["object", "string"],
            description:
              'The Run Script, {"format":"icicle.run@1","steps":[{"frame","call","params"?,"expect"?}]}, or its .run file relative to the Project.',
          },
          frames: {
            type: "integer",
            minimum: 0,
            description: "The script's last frame by default.",
          },
          seed: { type: "integer", minimum: 0 },
          dt: {
            type: "number",
            exclusiveMinimum: 0,
            description: "Seconds per Step; 1/60 by default.",
          },
          scene: { type: "string", description: "Scene Asset Path relative to the Project root." },
          mode: { type: "string", enum: ["edit", "play"] },
        },
        required: ["script"],
      }),
    },
    guarded(async ({ script, frames, seed, dt, scene, mode }) => {
      const loaded: RunScript =
        typeof script === "string"
          ? readRunScript(await readFile(resolve(root, script), "utf8"))
          : script;
      const runOptions: RunOptions = {
        ...app,
        game: project,
        script: loaded,
        ...(frames !== undefined && { frames }),
        ...(seed !== undefined && { seed }),
        ...(dt !== undefined && { dt }),
        ...(scene !== undefined && { scene }),
        ...(mode !== undefined && { mode }),
        ...(readOnly && { readOnly: true }),
      };
      const result = await runHeadless(runOptions);
      if (readOnly) {
        const forbidden = result.errors.find((e) => e.kind === "icicle.forbidden");
        if (forbidden) {
          throw new IcicleError("icicle.forbidden", forbidden.message, {
            ...(forbidden.hint !== undefined && { hint: forbidden.hint }),
            ...(forbidden.path !== undefined && { path: forbidden.path }),
          });
        }
      }
      return { ...json(result), structuredContent: result as never };
    }),
  );
  return server;
}
