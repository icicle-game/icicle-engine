import { once } from "node:events";
import { request } from "node:http";
import { createInterface } from "node:readline";
import { PassThrough } from "node:stream";
import {
  createInspectionClient,
  definePlugin,
  InspectionMethodKind,
  inspectionMethod,
  type Send,
  schema,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { type Serving, serve } from "./serve.ts";

let pokes = 0;
const game = definePlugin({
  name: "game",
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
        id: "game.poke",
        summary: "Counts pokes.",
        effect: "write",
        params: schema.object({}),
        result: schema.number(),
        handle: () => ++pokes,
      }),
    ),
});

let serving: Serving | undefined;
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
    const [line] = (await once(output, "data")) as [string];
    return line.trimEnd();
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
  expect(await client.call("host.apps")).toEqual([
    {
      appId: "main",
      mode: "play",
      game: "game",
      executor: "single",
      generation: 0,
      status: "paused",
    },
  ]);
  await client.call("app.resume");
  expect(await client.call("host.apps")).toMatchObject([{ status: "running" }]);
  await expect(client.call("host.project")).rejects.toMatchObject({ kind: "icicle.bad_state" });
  const names = (await client.call("rpc.discover")).methods.map((m) => m.name);
  expect(names).toEqual(expect.arrayContaining(["host.apps", "host.project", "game.poke"]));
});
