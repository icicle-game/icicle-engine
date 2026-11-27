import { readFile } from "node:fs/promises";
import { basename, resolve } from "node:path";
import { PassThrough } from "node:stream";
import { pathToFileURL } from "node:url";
import {
  createInspectionClient,
  IcicleError,
  type InspectionClient,
  type InspectionClientOptions,
  type JsonObject,
  type Optional,
  type Send,
} from "@icicle-engine/core/protocol-client";
import {
  type AppInputs,
  endpointUrl,
  openProject,
  type RunOptions,
  readRunScript,
  runHeadless,
  type ServeOptions,
  serve,
  toRunError,
} from "@icicle-engine/host-node";
import { type CallToolResult, fromJsonSchema, McpServer } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";

export interface McpOptions {
  /**
   * The Project directory, or the path of a Game module: the App to start. With `url`, what
   * screenshot links resolve against and icicle_run runs; without one, there is no icicle_run.
   */
  readonly project?: string;
  /**
   * A running App's Inspection Protocol endpoint instead of starting one: the Relay's
   * `http://127.0.0.1:5173/__icicle/rpc/<appId>` for a page's or the Editor's App, or the URL
   * `icicle serve --http` prints. `auto` or `auto/<appId>` takes it from the Project's Endpoint
   * File at every call.
   */
  readonly url?: string;
  /**
   * Rejects write and control methods, in icicle_call and in icicle_run's Run Script. A Relay url
   * without an appId keeps to the App it reached at the first call, and fails once that App is
   * gone or rebuilt.
   */
  readonly readOnly?: boolean;
  /** Milliseconds to wait for each answer from the App before failing with `icicle.timeout`. */
  readonly timeout?: number;
  /** How the App this server starts, and each icicle_run's, is built: its mode, Scene, seed and so on. */
  readonly app?: Omit<AppInputs, "game">;
}

type Effect = "read" | "write" | "control";
type RunScript = Exclude<RunOptions["script"], Optional<string>>;

/** The MCP tool annotations of the widest effect a tool can reach. */
const hints = (effect: Effect) => ({
  readOnlyHint: effect === "read",
  destructiveHint: effect === "write",
});

/**
 * Starts the Project's App, paused, or connects to the running App at `url`, and serves MCP on
 * stdio with tools that reach it only through the Inspection Protocol.
 */
export async function serveMcp({
  project,
  url,
  readOnly = false,
  timeout,
  app = {},
}: McpOptions): Promise<void> {
  // Host IO, like a screenshot's path, is relative to the Project, else to the working directory.
  const root = (project !== undefined && (await openProject(project))?.root) || process.cwd();
  const options = timeout === undefined ? {} : { timeout };
  let client: InspectionClient;
  if (url !== undefined) {
    const target = () => endpointUrl(url, root);
    client = createInspectionClient(readOnly ? pinned(target) : overHttp(target), options);
  } else if (project !== undefined)
    client = await serveInProcess({ ...app, game: project, readOnly }, options);
  else throw new IcicleError("icicle.invalid_input", "Name the Project, or a running App's url.");
  if (readOnly) client = readOnlyClient(client);
  serveStdio(() => tools(client, { project, root, readOnly, app }));
}

/** Each method's effect, by name, as the App's rpc.discover gives it. */
async function effects(client: InspectionClient): Promise<Map<string, Effect>> {
  const { methods } = await client.call("rpc.discover");
  return new Map(methods.map((m) => [m.name, m["x-icicle-effect"]]));
}

/**
 * Refuses write and control methods before they reach the App, whatever the endpoint allows. A
 * method the App lacks goes through, so the App's error names the close matches.
 */
function readOnlyClient(client: InspectionClient): InspectionClient {
  return {
    async call(method, params) {
      const known = await effects(client).catch((e) => {
        // rpc.discover names nothing, so this is the Relay: the App pinned to is gone.
        if (!(e instanceof IcicleError && e.kind === "icicle.unknown_name")) throw e;
        throw new IcicleError(
          "icicle.disconnected",
          `The App this read-only server keeps to is gone, and it calls no other: ${e.message}`,
          { hint: "Restart the MCP server to keep to the latest App, or name one in --url." },
        );
      });
      const effect = known.get(method) ?? "read";
      if (effect !== "read")
        throw new IcicleError(
          "icicle.forbidden",
          `The server is read-only, and ${method} is a ${effect} method.`,
        );
      return client.call(method, params);
    },
  };
}

const hint =
  "Check that the dev server, the Editor or icicle serve --http still serves the App at this url.";

const lost = (url: string, e: Error) =>
  new IcicleError(
    "icicle.disconnected",
    `Lost the App at ${url}: ${(e.cause as Optional<Error>)?.message ?? e.message}`,
    { hint },
  );

/**
 * Sends each message to the App at the url `target` gives it, by HTTP POST. A message fails with
 * `icicle.disconnected` when nothing answers there, the connection drops before the answer, or
 * what answers is not an App.
 */
function overHttp(target: () => Promise<string>): Send {
  return async (message, signal) => {
    const url = await target();
    const response = await fetch(url, {
      method: "POST",
      body: message,
      signal: signal ?? null,
    }).catch((e: Error) => {
      throw lost(url, e);
    });
    // The Relay answers its own errors, like icicle.timeout, as JSON-RPC with an error status.
    const text = await response.text();
    try {
      const parsed = JSON.parse(text);
      if (Array.isArray(parsed) || "jsonrpc" in parsed) return text;
    } catch {}
    const answer = `${response.status} ${text.slice(0, 200)}`;
    throw new IcicleError("icicle.disconnected", `No App answers at ${url}: ${answer}`, { hint });
  };
}

/**
 * Sends to `target`, but a Relay url without an appId becomes the url of the App it reaches at the
 * first message that finds one, the latest App the Relay lists, and stays that. Each message goes
 * in one batch with an app.info; once the Instance Id that gives differs from the first message's,
 * as a rebuild changes it, the message fails with `icicle.disconnected` instead of being answered
 * by the new build.
 */
function pinned(target: () => Promise<string>): Send {
  let pin: Optional<Promise<{ url: string; appId?: string }>>;
  let instance: Optional<string>;
  const find = async () => {
    const url = await target();
    if (!url.endsWith("/__icicle/rpc")) return { url };
    const listing = url.replace(/rpc$/, "apps");
    const apps = (await fetch(listing)
      .then((r) => r.json())
      .catch((e: Error) => {
        throw lost(listing, e);
      })) as { appId: string }[];
    const appId = apps.at(-1)?.appId;
    if (appId === undefined)
      throw new IcicleError("icicle.disconnected", `No App is open at ${url}.`, { hint });
    return { url: `${url}/${appId}`, appId };
  };
  return async (message, signal) => {
    pin ??= find().catch((e) => {
      pin = undefined;
      throw e;
    });
    const { url, appId } = await pin;
    const send = overHttp(async () => url);
    if (appId === undefined) return send(message, signal);
    // app.info after the message: a build never comes back, so when app.info reached the App kept
    // to, the message did too, even where the Host answers a batch one request at a time.
    const check = JSON.stringify({ jsonrpc: "2.0", id: "icicle.pin", method: "app.info" });
    const response = JSON.parse((await send(`[${message},${check}]`, signal)) as string);
    // The Relay answers its own errors, like an App that is gone, for the batch as a whole.
    if (!Array.isArray(response)) return JSON.stringify(response);
    type Answer = { id?: unknown; result?: { instance?: string } };
    const info = response.find((r: Answer) => r.id === "icicle.pin") as Optional<Answer>;
    instance ??= info?.result?.instance;
    if (info?.result?.instance !== instance) {
      throw new IcicleError(
        "icicle.disconnected",
        `The App "${appId}" this read-only server keeps to was rebuilt or opened again, and it calls no other build.`,
        { hint: "Restart the MCP server to keep to the latest App, or name one in --url." },
      );
    }
    return JSON.stringify(response.find((r: Answer) => r.id !== "icicle.pin"));
  };
}

/** Serves the App's Inspection Protocol over an in-process pipe, so nothing else can reach it. */
async function serveInProcess(
  options: ServeOptions,
  client: InspectionClientOptions,
): Promise<InspectionClient> {
  const input = new PassThrough();
  // The App answers one line at a time, in order; lines without an id are notifications.
  const waiting: ((response: string) => void)[] = [];
  const output = {
    write(line: string) {
      if ("id" in JSON.parse(line)) waiting.shift()?.(line);
    },
  };
  await serve({ ...options, input, output });
  return createInspectionClient(
    (message) =>
      new Promise((answer) => {
        waiting.push(answer);
        input.write(`${message}\n`);
      }),
    client,
  );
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

function tools(
  client: InspectionClient,
  {
    project,
    root,
    readOnly,
    app,
  }: {
    project: Optional<string>;
    root: string;
    readOnly: boolean;
    app: Omit<AppInputs, "game">;
  },
): McpServer {
  const server = new McpServer({ name: "icicle-engine", version: "0.0.0" });
  /** The result of a method that wrote a PNG: its preview as the image, a link to the file, and the rest. */
  const image = (result: unknown): CallToolResult => {
    const { preview, ...written } = result as { path: string; preview: { base64: string } };
    const file = resolve(root, written.path);
    return {
      content: [
        { type: "image", mimeType: "image/png", data: preview.base64 },
        {
          type: "resource_link",
          uri: pathToFileURL(file).href,
          name: basename(file),
          mimeType: "image/png",
        },
        { type: "text", text: JSON.stringify(written) },
      ],
      structuredContent: written,
    };
  };

  server.registerTool(
    "icicle_discover",
    {
      description:
        "Lists the running App's Inspection Methods, each with its summary and effect (read, write or control). Name one method to get its params and result JSON Schemas.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{ method?: string }>({
        type: "object",
        properties: { method: { type: "string", description: "A method name, like world.query." } },
      }),
    },
    guarded(async ({ method }) => {
      const { methods } = await client.call("rpc.discover");
      if (method === undefined)
        return json(
          methods.map((m) => ({ name: m.name, summary: m.summary, effect: m["x-icicle-effect"] })),
        );
      const found = methods.find((m) => m.name === method);
      if (!found) throw new IcicleError("icicle.unknown_name", `There is no method "${method}".`);
      return json(found);
    }),
  );

  server.registerTool(
    "icicle_call",
    {
      description: `Calls one Inspection Method on the running App and returns its result. Writes take effect at once; the App is paused until app.step or app.resume.${readOnly ? " Read-only: write and control methods are rejected." : ""}`,
      annotations: hints(readOnly ? "read" : "write"),
      inputSchema: fromJsonSchema<{ method: string; params?: JsonObject }>({
        type: "object",
        properties: {
          method: { type: "string", description: "A method name from icicle_discover." },
          params: { type: "object", description: "The method's params, by name." },
        },
        required: ["method"],
      }),
    },
    guarded(async ({ method, params }) => json(await client.call(method, params as never))),
  );

  server.registerTool(
    "icicle_screenshot",
    {
      description:
        "Screenshots the last frame, of a Step or a Redraw, with render.screenshot: returns a preview at most 256 pixels a side, a link to the full PNG file, and its pixel statistics.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{ name?: string; path?: string; view?: string }>({
        type: "object",
        properties: {
          name: { type: "string", description: "frame-<frame> by default." },
          path: {
            type: "string",
            description:
              "The PNG file, relative to the Project; .icicle/out/<name>.png by default.",
          },
          view: {
            type: "string",
            description: "A View id from render.view_info; the whole window by default.",
          },
        },
      }),
    },
    guarded(async (params) =>
      image(await client.call("render.screenshot", { ...params, inline: "preview" } as never)),
    ),
  );

  server.registerTool(
    "icicle_thumbnail",
    {
      description:
        "Draws a ready Asset's Thumbnail with render.thumbnail: returns it as an image, a link to its PNG file, and its generation and pixel hash. Request the Asset with asset.load and step until asset.info says it is ready first.",
      annotations: hints("read"),
      inputSchema: fromJsonSchema<{ ref: string; size?: number; path?: string }>({
        type: "object",
        properties: {
          ref: {
            type: "string",
            description: "<Asset Kind>:<Asset Path>, like icicle.texture:a.png.",
          },
          size: {
            type: "integer",
            minimum: 1,
            maximum: 256,
            description: "The longest side in pixels; 128 by default.",
          },
          path: {
            type: "string",
            description:
              "The PNG file, relative to the Project; .icicle/thumbnails/<Asset Kind>/<Asset Path>.<size>.png by default.",
          },
        },
        required: ["ref"],
      }),
    },
    guarded(async (params) =>
      image(await client.call("render.thumbnail", { ...params, inline: "preview" })),
    ),
  );

  if (project === undefined) return server;
  server.registerTool(
    "icicle_run",
    {
      description:
        "A Headless run of the Project in a fresh App, apart from the running one: runs the Run Script's calls at their frames and returns the Run Result, with the World Hash, failed expects and errors.",
      annotations: hints(readOnly ? "read" : "write"),
      inputSchema: fromJsonSchema<{ script: RunScript | string; frames?: number; seed?: number }>({
        type: "object",
        properties: {
          script: {
            type: ["object", "string"],
            description:
              'The Run Script, {"format":"icicle.run@1","steps":[{"frame","call","params"?,"expect"?}]}, or its file relative to the Project.',
          },
          frames: {
            type: "integer",
            minimum: 0,
            description: "The script's last frame by default.",
          },
          seed: { type: "integer", minimum: 0 },
        },
        required: ["script"],
      }),
    },
    guarded(async ({ script, frames, seed }) => {
      const loaded: RunScript =
        typeof script === "string"
          ? readRunScript(await readFile(resolve(root, script), "utf8"))
          : script;
      if (readOnly) {
        const known = await effects(client);
        const step = loaded.steps?.find((s) => (known.get(s.call) ?? "read") !== "read");
        if (step)
          throw new IcicleError(
            "icicle.forbidden",
            `The server is read-only, and the Run Script calls ${step.call}, a ${known.get(step.call)} method.`,
          );
      }
      const options: RunOptions = {
        ...app,
        game: project,
        script: loaded,
        ...(frames !== undefined && { frames }),
        ...(seed !== undefined && { seed }),
      };
      const result = await runHeadless(options);
      return { ...json(result), structuredContent: result as never };
    }),
  );
  return server;
}
