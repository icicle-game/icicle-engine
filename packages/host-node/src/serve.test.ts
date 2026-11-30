import { once } from "node:events";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { createServer, request } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { PassThrough } from "node:stream";
import {
  type AnyPlugin,
  createInspectionClient,
  defineMethod,
  definePlugin,
  type Optional,
  type Send,
  schema,
} from "@icicle-engine/core";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import type { AppHost } from "./app-host.ts";
import { type Serving, serve, serveInProcess, untilSignal } from "./serve.ts";

let pokes = 0;
const game = definePlugin({
  name: "game",
  register: [
    defineMethod({
      id: "game.poke",
      summary: "Counts pokes.",
      effect: "write",
      params: schema.empty(),
      result: schema.number(),
      handle: () => ++pokes,
    }),
  ],
});

let serving: Optional<Serving>;
afterEach(async () => {
  await serving?.close();
  serving = undefined;
});

/** Serves `game` on in-memory stdio and sends one line at a time. */
async function overStdio(readOnly = false): Promise<Send> {
  const input = new PassThrough();
  const output = new PassThrough({ encoding: "utf8" });
  serving = await serve({ game, input, output, readOnly });
  return async (message) => {
    input.write(`${message}\n`);
    for (;;) {
      const [line] = (await once(output, "data")) as [string];
      // A notification is no answer.
      if (!line.startsWith('{"jsonrpc":"2.0","method"')) return line.trimEnd();
    }
  };
}

function post(url: string, body: string, headers: Record<string, string> = {}) {
  return new Promise<{ status: number; body: string }>((resolve, reject) => {
    const req = request(url, { method: "POST", headers }, async (res) => {
      let text = "";
      for await (const chunk of res) text += chunk;
      resolve({ status: res.statusCode as number, body: text });
    });
    req.on("error", reject).end(body);
  });
}

const discover = JSON.stringify({ jsonrpc: "2.0", id: 1, method: "rpc.discover" });
const info = JSON.stringify({ jsonrpc: "2.0", id: 1, method: "app.info" });

test("rpc.discover answers over stdio, one JSON-RPC message per line", async () => {
  const client = createInspectionClient(await overStdio());
  const { methods } = await client.call("rpc.discover", {});
  expect(methods.map((m) => m.name)).toContain("game.poke");
});

test("the stdio transport ends when its input does", async () => {
  const input = new PassThrough();
  serving = await serve({ game, input, output: new PassThrough() });
  input.end();
  await serving.closed;
});

test("a serve client can read the most recent Step Profile", async () => {
  const client = createInspectionClient(await overStdio());
  expect(await client.call("perf.profile")).toEqual({ spans: [], schedules: [] });
  await client.call("app.step");
  expect((await client.call("perf.profile")).spans).toEqual(
    expect.arrayContaining([
      expect.objectContaining({ system: "icicle.applyAssetLoads", thread: "app" }),
    ]),
  );
});

test("rpc.discover answers over HTTP POST at 127.0.0.1/__icicle/rpc", async () => {
  serving = await serve({ game, http: { port: 0 } });
  expect(serving.url).toMatch(/^http:\/\/127\.0\.0\.1:\d+\/__icicle\/rpc$/);
  const { status, body } = await post(serving.url as string, discover);
  expect(status).toBe(200);
  expect(JSON.parse(body).result.methods.map((m: { name: string }) => m.name)).toContain(
    "rpc.discover",
  );
});

test("HTTP refuses other hosts and origins, other paths and other verbs", async () => {
  serving = await serve({ game, http: { port: 0 } });
  const url = serving.url as string;
  expect((await post(url, discover, { Host: "evil.example:80" })).status).toBe(403);
  expect((await post(url, discover, { Origin: "https://evil.example" })).status).toBe(403);
  expect((await post(url, discover, { Origin: "http://localhost:5173" })).status).toBe(200);
  expect((await post(url.replace("/__icicle/rpc", "/other"), discover)).status).toBe(404);
  const get = await new Promise<number>((resolve) =>
    request(url, (res) => resolve(res.statusCode as number)).end(),
  );
  expect(get).toBe(405);
});

test("read-only mode forbids write and control methods, in batches too", async () => {
  const send = await overStdio(true);
  const client = createInspectionClient(send);
  await expect(client.call("game.poke", {})).rejects.toMatchObject({
    kind: "icicle.forbidden",
    code: -32003,
  });
  const batch = await send(
    JSON.stringify([
      { jsonrpc: "2.0", id: 1, method: "game.poke" },
      { jsonrpc: "2.0", id: 2, method: "perf.read" },
      { jsonrpc: "2.0", method: "game.poke" },
    ]),
  );
  const answers = JSON.parse(batch as string) as {
    id: number;
    error?: { data: { kind: string } };
  }[];
  expect(answers.toSorted((a, b) => a.id - b.id)).toMatchObject([
    { id: 1, error: { data: { kind: "icicle.forbidden" } } },
    { id: 2, result: { counters: {} } },
  ]);
  expect(pokes).toBe(0);
});

test("the Driver starts paused, app.step advances by hand, and app.resume runs it in real time", async () => {
  const client = createInspectionClient(await overStdio());
  expect(await client.call("app.step", { frames: 3, dt: 0.5 })).toEqual({ frame: 3, time: 1.5 });
  expect(await client.call("app.step", { hash: true })).toMatchObject({
    frame: 4,
    worldHash: expect.stringMatching(/^[0-9a-f]{16}$/),
  });
  expect(await client.call("app.resume")).toEqual({ frame: 4 });
  await expect(client.call("app.step")).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await new Promise((resolve) => setTimeout(resolve, 100));
  const { frame } = await client.call("app.pause");
  expect(frame).toBeGreaterThan(4);
  await new Promise((resolve) => setTimeout(resolve, 50));
  expect(await client.call("app.step")).toMatchObject({ frame: frame + 1 });
});

test("over stdio a subscriber gets rpc.notify lines for an Entity it spawned, until it unsubscribes", async () => {
  const input = new PassThrough();
  const output = new PassThrough({ encoding: "utf8" });
  serving = await serve({ game, input, output });
  const lines = createInterface({ input: output })[Symbol.asyncIterator]();
  /** Every line up to and including the response to this request. */
  const call = async (id: number, method: string, params: object) => {
    input.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
    const got = [];
    for (;;) {
      const message = JSON.parse((await lines.next()).value as string);
      got.push(message);
      if (message.id === id) return got;
    }
  };
  const [{ result }] = await call(1, "rpc.subscribe", { method: "world.changes" });
  expect(await call(2, "world.spawn_entity", { components: {}, sceneId: "hero" })).toMatchObject([
    {
      method: "rpc.notify",
      params: {
        subscription: result.subscription,
        result: { structural: [{ kind: "spawn", components: ["icicle.SceneId"] }] },
      },
    },
    { id: 2, result: { sceneId: "hero" } },
  ]);
  await call(3, "rpc.unsubscribe", { subscription: result.subscription });
  expect(await call(4, "world.spawn_entity", { components: {}, sceneId: "villain" })).toEqual([
    expect.objectContaining({ id: 4 }),
  ]);
});

test("HTTP cannot push, so rpc.subscribe fails there with icicle.bad_state", async () => {
  serving = await serve({ game, http: { port: 0 } });
  const subscribe = {
    jsonrpc: "2.0",
    id: 1,
    method: "rpc.subscribe",
    params: { method: "world.changes" },
  };
  const { body } = await post(serving.url as string, JSON.stringify(subscribe));
  expect(JSON.parse(body)).toMatchObject({ error: { data: { kind: "icicle.bad_state" } } });
});

test("serve answers the Host Methods host.apps and host.project for its one App", async () => {
  const client = createInspectionClient(await overStdio());
  const { instance } = await client.call("app.info");
  expect(await client.call("host.apps")).toEqual([
    {
      appId: "main",
      mode: "play",
      role: "game",
      game: "game",
      executor: "single",
      generation: 0,
      instance,
      status: "paused",
    },
  ]);
  await client.call("app.resume");
  expect(await client.call("host.apps")).toMatchObject([{ status: "running" }]);
  await expect(client.call("host.project")).rejects.toMatchObject({
    kind: "icicle.bad_state",
    hint: expect.stringContaining("project.icicle"),
  });
  const names = (await client.call("rpc.discover")).methods.map((m) => m.name);
  expect(names).toEqual(expect.arrayContaining(["host.apps", "host.project", "game.poke"]));
});

/** A Project directory whose Game adds nothing. */
async function project(): Promise<string> {
  const root = await mkdtemp(join(tmpdir(), "icicle-serve-"));
  onTestFinished(() => rm(root, { recursive: true, force: true }));
  await writeFile(join(root, "game.js"), 'export default { name: "game", build() {} };\n');
  const manifest =
    'format = "icicle.project@2"\ngame = "icicle.script:game.js"\nassets = "assets"\ncode = "src"\n';
  await writeFile(join(root, "project.icicle"), manifest);
  return root;
}

const endpointOf = async (root: string) =>
  JSON.parse(await readFile(join(root, ".icicle/endpoint.json"), "utf8"));

test("serving a Project over HTTP writes its Endpoint File, with the url and its App, and removes it on close", async () => {
  const root = await project();
  serving = await serve({ game: root, http: { port: 0 } });
  expect(await endpointOf(root)).toEqual({
    format: "icicle.endpoint@1",
    url: serving.url,
    apps: ["main"],
  });
  await serving.close();
  serving = undefined;
  await expect(endpointOf(root)).rejects.toMatchObject({ code: "ENOENT" });
});

test("a server that closes leaves the Endpoint File another server of the Project has written since", async () => {
  const root = await project();
  const first = await serve({ game: root, http: { port: 0 } });
  serving = await serve({ game: root, http: { port: 0 } });
  await first.close();
  expect(await endpointOf(root)).toMatchObject({ url: serving.url });
});

test("HTTP lists its one App, with its Instance Id, at GET /__icicle/apps and serves it at /__icicle/rpc/main too", async () => {
  serving = await serve({ game, http: { port: 0 } });
  const url = serving.url as string;
  const apps = await fetch(url.replace("/rpc", "/apps"));
  const { instance } = JSON.parse((await post(url, info)).body).result;
  expect(await apps.json()).toEqual([{ appId: "main", instance }]);
  const { status, body } = await post(`${url}/main`, discover);
  expect(status).toBe(200);
  expect(JSON.parse(body).result.methods.map((m: { name: string }) => m.name)).toContain(
    "game.poke",
  );
  const unknown = await post(`${url}/other`, discover);
  expect(unknown.status).toBe(404);
  expect(JSON.parse(unknown.body)).toMatchObject({
    jsonrpc: "2.0",
    id: null,
    error: { code: -32001, data: { kind: "icicle.unknown_name", candidates: ["main"] } },
  });
});

test("an agent over HTTP creates an App, reaches each App at its appId, and the Endpoint File lists them", async () => {
  const root = await project();
  serving = await serve({ game: root, http: { port: 0 } });
  const url = serving.url as string;
  const main = createInspectionClient(async (m) => (await post(url, m)).body);
  const play = createInspectionClient(async (m) => (await post(`${url}/play`, m)).body);
  const created = await main.call("host.create_app", { appId: "play", mode: "play" });
  expect(created).toMatchObject({ appId: "play", role: "game", status: "running" });
  expect((await play.call("app.info")).instance).toBe(created.instance);
  expect((await main.call("app.info")).instance).not.toBe(created.instance);
  const listed = await (await fetch(url.replace("/rpc", "/apps"))).json();
  expect(listed.map((a: { appId: string }) => a.appId)).toEqual(["main", "play"]);
  await vi.waitFor(async () => expect((await endpointOf(root)).apps).toEqual(["main", "play"]));

  await play.call("host.dispose_app", { appId: "play" });
  expect((await post(`${url}/play`, info)).status).toBe(404);
  await vi.waitFor(async () => expect((await endpointOf(root)).apps).toEqual(["main"]));
});

test("serving with an Editor adds the Editor App, which reaches main only through the endpoint it is given, and the Endpoint File lists it", async () => {
  const root = await project();
  serving = await serve({
    game: root,
    http: { port: 0 },
    editor: (appHost) =>
      definePlugin({
        name: "studio",
        register: [
          defineMethod({
            id: "studio.main_instance",
            summary: "Reads the Instance Id of main through the Editor's endpoint.",
            effect: "read",
            params: schema.empty(),
            result: schema.string(),
            handle: async () =>
              (await createInspectionClient(appHost.connect("main")).call("app.info")).instance,
          }),
        ],
      }),
  });
  const url = serving.url as string;
  const editor = createInspectionClient(async (m) => (await post(`${url}/editor`, m)).body);
  expect(await editor.call("host.apps")).toMatchObject([
    { appId: "main", role: "game" },
    { appId: "editor", role: "editor", mode: "play", game: "studio" },
  ]);
  const { instance } = JSON.parse((await post(url, info)).body).result;
  expect(await editor.call("studio.main_instance" as never)).toBe(instance);
  expect((await endpointOf(root)).apps).toEqual(["main", "editor"]);
});

test("when the Editor opens another Project the Endpoint File moves to it, and goes when it closes the Project", async () => {
  const first = await project();
  const second = await project();
  let host: Optional<AppHost>;
  serving = await serve({
    game: first,
    http: { port: 0 },
    editor: (appHost) => {
      host = appHost;
      return definePlugin({ name: "studio", build() {} });
    },
  });
  await host?.open(second);
  await vi.waitFor(async () =>
    expect(await endpointOf(second)).toMatchObject({ url: serving?.url, apps: ["editor", "main"] }),
  );
  await expect(endpointOf(first)).rejects.toMatchObject({ code: "ENOENT" });
  await host?.open(undefined);
  await vi.waitFor(() => expect(endpointOf(second)).rejects.toMatchObject({ code: "ENOENT" }));
});

/** A port to serve on; with `taken` another server holds it until the test ends. */
async function localPort(taken: boolean): Promise<number> {
  const server = createServer().listen(0, "127.0.0.1");
  await once(server, "listening");
  const { port } = server.address() as AddressInfo;
  const close = () => once(server.close(), "close").then(() => {});
  if (taken) onTestFinished(close);
  else await close();
  return port;
}

test.each([
  ["Editor's making", /no Editor today/, ["game"]],
  ["Editor App's start", /no Editor today/, ["game"]],
  ["port", /EADDRINUSE/, ["game", "studio"]],
  ["Endpoint File", /ENOTDIR|EEXIST/, ["studio"]],
])(
  "serve that fails at the %s disposes the Apps it had started and frees its port",
  async (failing, error, started) => {
    const disposed: string[] = [];
    const recording = (name: string, start?: () => void) =>
      definePlugin({ name, ...(start && { start }), dispose: () => void disposed.push(name) });
    const fail = () => {
      throw new Error("no Editor today");
    };
    let served: AnyPlugin | string = recording("game");
    if (failing === "Endpoint File") {
      served = await project();
      await writeFile(join(served, ".icicle"), "a file where the directory goes");
    }
    const port = await localPort(failing === "port");
    const serving = serve({
      game: served,
      http: { port },
      editor() {
        if (failing === "Editor's making") fail();
        return recording("studio", failing === "Editor App's start" ? fail : undefined);
      },
    });
    await expect(serving).rejects.toThrow(error);
    expect(disposed.sort()).toEqual(started);
    if (failing === "port") return;
    const next = createServer().listen(port, "127.0.0.1");
    await once(next, "listening");
    next.close();
  },
);

test("stdio whose output fails disposes the Apps and closes with the failure", async () => {
  let disposed = false;
  const input = new PassThrough();
  const { closed } = await serve({
    game: definePlugin({
      name: "game",
      dispose() {
        disposed = true;
      },
    }),
    input,
    output: {
      write() {
        throw new Error("broken pipe");
      },
    },
  });
  input.write(`${info}\n`);
  await expect(closed).rejects.toThrow("broken pipe");
  expect(disposed).toBe(true);
});

test("HTTP decodes multi-byte UTF-8 JSON-RPC bodies split across chunks", async () => {
  const echo = definePlugin({
    name: "echo",
    register: [
      defineMethod({
        id: "echo.say",
        summary: "Echoes a string.",
        effect: "read",
        params: schema.object({ text: schema.string() }),
        result: schema.string(),
        handle: ({ text }) => text,
      }),
    ],
  });
  serving = await serve({ game: echo, http: { port: 0 } });
  const payload = JSON.stringify({
    jsonrpc: "2.0",
    id: 1,
    method: "echo.say",
    params: { text: "你好世界😀🚀" },
  });
  const bytes = Buffer.from(payload, "utf8");
  const answer = await new Promise<{ status: number; body: string }>((resolve, reject) => {
    const req = request(
      serving?.url as string,
      { method: "POST", headers: { "Transfer-Encoding": "chunked" } },
      async (res) => {
        const chunks: Buffer[] = [];
        for await (const chunk of res) chunks.push(chunk as Buffer);
        resolve({
          status: res.statusCode as number,
          body: Buffer.concat(chunks).toString("utf8"),
        });
      },
    );
    req.on("error", reject);
    req.on("socket", (socket) => socket.setNoDelay(true));
    void (async () => {
      for (let i = 0; i < bytes.length; i++) {
        req.write(bytes.subarray(i, i + 1));
        await new Promise((done) => setTimeout(done, 1));
      }
      req.end();
    })();
  });
  expect(answer.status).toBe(200);
  expect(JSON.parse(answer.body)).toEqual({ jsonrpc: "2.0", id: 1, result: "你好世界😀🚀" });
});

test("closing a server whose Endpoint File was corrupted completes without throwing", async () => {
  const root = await project();
  serving = await serve({ game: root, http: { port: 0 } });
  await writeFile(join(root, ".icicle", "endpoint.json"), "{corrupt", "utf8");
  await expect(serving.close()).resolves.toBeUndefined();
  serving = undefined;
});

test("serveInProcess dispatches Inspection and Host Methods directly without stdio or HTTP", async () => {
  const root = await project();
  const inProcess = await serveInProcess({ game: root });
  serving = inProcess;
  expect(inProcess.url).toBeUndefined();
  const client = createInspectionClient(inProcess.send);
  const { instance } = await client.call("app.info");
  expect(await client.call("host.apps")).toMatchObject([
    { appId: "main", mode: "play", game: "game.js", instance, status: "paused" },
  ]);
  expect(await client.call("host.project")).toMatchObject({
    gamePath: "game.js",
    assets: "assets",
  });
  expect(await client.call("app.step", { frames: 2, dt: 0.25 })).toEqual({ frame: 2, time: 0.5 });
});

test("serveInProcess enforces readOnly and closes cleanly, rejecting further sends", async () => {
  const inProcess = await serveInProcess({ game, readOnly: true });
  serving = inProcess;
  const client = createInspectionClient(inProcess.send);
  await expect(client.call("game.poke", {})).rejects.toMatchObject({ kind: "icicle.forbidden" });
  expect(await client.call("app.info")).toMatchObject({ paused: true });

  await inProcess.close();
  await expect(inProcess.closed).resolves.toBeUndefined();
  await expect(inProcess.close()).resolves.toBeUndefined();
  await expect(client.call("app.info")).rejects.toMatchObject({ kind: "icicle.disconnected" });
  serving = undefined;
});

test("serveInProcess close stops a resumed Driver before resolving closed", async () => {
  const inProcess = await serveInProcess({ game });
  serving = inProcess;
  const client = createInspectionClient(inProcess.send);
  await client.call("app.resume");
  await new Promise((resolve) => setTimeout(resolve, 40));
  await inProcess.close();
  await expect(inProcess.closed).resolves.toBeUndefined();
  serving = undefined;
});

test.each(["SIGINT", "SIGTERM"] as const)(
  "untilSignal closes once on the first %s, then leaves signals to the process",
  async (signal) => {
    const before = process.listenerCount(signal);
    const ended = Promise.withResolvers<string>();
    const close = vi.fn();
    const closed = untilSignal(ended.promise, close);
    process.emit(signal);
    expect(process.listenerCount(signal)).toBe(before);
    expect(close).toHaveBeenCalledOnce();
    ended.resolve("done");
    expect(await closed).toBe("done");
  },
);

test("untilSignal leaves signals to the process once the server has ended, and rejects when closing fails", async () => {
  const before = process.listenerCount("SIGTERM");
  expect(await untilSignal(Promise.resolve("done"), () => {})).toBe("done");
  expect(process.listenerCount("SIGTERM")).toBe(before);
  const failing = untilSignal(new Promise(() => {}), async () => {
    throw new Error("cannot close");
  });
  process.emit("SIGTERM");
  await expect(failing).rejects.toThrow("cannot close");
});
