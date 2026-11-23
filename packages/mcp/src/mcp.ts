import { readFile } from "node:fs/promises";
import { basename, resolve } from "node:path";
import { PassThrough } from "node:stream";
import { pathToFileURL } from "node:url";
import {
  createInspectionClient,
  IcicleError,
  type InspectionClient,
  type JsonObject,
} from "@icicle-engine/core/protocol-client";
import {
  type AppInputs,
  openProject,
  type RunOptions,
  runHeadless,
  type ServeOptions,
  serve,
  toRunError,
} from "@icicle-engine/host-node";
import { type CallToolResult, fromJsonSchema, McpServer } from "@modelcontextprotocol/server";
import { serveStdio } from "@modelcontextprotocol/server/stdio";

export interface McpOptions {
  /** The Project directory, or the path of a Game module. */
  readonly project: string;
  /** Rejects write and control methods, in icicle_call and in icicle_run's Run Script. */
  readonly readOnly?: boolean;
  /** How the App this server starts, and each icicle_run's, is built: its mode, Scene, seed and so on. */
  readonly app?: Omit<AppInputs, "game">;
}

type Effect = "read" | "write" | "control";
type RunScript = Exclude<RunOptions["script"], string | undefined>;

/** The MCP tool annotations of the widest effect a tool can reach. */
const hints = (effect: Effect) => ({
  readOnlyHint: effect === "read",
  destructiveHint: effect === "write",
});

/**
 * Starts the Project's App, paused, and serves MCP on stdio with four tools that reach it only
 * through the Inspection Protocol.
 */
export async function serveMcp({ project, readOnly = false, app = {} }: McpOptions): Promise<void> {
  // Host IO, like a screenshot's path, is relative to the Project, else to the working directory.
  const root = (await openProject(project))?.root ?? process.cwd();
  const client = await serveInProcess({ ...app, game: project, readOnly });
  serveStdio(() => tools(client, { project, root, readOnly, app }));
}

/** Serves the App's Inspection Protocol over an in-process pipe, so nothing else can reach it. */
async function serveInProcess(options: ServeOptions): Promise<InspectionClient> {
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
  }: { project: string; root: string; readOnly: boolean; app: Omit<AppInputs, "game"> },
): McpServer {
  const server = new McpServer({ name: "icicle-engine", version: "0.0.0" });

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
        "Screenshots the last completed Step with render.screenshot: returns a preview at most 256 pixels a side, a link to the full PNG file, and its pixel statistics.",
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
    guarded(async (params) => {
      const { preview, ...shot } = (await client.call("render.screenshot", {
        ...params,
        inline: "preview",
      } as never)) as { path: string; preview: { base64: string } };
      const file = resolve(root, shot.path);
      return {
        content: [
          { type: "image", mimeType: "image/png", data: preview.base64 },
          {
            type: "resource_link",
            uri: pathToFileURL(file).href,
            name: basename(file),
            mimeType: "image/png",
          },
          { type: "text", text: JSON.stringify(shot) },
        ],
        structuredContent: shot,
      };
    }),
  );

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
          ? JSON.parse(await readFile(resolve(root, script), "utf8"))
          : script;
      if (readOnly) {
        const { methods } = await client.call("rpc.discover");
        const known = new Map(methods.map((m) => [m.name, m["x-icicle-effect"]]));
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
