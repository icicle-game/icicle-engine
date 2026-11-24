import { readFile } from "node:fs/promises";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { type Serving, serve } from "@icicle-engine/host-node";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";

// Each icicle-mcp is a child process that loads the engine: seconds apiece on a busy machine.
vi.setConfig({ testTimeout: 20_000 });

const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
const project = fileURLToPath(new URL("./test/project", import.meta.url));

const clients: Client[] = [];
afterEach(async () => {
  await Promise.all(clients.splice(0).map((c) => c.close()));
});

/** Starts `icicle-mcp <project> ...flags` as an MCP client would, and connects to it. */
const connect = (era: "2026-07-28" | "legacy", ...flags: string[]): Promise<Client> =>
  start(era, [project, ...flags]);

/** Starts `icicle-mcp ...args` as an MCP client would, and connects to it. */
async function start(era: "2026-07-28" | "legacy", args: string[]): Promise<Client> {
  const client = new Client(
    { name: "test", version: "0.0.0" },
    era === "legacy" ? {} : { versionNegotiation: { mode: { pin: era } } },
  );
  clients.push(client);
  await client.connect(
    new StdioClientTransport({ command: process.execPath, args: [bin, ...args] }),
  );
  return client;
}

test.each(["2026-07-28", "legacy"] as const)(
  "on the %s protocol, tools/list has exactly the five meta-tools",
  async (era) => {
    const { tools } = await (await connect(era)).listTools();
    expect(tools.map((t) => [t.name, t.annotations])).toEqual([
      ["icicle_discover", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_call", { readOnlyHint: false, destructiveHint: true }],
      ["icicle_screenshot", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_thumbnail", { readOnlyHint: true, destructiveHint: false }],
      ["icicle_run", { readOnlyHint: false, destructiveHint: true }],
    ]);
    const schemas = Object.fromEntries(tools.map((t) => [t.name, t.inputSchema]));
    expect(schemas).toMatchObject({
      icicle_discover: { type: "object", properties: { method: { type: "string" } } },
      icicle_call: {
        type: "object",
        properties: { method: { type: "string" }, params: { type: "object" } },
        required: ["method"],
      },
      icicle_screenshot: {
        type: "object",
        properties: {
          name: { type: "string" },
          path: { type: "string" },
          view: { type: "string" },
        },
      },
      icicle_thumbnail: {
        type: "object",
        properties: {
          ref: { type: "string" },
          size: { type: "integer" },
          path: { type: "string" },
        },
        required: ["ref"],
      },
      icicle_run: {
        type: "object",
        properties: {
          script: { type: ["object", "string"] },
          frames: { type: "integer" },
          seed: { type: "integer" },
        },
        required: ["script"],
      },
    });
  },
);

/** The JSON of a tool result's text content. */
// biome-ignore lint/suspicious/noExplicitAny: tool results are untyped JSON.
const textOf = (result: any): any =>
  JSON.parse(result.content.find((c: { type: string }) => c.type === "text").text);

test("icicle_discover lists methods with their effects, and describes one by name", async () => {
  const mcp = await connect("2026-07-28");
  const discover = (args: Record<string, unknown>) =>
    mcp.callTool({ name: "icicle_discover", arguments: args });
  const list = textOf(await discover({}));
  expect(list).toEqual(
    expect.arrayContaining([
      { name: "app.step", summary: expect.any(String), effect: "control" },
      { name: "animation.clip_keys", summary: expect.any(String), effect: "read" },
      { name: "render.screenshot", summary: "Writes a solid 2×2 PNG.", effect: "read" },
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
  expect(textOf(missing)).toMatchObject({ kind: "icicle.unknown_name" });
});

test("icicle_call spawns an Entity that a Step then counts", async () => {
  const mcp = await connect("2026-07-28");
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
  const mcp = await connect("2026-07-28");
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
  const mcp = await connect("2026-07-28");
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
  const mcp = await connect("2026-07-28");
  const result = await mcp.callTool({
    name: "icicle_run",
    arguments: { script: "checks.run.json", seed: 3 },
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

test("--read-only rejects write and control methods, in calls and in Run Scripts", async () => {
  const mcp = await connect("2026-07-28", "--read-only");
  const { tools } = await mcp.listTools();
  expect(tools.map((t) => [t.name, t.annotations?.readOnlyHint])).toEqual([
    ["icicle_discover", true],
    ["icicle_call", true],
    ["icicle_screenshot", true],
    ["icicle_thumbnail", true],
    ["icicle_run", true],
  ]);
  const call = (method: string, params: Record<string, unknown>) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  const spawn = await call("world.spawn_entity", { components: { "game.Counter": {} } });
  expect(spawn.isError).toBe(true);
  expect(textOf(spawn)).toMatchObject({ kind: "icicle.forbidden" });
  const step = await call("app.step", {});
  expect(step.isError).toBe(true);
  expect(textOf(step)).toMatchObject({ kind: "icicle.forbidden" });
  expect((await call("world.query", { with: [] })).isError).toBeFalsy();

  const run = (call: string, params: object) =>
    mcp.callTool({
      name: "icicle_run",
      arguments: { script: { format: "icicle.run@1", steps: [{ frame: 1, call, params }] } },
    });
  const write = await run("world.spawn_entity", { components: {} });
  expect(write.isError).toBe(true);
  expect(textOf(write)).toMatchObject({ kind: "icicle.forbidden" });
  const read = await run("world.hash", {});
  expect(read.structuredContent).toMatchObject({ ok: true, frames: 1 });
});

/** An App served over local HTTP, as `icicle serve --http` serves it, closed after the test. */
async function servedApp(): Promise<Serving> {
  const serving = await serve({ game: project, http: { port: 0 } });
  onTestFinished(() => serving.close());
  return serving;
}

test("--url connects to a running App: icicle_call writes and reads it, and no Project means no icicle_run", async () => {
  const { url } = await servedApp();
  const mcp = await start("2026-07-28", ["--url", url as string]);
  expect((await mcp.listTools()).tools.map((t) => t.name)).toEqual([
    "icicle_discover",
    "icicle_call",
    "icicle_screenshot",
    "icicle_thumbnail",
  ]);
  const call = (method: string, params: object = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  await call("world.spawn_entity", { sceneId: "remote", components: { "game.Counter": { n: 1 } } });
  await call("app.step", { frames: 1 });
  expect(textOf(await call("world.get_components", { entity: "remote" }))).toMatchObject({
    components: { "game.Counter": { n: 2 } },
  });
});

test("--read-only with --url rejects write and control methods before they reach the App", async () => {
  const { url } = await servedApp();
  const mcp = await start("2026-07-28", ["--url", url as string, "--read-only"]);
  const call = (method: string, params: object = {}) =>
    mcp.callTool({ name: "icicle_call", arguments: { method, params } });
  for (const method of ["world.spawn_entity", "app.step"]) {
    const refused = await call(method, { components: {} });
    expect(refused.isError).toBe(true);
    expect(textOf(refused)).toMatchObject({ kind: "icicle.forbidden" });
  }
  expect(textOf(await call("world.query", { with: [] }))).toMatchObject({ total: 0 });
  expect(textOf(await call("app.info"))).toMatchObject({ paused: true });
});

test("with --url, a call fails with icicle.disconnected once the App is gone", async () => {
  const served = await servedApp();
  const url = served.url as string;
  const mcp = await start("2026-07-28", ["--url", url]);
  const info = () => mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect((await info()).isError).toBeFalsy();
  await served.close();
  const gone = await info();
  expect(gone.isError).toBe(true);
  expect(textOf(gone)).toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining(url),
  });
});

test("with --url, a call fails with icicle.disconnected when the connection drops before the answer, or no App answers", async () => {
  // At /drop, an endpoint that takes the request and closes the connection without an answer;
  // elsewhere, a web page instead of an App.
  const other = createServer((request, response) =>
    request.url === "/drop" ? request.socket.destroy() : response.end("<!doctype html>"),
  );
  await new Promise<void>((listening) => other.listen(0, "127.0.0.1", listening));
  onTestFinished(() => void other.close());
  const { port } = other.address() as AddressInfo;
  for (const path of ["/drop", "/"]) {
    const elsewhere = await start("2026-07-28", ["--url", `http://127.0.0.1:${port}${path}`]);
    const call = await elsewhere.callTool({
      name: "icicle_call",
      arguments: { method: "app.info" },
    });
    expect(call.isError).toBe(true);
    expect(textOf(call)).toMatchObject({ kind: "icicle.disconnected" });
  }
});

test("--url auto finds the App serving the Project by its Endpoint File, at every call, so a restarted server is found again", async () => {
  const first = await servedApp();
  const mcp = await start("2026-07-28", ["--url", "auto", project]);
  const spawn = () =>
    mcp.callTool({
      name: "icicle_call",
      arguments: { method: "world.spawn_entity", params: { components: {} } },
    });
  expect(textOf(await spawn())).toMatchObject({ entity: expect.any(Number) });
  await first.close();
  await servedApp();
  // The new App's World is empty: the spawn reached it, not the closed one.
  expect((await spawn()).isError).toBeFalsy();
  const counted = await mcp.callTool({
    name: "icicle_call",
    arguments: { method: "world.query", params: { with: [] } },
  });
  expect(textOf(counted)).toMatchObject({ total: 1 });
});

/** A local HTTP server that takes requests and never answers them, closed after the test. */
async function stuckEndpoint(): Promise<string> {
  const stuck = createServer(() => {});
  await new Promise<void>((listening) => stuck.listen(0, "127.0.0.1", listening));
  onTestFinished(() => {
    stuck.closeAllConnections();
    stuck.close();
  });
  return `http://127.0.0.1:${(stuck.address() as AddressInfo).port}/__icicle/rpc`;
}

test("--timeout fails a call the App does not answer in time with icicle.timeout", async () => {
  const mcp = await start("2026-07-28", ["--url", await stuckEndpoint(), "--timeout", "100"]);
  const call = await mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect(call.isError).toBe(true);
  expect(textOf(call)).toMatchObject({ kind: "icicle.timeout" });
});

/**
 * A Relay whose Apps are `apps`, the latest last: each answers every method but rpc.discover with
 * its appId, and its Instance Id where `instances` has one, one request of a batch after another.
 * Like the Relay, a message without an appId goes to the latest App. `reached` hears each request
 * as it reaches the App, before the App answers it.
 */
async function fakeRelay(
  apps: string[],
  instances = new Map<string, string>(),
  reached: (method: string) => void = () => {},
): Promise<string> {
  const relay = createServer(async (request, response) => {
    const path = request.url ?? "";
    if (path === "/__icicle/apps")
      return void response.end(JSON.stringify(apps.map((appId) => ({ appId }))));
    let body = "";
    for await (const chunk of request) body += chunk;
    const appId = /^\/__icicle\/rpc(?:\/(.+))?$/.exec(path)?.[1] ?? apps.at(-1);
    if (appId === undefined || !apps.includes(appId)) {
      response.statusCode = 404;
      const error = {
        code: -32001,
        message: `No App "${appId}".`,
        data: { kind: "icicle.unknown_name" },
      };
      return void response.end(JSON.stringify({ jsonrpc: "2.0", id: null, error }));
    }
    const methods = [{ name: "app.info", "x-icicle-effect": "read" }];
    const answer = ({ id, method }: { id: unknown; method: string }) => {
      reached(method);
      const instance = instances.get(appId);
      const result =
        method === "rpc.discover" ? { methods } : { appId, ...(instance && { instance }) };
      return { jsonrpc: "2.0", id, result };
    };
    const message = JSON.parse(body);
    response.end(JSON.stringify(Array.isArray(message) ? message.map(answer) : answer(message)));
  });
  await new Promise<void>((listening) => relay.listen(0, "127.0.0.1", listening));
  onTestFinished(() => void relay.close());
  return `http://127.0.0.1:${(relay.address() as AddressInfo).port}/__icicle/rpc`;
}

test("--read-only keeps calling the App the Relay's url reached at the first call, and fails once that App is gone instead of calling another", async () => {
  const apps = ["edit"];
  const mcp = await start("2026-07-28", ["--url", await fakeRelay(apps), "--read-only"]);
  const info = () => mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect(textOf(await info())).toEqual({ appId: "edit" });
  apps.push("play");
  expect(textOf(await info())).toEqual({ appId: "edit" });
  apps.splice(0, 1);
  const gone = await info();
  expect(gone.isError).toBe(true);
  expect(textOf(gone)).toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });
});

test("--read-only fails once the App it keeps to is rebuilt under the same appId, instead of calling the new build", async () => {
  const instances = new Map([["edit", "first"]]);
  const mcp = await start("2026-07-28", [
    "--url",
    await fakeRelay(["edit"], instances),
    "--read-only",
  ]);
  const info = () => mcp.callTool({ name: "icicle_call", arguments: { method: "app.info" } });
  expect(textOf(await info())).toEqual({ appId: "edit", instance: "first" });
  instances.set("edit", "second");
  const rebuilt = await info();
  expect(rebuilt.isError).toBe(true);
  expect(textOf(rebuilt)).toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });
});

test("--read-only fails a call that reaches the App it keeps to just after a rebuild, instead of answering it from the new build", async () => {
  const instances = new Map([["edit", "first"]]);
  // The rebuild lands after anything a client checked before its call, as the call arrives.
  const url = await fakeRelay(["edit"], instances, (method) => {
    if (method === "world.stats") instances.set("edit", "second");
  });
  const mcp = await start("2026-07-28", ["--url", url, "--read-only"]);
  const call = (method: string) => mcp.callTool({ name: "icicle_call", arguments: { method } });
  expect(textOf(await call("app.info"))).toEqual({ appId: "edit", instance: "first" });
  const rebuilt = await call("world.stats");
  expect(rebuilt.isError).toBe(true);
  expect(textOf(rebuilt)).toMatchObject({
    kind: "icicle.disconnected",
    message: expect.stringContaining('"edit"'),
  });
});

test("--mode, --seed and --scene build the started App and icicle_run's, as app.info and their Worlds show", async () => {
  const scene = join(project, "probe.scene.json");
  const mcp = await connect("2026-07-28", "--mode", "edit", "--seed", "9", "--scene", scene);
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
