import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  createInspectionClient,
  IcicleError,
  type Send,
} from "@icicle-engine/core/protocol-client";
import { type Serving, serve, serveInProcess } from "@icicle-engine/host-node";
import { Client, InMemoryTransport } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import { serveStdio } from "@modelcontextprotocol/server/stdio";
import { afterEach, expect, onTestFinished, test } from "vitest";
import { createMcpServer, type McpServerOptions, serveMcp } from "./mcp.ts";

const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
const project = fileURLToPath(new URL("./test/project", import.meta.url));

const clients: Client[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.close()));
});

/** The JSON of a tool result's text content. */
// biome-ignore lint/suspicious/noExplicitAny: tool results are untyped JSON.
const textOf = (result: any): any =>
  JSON.parse(result.content.find((c: { type: string }) => c.type === "text").text);

/** Connects an MCP Client directly to `createMcpServer` over an in-memory transport pair. */
async function connectInMemory(
  send: Send,
  options: McpServerOptions = {},
  era: "2026-07-28" | "legacy" = "2026-07-28",
): Promise<Client> {
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  const client = createInspectionClient(send);
  const handle = serveStdio(() => createMcpServer(client, options), { transport: serverTransport });
  onTestFinished(() => handle.close());
  const mcp = new Client(
    { name: "test", version: "0.0.0" },
    era === "legacy" ? {} : { versionNegotiation: { mode: { pin: era } } },
  );
  clients.push(mcp);
  await mcp.connect(clientTransport);
  return mcp;
}

/** Starts an in-process App for the test Project and connects an MCP Client to it in memory. */
async function connectProject(
  options: Omit<McpServerOptions, "project" | "root"> & {
    readonly era?: "2026-07-28" | "legacy";
  } = {},
): Promise<Client> {
  const { era = "2026-07-28", readOnly = false, app } = options;
  const serving = await serveInProcess({
    ...app,
    game: project,
    readOnly,
  });
  onTestFinished(() => serving.close());
  return connectInMemory(serving.send, { project, root: project, readOnly, app }, era);
}

/** Starts `icicle-mcp ...args` as a child process over stdio and connects to it. */
async function startBin(args: string[]): Promise<Client> {
  const mcp = new Client(
    { name: "test", version: "0.0.0" },
    { versionNegotiation: { mode: { pin: "2026-07-28" } } },
  );
  clients.push(mcp);
  await mcp.connect(new StdioClientTransport({ command: process.execPath, args: [bin, ...args] }));
  return mcp;
}

test.each(["2026-07-28", "legacy"] as const)(
  "on the %s protocol, tools/list has exactly the six meta-tools with expected schemas",
  async (era) => {
    const mcp = await connectProject({ era });
    const { tools } = await mcp.listTools();
    expect(tools.map((t) => [t.name, t.annotations])).toEqual([
      ["icicle_apps", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_discover", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_call", { readOnlyHint: false, destructiveHint: true }],
      ["icicle_screenshot", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_thumbnail", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_run", { readOnlyHint: false, destructiveHint: true }],
    ]);
    const schemas = Object.fromEntries(tools.map((t) => [t.name, t.inputSchema]));
    expect(schemas).toMatchObject({
      icicle_apps: { type: "object", properties: {} },
      icicle_discover: {
        type: "object",
        properties: { method: { type: "string" }, appId: { type: "string" } },
      },
      icicle_call: {
        type: "object",
        properties: {
          method: { type: "string" },
          params: { type: "object" },
          appId: { type: "string" },
        },
        required: ["method"],
      },
      icicle_screenshot: {
        type: "object",
        properties: {
          name: { type: "string" },
          view: { type: "string" },
          window: { type: "string" },
          messages: { type: "boolean" },
          appId: { type: "string" },
        },
        additionalProperties: false,
      },
      icicle_thumbnail: {
        type: "object",
        properties: {
          ref: { type: "string" },
          size: { type: "integer" },
          file: { const: false },
          appId: { type: "string" },
        },
        required: ["ref"],
        additionalProperties: false,
      },
      icicle_run: {
        type: "object",
        properties: {
          script: { type: ["object", "string"] },
          frames: { type: "integer" },
          seed: { type: "integer" },
          dt: { type: "number" },
          scene: { type: "string" },
          mode: { type: "string", enum: ["edit", "play"] },
        },
        required: ["script"],
      },
    });
  },
);

test("without a Project, tools/list omits icicle_run", async () => {
  const send: Send = async (msg) =>
    JSON.stringify({ jsonrpc: "2.0", id: JSON.parse(msg).id, result: { methods: [] } });
  const mcp = await connectInMemory(send);
  expect((await mcp.listTools()).tools.map((t) => t.name)).toEqual([
    "icicle_apps",
    "icicle_discover",
    "icicle_call",
    "icicle_screenshot",
    "icicle_thumbnail",
  ]);
});

test("icicle_discover lists methods with their effects, and describes one by name", async () => {
  const mcp = await connectProject();
  const discover = (args: Record<string, unknown>) =>
    mcp.callTool({ name: "icicle_discover", arguments: args });
  const list = textOf(await discover({}));
  expect(list).toEqual(
    expect.arrayContaining([
      { name: "app.step", summary: expect.any(String), effect: "control" },
      { name: "animation.clip_keys", summary: expect.any(String), effect: "read" },
      {
        name: "render.screenshot",
        summary: "Writes a solid 2×2 PNG.",
        effect: "read",
        writeParams: ["path"],
      },
      { name: "world.spawn_entity", summary: expect.any(String), effect: "write" },
    ]),
  );
  expect(textOf(await discover({ method: "world.get_components" }))).toMatchObject({
    name: "world.get_components",
    params: expect.arrayContaining([expect.objectContaining({ name: "entity", required: true })]),
    "x-icicle-effect": "read",
  });
  const missing = await discover({ method: "world.nope" });
  expect(missing.isError).toBe(true);
  expect(textOf(missing)).toMatchObject({ kind: "icicle.method_not_found" });
});

test("icicle_call spawns an Entity that a Step then counts", async () => {
  const mcp = await connectProject();
  const call = (method: string, params: object = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  const spawned = await call("world.spawn_entity", {
    sceneId: "probe",
    components: { "game.Counter": { n: 5 } },
  });
  expect(spawned.isError).toBeFalsy();
  expect(textOf(spawned)).toMatchObject({ sceneId: "probe" });
  await call("app.step", { frames: 2 });
  const read = await call("world.get_components", { entity: "probe" });
  expect(textOf(read).components).toMatchObject({ "game.Counter": { n: 7 } });
});

test("icicle_screenshot returns the preview as an image and a resource_link to the PNG file", async () => {
  const mcp = await connectProject();
  const result = await mcp.callTool({ name: "icicle_screenshot", arguments: { name: "probe" } });
  const file = join(project, ".icicle/out/probe.png");
  const png = await readFile(file);
  expect(result.content).toEqual([
    { type: "image", mimeType: "image/png", data: "cHJldmlldw==" },
    {
      type: "resource_link",
      uri: pathToFileURL(file).href,
      name: "probe.png",
      mimeType: "image/png",
    },
    { type: "text", text: expect.any(String) },
  ]);
  expect(png.subarray(1, 4).toString()).toBe("PNG");
  expect(result.structuredContent).toMatchObject({ name: "probe", width: 2, height: 2 });
  // The preview travels once, as the image.
  expect(result.structuredContent).not.toHaveProperty("preview");
  expect(textOf(result)).toEqual(result.structuredContent);
});

test("icicle_thumbnail returns an Asset's Thumbnail as an image and a resource_link to the PNG file", async () => {
  const mcp = await connectProject();
  const result = await mcp.callTool({
    name: "icicle_thumbnail",
    arguments: { ref: "game.text:a.txt", size: 32 },
  });
  const file = join(project, ".icicle/thumbnails/game.text/a.txt.png");
  expect(result.content).toEqual([
    { type: "image", mimeType: "image/png", data: "dGh1bWI=" },
    {
      type: "resource_link",
      uri: pathToFileURL(file).href,
      name: "a.txt.png",
      mimeType: "image/png",
    },
    { type: "text", text: expect.any(String) },
  ]);
  expect((await readFile(file)).subarray(1, 4).toString()).toBe("PNG");
  expect(result.structuredContent).toEqual({
    ref: "game.text:a.txt",
    generation: 1,
    path: ".icicle/thumbnails/game.text/a.txt.png",
    width: 1,
    height: 1,
  });
  expect(textOf(result)).toEqual(result.structuredContent);
});

test("icicle_run runs a Run Script file in a fresh App and returns the Run Result", async () => {
  const mcp = await connectProject();
  const result = await mcp.callTool({
    name: "icicle_run",
    arguments: { script: "checks.run", seed: 3 },
  });
  expect(result.isError).toBeFalsy();
  expect(result.structuredContent).toMatchObject({
    ok: true,
    exitCode: 0,
    seed: 3,
    frames: 2,
    worldHash: expect.stringMatching(/^[0-9a-f]{16}$/),
    expects: [{ index: 1, ok: true }],
    errors: [],
  });
  expect(textOf(result)).toEqual(result.structuredContent);
  // The run's App is not the running one.
  const live = await mcp.callTool({
    name: "icicle_call",
    arguments: { method: "world.query", params: { with: ["game.Counter"] } },
  });
  expect(textOf(live).total).toBe(0);
});

test("readOnly rejects write and control methods before reaching the App, in calls and Run Scripts", async () => {
  // Use a writable in-process App so the test proves createMcpServer blocks writes itself.
  const serving = await serveInProcess({ game: project });
  onTestFinished(() => serving.close());
  const mcp = await connectInMemory(serving.send, {
    project,
    root: project,
    readOnly: true,
  });
  const { tools } = await mcp.listTools();
  expect(tools.map((t) => [t.name, t.annotations?.readOnlyHint])).toEqual([
    ["icicle_apps", true],
    ["icicle_discover", true],
    ["icicle_call", true],
    ["icicle_screenshot", true],
    ["icicle_thumbnail", true],
    ["icicle_run", true],
  ]);

  const call = (method: string, params: Record<string, unknown> = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  const spawn = await call("world.spawn_entity", { components: { "game.Counter": {} } });
  expect(spawn.isError).toBe(true);
  expect(textOf(spawn)).toMatchObject({ kind: "icicle.forbidden" });
  const step = await call("app.step");
  expect(step.isError).toBe(true);
  expect(textOf(step)).toMatchObject({ kind: "icicle.forbidden" });
  expect(textOf(await call("world.query", { with: [] }))).toMatchObject({ total: 0 });
  expect(textOf(await call("app.info"))).toMatchObject({ paused: true });
  // A read method's call that writes to a path is a write; its tool writes to the engine's own folder.
  for (const [method, params] of [
    ["scene.save", { path: "readonly.scene" }],
    ["render.screenshot", { path: "readonly.png" }],
  ] as const) {
    const saved = await call(method, params);
    expect(saved.isError).toBe(true);
    expect(textOf(saved)).toMatchObject({ kind: "icicle.forbidden" });
  }
  expect((await call("scene.save")).isError).toBeFalsy();
  const shot = await mcp.callTool({ name: "icicle_screenshot", arguments: { name: "readonly" } });
  expect(shot.structuredContent).toMatchObject({ path: ".icicle/out/readonly.png" });

  const run = (method: string, params: object) =>
    mcp.callTool({
      name: "icicle_run",
      arguments: {
        script: { format: "icicle.run@1", steps: [{ frame: 1, call: method, params }] },
      },
    });
  const write = await run("world.spawn_entity", { components: {} });
  expect(write.isError).toBe(true);
  expect(textOf(write)).toMatchObject({ kind: "icicle.forbidden" });
  const save = await run("scene.save", { path: "readonly.scene" });
  expect(textOf(save)).toMatchObject({ kind: "icicle.forbidden" });
  const read = await run("world.hash", {});
  expect(read.structuredContent).toMatchObject({ ok: true, frames: 1 });
});

test("tool calls surface transport IcicleErrors as structured isError results", async () => {
  const send: Send = async () => {
    throw new IcicleError(
      "icicle.disconnected",
      "Lost the App at http://127.0.0.1:9999/__icicle/rpc.",
    );
  };
  const mcp = await connectInMemory(send);
  const result = await mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect(result.isError).toBe(true);
  expect(textOf(result)).toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining("127.0.0.1:9999"),
  });
});

test("serveMcp closes its in-process App when the transport ends, and honors --timeout over HTTP", async () => {
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  const handle = await serveMcp({ project, transport: serverTransport });
  const mcp = new Client(
    { name: "test", version: "0.0.0" },
    { versionNegotiation: { mode: { pin: "2026-07-28" } } },
  );
  await mcp.connect(clientTransport);
  const info = await mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect(textOf(info)).toMatchObject({ mode: "play", paused: true });
  await mcp.close();
  await expect(handle.closed).resolves.toBeUndefined();

  // Stuck HTTP endpoint fails with icicle.timeout when timeout is configured.
  const stuck = createServer(() => {});
  await new Promise<void>((listening) => stuck.listen(0, "127.0.0.1", listening));
  onTestFinished(() => {
    stuck.closeAllConnections();
    stuck.close();
  });
  const stuckUrl = `http://127.0.0.1:${(stuck.address() as AddressInfo).port}/__icicle/rpc`;
  const [ct, st] = InMemoryTransport.createLinkedPair();
  const httpHandle = await serveMcp({ url: stuckUrl, timeout: 100, transport: st });
  onTestFinished(() => httpHandle.close());
  const httpClient = new Client(
    { name: "test", version: "0.0.0" },
    { versionNegotiation: { mode: { pin: "2026-07-28" } } },
  );
  clients.push(httpClient);
  await httpClient.connect(ct);
  const timedOut = await httpClient.callTool({
    name: "icicle_call",
    arguments: { method: "app.info" },
  });
  expect(timedOut.isError).toBe(true);
  expect(textOf(timedOut)).toMatchObject({ kind: "icicle.timeout" });
});

/** An App served over local HTTP, closed after the test. */
async function servedApp(): Promise<Serving> {
  const serving = await serve({ game: project, http: { port: 0 } });
  onTestFinished(() => serving.close());
  return serving;
}

test("bin.ts stdio smoke: --mode, --seed and --scene build the started App and icicle_run's", {
  timeout: 20_000,
}, async () => {
  const mcp = await startBin([project, "--mode", "edit", "--seed", "9", "--scene", "probe.scene"]);
  const call = (method: string, params: object = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  expect(textOf(await call("app.info"))).toMatchObject({ mode: "edit", seed: 9 });
  expect(textOf(await call("world.get_components", { entity: "from-scene" }))).toMatchObject({
    components: { "game.Counter": { n: 3 } },
  });

  const steps = [
    { frame: 0, call: "app.info", expect: { mode: "edit", seed: 9 } },
    { frame: 0, call: "world.get_components", params: { entity: "from-scene" } },
  ];
  const run = await mcp.callTool({
    name: "icicle_run",
    arguments: { script: { format: "icicle.run@1", steps } },
  });
  expect(run.structuredContent).toMatchObject({
    ok: true,
    seed: 9,
    expects: [{ index: 0, ok: true }],
    errors: [],
  });
});

test("bin.ts stdio smoke: --url auto --read-only connects via the Project's Endpoint File and enforces read-only", {
  timeout: 20_000,
}, async () => {
  await servedApp();
  const mcp = await startBin(["--url", "auto", project, "--read-only"]);
  const call = (method: string, params: object = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  expect(textOf(await call("app.info"))).toMatchObject({ mode: "play", paused: true });
  const refused = await call("app.step");
  expect(refused.isError).toBe(true);
  expect(textOf(refused)).toMatchObject({ kind: "icicle.forbidden" });
});

test("icicle_apps lists Apps, appId routes across Apps, screenshot/thumbnail/run forward extended options, and readOnly cannot be bypassed via editor endpoint", async () => {
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  const handle = await serveMcp({ project, transport: serverTransport });
  onTestFinished(() => handle.close());
  const mcp = new Client(
    { name: "test", version: "0.0.0" },
    { versionNegotiation: { mode: { pin: "2026-07-28" } } },
  );
  clients.push(mcp);
  await mcp.connect(clientTransport);

  // icicle_apps lists main; host.create_app adds a second App ("play") reachable via appId.
  expect(textOf(await mcp.callTool({ name: "icicle_apps", arguments: {} }))).toMatchObject([
    { appId: "main", role: "game" },
  ]);
  await mcp.callTool({
    name: "icicle_call",
    arguments: { method: "host.create_app", params: { appId: "play", mode: "play", paused: true } },
  });
  expect(
    textOf(await mcp.callTool({ name: "icicle_apps", arguments: {} })).map(
      (a: { appId: string }) => a.appId,
    ),
  ).toEqual(["main", "play"]);

  // Spawn an entity ONLY on "play" via appId routing; "main" stays empty.
  await mcp.callTool({
    name: "icicle_call",
    arguments: {
      appId: "play",
      method: "world.spawn_entity",
      params: { sceneId: "only-in-play", components: { "game.Counter": { n: 42 } } },
    },
  });
  const playQuery = textOf(
    await mcp.callTool({
      name: "icicle_call",
      arguments: { appId: "play", method: "world.query", params: { with: ["game.Counter"] } },
    }),
  );
  const mainQuery = textOf(
    await mcp.callTool({
      name: "icicle_call",
      arguments: { appId: "main", method: "world.query", params: { with: ["game.Counter"] } },
    }),
  );
  expect(playQuery.total).toBe(1);
  expect(mainQuery.total).toBe(0);

  // icicle_screenshot forwards window and messages.
  const shot = await mcp.callTool({
    name: "icicle_screenshot",
    arguments: { name: "win-shot", window: "main", messages: false },
  });
  expect(shot.isError).toBeFalsy();
  expect(shot.structuredContent).toMatchObject({ window: "main", messages: false });

  // icicle_thumbnail with file: false returns image + text with NO resource_link and does not crash.
  const thumb = await mcp.callTool({
    name: "icicle_thumbnail",
    arguments: { ref: "game.text:a.txt", file: false },
  });
  expect(thumb.isError).toBeFalsy();
  expect((thumb.content as { type: string }[]).map((c) => c.type)).toEqual(["image", "text"]);
  expect(thumb.structuredContent).not.toHaveProperty("path");

  // icicle_run forwards dt, scene, and mode.
  const ran = await mcp.callTool({
    name: "icicle_run",
    arguments: {
      script: { format: "icicle.run@1", steps: [{ frame: 0, call: "app.info" }] },
      dt: 0.05,
      scene: "probe.scene",
      mode: "edit",
    },
  });
  expect(ran.isError).toBeFalsy();
  expect(ran.structuredContent).toMatchObject({ ok: true, dt: 0.05 });

  // Native readOnly in icicle_run blocks writes even when the remote endpoint only advertises editor methods!
  const editorOnlySend: Send = async (msg) => {
    const req = JSON.parse(msg);
    const result =
      req.method === "rpc.discover"
        ? { methods: [{ name: "editor.state", "x-icicle-effect": "read" }] }
        : {};
    return JSON.stringify({ jsonrpc: "2.0", id: req.id, result });
  };
  const roMcp = await connectInMemory(editorOnlySend, { project, root: project, readOnly: true });
  const bypass = await roMcp.callTool({
    name: "icicle_run",
    arguments: {
      script: {
        format: "icicle.run@1",
        steps: [{ frame: 0, call: "world.spawn_entity", params: { components: {} } }],
      },
    },
  });
  expect(bypass.isError).toBe(true);
  expect(textOf(bypass)).toMatchObject({ kind: "icicle.forbidden" });
});
