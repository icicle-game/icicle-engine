import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { type App, createApp } from "./app.ts";
import { ComponentKind, defineComponent, enumOf, f32, u32, vec3f } from "./component.ts";
import {
  defineMethod,
  InspectionMethodKind,
  InspectionPlugin,
  serveInspection,
} from "./inspection.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin, importPlugin, type PluginRef } from "./plugin.ts";
import { createInspectionClient, IcicleError, type InspectionClient } from "./protocol-client.ts";
import type { AppBuildError } from "./registry.ts";
import { Update } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem } from "./system.ts";

const add = defineMethod({
  id: "game.add",
  summary: "Adds two numbers.",
  effect: "read",
  params: schema.object({ a: schema.number(), b: schema.optional(schema.number()) }),
  result: schema.number(),
  handle: ({ a, b = 0 }) => a + b,
});

const game = definePlugin({
  name: "game",
  build(app) {
    app.add(InspectionMethodKind, add);
  },
});

function connect(plugins: readonly PluginRef[] = [InspectionPlugin, game]) {
  const app = createApp({ plugins });
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("a registered Inspection Method answers calls through the client", async () => {
  const { client } = connect();
  expect(await client.call("game.add", { a: 2, b: 3 })).toBe(5);
});

test("params that do not match the method's Schema fail with -32602 and the path to the problem", async () => {
  const { client } = connect();
  const error = await client.call("game.add", { a: 1, b: "2" }).catch((e: unknown) => e);
  expect(error).toBeInstanceOf(IcicleError);
  expect(error).toMatchObject({ code: -32602, kind: "icicle.invalid_params", path: "b" });
  expect((error as Error).message).toBe('Invalid params: "b" must be a number.');
});

test("a params Schema whose check throws fails the call with a kind and a code", async () => {
  const broken = defineMethod({
    id: "game.broken",
    summary: "Has a params Schema that throws.",
    effect: "read",
    params: schema.raw<object>({ type: "object" }, () => {
      throw new TypeError("no such variant");
    }),
    result: schema.null(),
    handle: () => null,
  });
  const { client } = connect([
    InspectionPlugin,
    definePlugin({ name: "game.broken", register: [broken] }),
  ]);
  await expect(client.call("game.broken", {})).rejects.toMatchObject({
    code: -32010,
    kind: "icicle.method_failed",
    message: 'Method "game.broken" failed: no such variant',
  });
});

test("an unknown method fails with -32601 and the closest method names as candidates", async () => {
  const { client } = connect();
  const error = await client.call("game.ad", { a: 1 }).catch((e: unknown) => e);
  expect(error).toMatchObject({
    code: -32601,
    kind: "icicle.method_not_found",
    candidates: ["game.add"],
    hint: "Call rpc.discover to list every method.",
  });
  expect((error as Error).message).toBe('Method "game.ad" is not registered.');
});

test("rpc.discover describes every method as OpenRPC, sorted by name whatever the Plugin order", async () => {
  const reset = defineMethod({
    id: "game.reset",
    summary: "Resets the game.",
    effect: "control",
    params: schema.object({}),
    result: schema.boolean(),
    handle: () => true,
  });
  const late = definePlugin({
    name: "game.late",
    build: (app) => void app.add(InspectionMethodKind, reset),
  });
  const a = await connect([late, InspectionPlugin, game]).client.call("rpc.discover");
  const b = await connect([game, late, InspectionPlugin]).client.call("rpc.discover");
  expect(a).toEqual(b);
  const names = a.methods.map((m) => m.name);
  expect(names).toEqual(names.toSorted());
  expect(names.filter((n) => n.startsWith("game."))).toEqual(["game.add", "game.reset"]);
  const shown = ["game.add", "game.reset", "rpc.discover"];
  expect({ ...a, methods: a.methods.filter((m) => shown.includes(m.name)) }).toEqual({
    openrpc: "1.3.2",
    info: { title: "icicle", version: "0.0.0" },
    methods: [
      {
        name: "game.add",
        summary: "Adds two numbers.",
        paramStructure: "by-name",
        params: [
          { name: "a", required: true, schema: { type: "number" } },
          { name: "b", required: false, schema: { type: "number" } },
        ],
        result: { name: "result", schema: { type: "number" } },
        "x-icicle-effect": "read",
        "x-icicle-plugin": "game",
      },
      {
        name: "game.reset",
        summary: "Resets the game.",
        paramStructure: "by-name",
        params: [],
        result: { name: "result", schema: { type: "boolean" } },
        "x-icicle-effect": "control",
        "x-icicle-plugin": "game.late",
      },
      {
        name: "rpc.discover",
        summary: "Describes every Inspection Method of this App as an OpenRPC document.",
        paramStructure: "by-name",
        params: [],
        result: {
          name: "result",
          schema: { $ref: "https://meta.open-rpc.org/" },
        },
        "x-icicle-effect": "read",
        "x-icicle-plugin": "icicle.inspection",
      },
    ],
  });
});

test("app.info reports whether the App was built in Edit Mode or Play Mode", async () => {
  const app = createApp({ plugins: [InspectionPlugin], mode: "edit" });
  expect(await createInspectionClient(serveInspection(app)).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "edit",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: 0,
    time: 0,
  });
  expect(await connect().client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: 0,
    time: 0,
  });
});

test("app.info counts the Steps run and the simulated seconds they covered", async () => {
  const app = createApp({ plugins: [InspectionPlugin] });
  await app.start();
  const info = () => createInspectionClient(serveInspection(app)).call("app.info");
  expect(await info()).toMatchObject({ frame: 0, time: 0 });
  app.step(0.25);
  app.step(0.5);
  expect(await info()).toMatchObject({ frame: 2, time: 0.75 });
  await app.dispose();
});

test("app.info reports the seed the App was built with", async () => {
  const app = createApp({ plugins: [InspectionPlugin], configure: { "icicle.app": { seed: 9 } } });
  expect(await createInspectionClient(serveInspection(app)).call("app.info")).toMatchObject({
    seed: 9,
  });
  expect(await connect().client.call("app.info")).toMatchObject({ seed: 0 });
});

test("app.info gives the App's Instance Id, which an App built again from the same options does not share", async () => {
  const info = (app: App) => createInspectionClient(serveInspection(app)).call("app.info");
  const first = createApp({ plugins: [InspectionPlugin] });
  const again = createApp({ plugins: [InspectionPlugin] });
  const { instance } = await info(first);
  expect(instance).toMatch(/^[0-9a-f]{16}$/);
  expect(instance).toBe(first.instance);
  expect((await info(first)).instance).toBe(instance);
  expect((await info(again)).instance).not.toBe(instance);
});

test("app.info names the Executor the App runs on, as built", async () => {
  const counted = createApp({
    plugins: [InspectionPlugin],
    executor: ({ single }) => ({ ...single(), kind: "acme.counted" }),
  });
  expect(await createInspectionClient(serveInspection(counted)).call("app.info")).toMatchObject({
    executor: "acme.counted",
  });
  // A Host that cannot share memory leaves `auto` on the Single-Thread Executor.
  expect(await connect().client.call("app.info")).toMatchObject({ executor: "single" });
});

test("app.info reports the threads Systems run on: the Task Pool Workers of the Parallel Executor, else one", async () => {
  const threaded = {
    sharedMemory: true,
    threads: true,
    canBlock: true,
    coreBudget: 8,
    // A Worker that never answers: this App is never started.
    spawnTaskWorker: () => ({ postMessage() {}, onMessage() {}, terminate() {} }),
  };
  const inspection = await importPlugin({
    module: new URL("./inspection.ts", import.meta.url).href,
    export: "InspectionPlugin",
  });
  const parallel = createApp({ plugins: [inspection], host: threaded, workers: 3 });
  expect(await createInspectionClient(serveInspection(parallel)).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "parallel",
    threads: 3,
    frame: 0,
    time: 0,
  });
  await parallel.dispose();
  expect(await connect().client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: 0,
    time: 0,
  });
});

test("app.info names the Host the App runs on", async () => {
  const host = { sharedMemory: false, threads: false, canBlock: false, coreBudget: 1 };
  const app = createApp({ plugins: [InspectionPlugin], host: { ...host, name: "browser" } });
  expect(await createInspectionClient(serveInspection(app)).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    host: "browser",
    executor: "single",
    threads: 1,
    frame: 0,
    time: 0,
  });
});

function buildIssues(plugins: readonly PluginRef[]) {
  try {
    createApp({ plugins });
  } catch (e) {
    return (e as AppBuildError).issues.map(({ code, id, plugins }) => ({ code, id, plugins }));
  }
  return [];
}

test("adding a method name twice fails the App build", () => {
  const again = definePlugin({
    name: "game.again",
    build: (app) => void app.add(InspectionMethodKind, { ...add, summary: "Again." }),
  });
  expect(buildIssues([InspectionPlugin, game, again])).toEqual([
    { code: "registry/duplicate-id", id: "game.add", plugins: ["game", "game.again"] },
  ]);
});

test("method names must be <Namespace>.<snake_case>, params must be named and write params must be params", () => {
  const bad = definePlugin({
    name: "game.bad",
    build(app) {
      app.add(InspectionMethodKind, { ...add, id: "game.addNumbers" });
      app.add(InspectionMethodKind, { ...add, id: "game.math.add" });
      app.add(InspectionMethodKind, { ...add, id: "game.positional", params: schema.number() });
      app.add(InspectionMethodKind, { ...add, id: "game.typo", writeParams: ["pth"] });
    },
  });
  expect(buildIssues([bad]).map((i) => [i.code, i.id])).toEqual([
    ["registry/invalid-entry", "game.addNumbers"],
    ["registry/invalid-entry", "game.math.add"],
    ["registry/invalid-entry", "game.positional"],
    ["registry/invalid-entry", "game.typo"],
  ]);
});

test("a replacement method must keep the params and result Schemas, the effect and the write params", async () => {
  const sum = (b: object) =>
    definePlugin({
      name: "sum",
      requires: [game],
      build: (app) => void app.replace(InspectionMethodKind, "game.add", { ...add, ...b }),
    });
  expect(buildIssues([sum({ result: schema.boolean() })]).map((i) => i.code)).toEqual([
    "registry/contract",
  ]);
  expect(buildIssues([sum({ effect: "write" })]).map((i) => i.code)).toEqual(["registry/contract"]);
  expect(buildIssues([sum({ writeParams: ["b"] })]).map((i) => i.code)).toEqual([
    "registry/contract",
  ]);
  const { client } = connect([InspectionPlugin, sum({ handle: () => 42 })]);
  expect(await client.call("game.add", { a: 1 })).toBe(42);
});

test("a batch runs in order and answers every request that has an id, as an array", async () => {
  const serve = serveInspection(createApp({ plugins: [InspectionPlugin, game] }));
  const batch = [
    { jsonrpc: "2.0", id: 1, method: "game.add", params: { a: 1, b: 2 } },
    { jsonrpc: "2.0", method: "game.add", params: { a: 5 } },
    { jsonrpc: "2.0", id: "x", method: "game.nope" },
    { jsonrpc: "2.0", id: 2, method: "game.add", params: { a: 3 } },
  ];
  const response = JSON.parse((await serve(JSON.stringify(batch))) as string);
  expect(response.map((r: { id: unknown }) => r.id)).toEqual([1, "x", 2]);
  expect(response[0]).toEqual({ jsonrpc: "2.0", id: 1, result: 3 });
  expect(response[1].error.code).toBe(-32601);
  expect(response[2].result).toBe(3);
  expect(await serve(JSON.stringify([batch[1]]))).toBeUndefined();
  expect(await serve(JSON.stringify(batch[1]))).toBeUndefined();
});

test("malformed messages get the standard JSON-RPC errors with id null", async () => {
  const serve = serveInspection(createApp({ plugins: [InspectionPlugin] }));
  const answer = async (message: string) => JSON.parse((await serve(message)) as string);
  expect(await answer("{")).toMatchObject({
    id: null,
    error: { code: -32700, data: { kind: "icicle.parse_error" } },
  });
  for (const message of [
    "[]",
    "7",
    '{"jsonrpc":"1.0","id":1,"method":"rpc.discover"}',
    '{"jsonrpc":"2.0","id":1}',
  ]) {
    expect(await answer(message)).toMatchObject({
      id: null,
      error: { code: -32600, data: { kind: "icicle.invalid_request" } },
    });
  }
  expect(await answer("[7]")).toMatchObject([{ id: null, error: { code: -32600 } }]);
});

test("a method that throws answers with its IcicleError, or icicle.method_failed for other errors", async () => {
  const fail = (id: string, error: Error) =>
    defineMethod({
      ...add,
      id,
      handle: () => {
        throw error;
      },
    });
  const failing = definePlugin({
    name: "game",
    build(app) {
      app.add(
        InspectionMethodKind,
        fail(
          "game.missing",
          new IcicleError("icicle.no_entity", "No Entity 7.", { candidates: ["8"] }),
        ),
      );
      app.add(InspectionMethodKind, fail("game.broken", new TypeError("x is undefined")));
    },
  });
  const { client } = connect([InspectionPlugin, failing]);
  await expect(client.call("game.missing", { a: 1 })).rejects.toMatchObject({
    code: -32002,
    kind: "icicle.no_entity",
    message: "No Entity 7.",
    candidates: ["8"],
  });
  await expect(client.call("game.broken", { a: 1 })).rejects.toMatchObject({
    code: -32010,
    kind: "icicle.method_failed",
    message: 'Method "game.broken" failed: x is undefined',
  });
});

test("registry.schema gives the JSON Schema of each Component, Resource and Message with defaults, and the Plugin that registered each Component and Resource", async () => {
  const Health = defineComponent(
    "game.Health",
    { hp: f32, mood: enumOf("calm", "angry") },
    { version: 2 },
  );
  const Body = defineComponent("game.Body", { at: vec3f }, { requires: [Health] });
  const Hit = defineMessage("game.Hit", { damage: u32 });
  const kinds = definePlugin({
    name: "game.kinds",
    build: (app) =>
      void app.add(ComponentKind, Health).add(ComponentKind, Body).add(MessageKind, Hit),
  });
  const { client } = connect([InspectionPlugin, kinds]);
  const { components, resources, messages } = await client.call("registry.schema");
  expect(components["game.Body"]).toEqual({
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: "game.Body",
    type: "object",
    properties: {
      at: {
        type: "array",
        items: { type: "number" },
        minItems: 3,
        maxItems: 3,
        default: [0, 0, 0],
      },
    },
    additionalProperties: false,
    "x-icicle": {
      version: 1,
      object: false,
      derived: false,
      tag: false,
      requires: ["game.Health"],
      plugin: "game.kinds",
    },
  });
  expect(components["game.Health"]).toMatchObject({
    properties: { mood: { enum: ["calm", "angry"], default: "calm" } },
  });
  expect(components["icicle.SceneId"]).toMatchObject({
    "x-icicle": { object: true, plugin: "icicle.app" },
  });
  expect(resources["icicle.Rng"]).toMatchObject({
    properties: { state: { type: "integer", default: 0 } },
    "x-icicle": { version: 1, object: false, state: true, plugin: "icicle.app" },
  });
  expect(resources["icicle.Assets"]).toMatchObject({ "x-icicle": { state: false } });
  expect(messages["game.Hit"]).toMatchObject({
    title: "game.Hit",
    properties: { damage: { type: "integer", default: 0 } },
  });
});

test("registry.report and schedule.report are the App's own reports", async () => {
  const { app, client } = connect();
  expect(await client.call("registry.report")).toEqual(app.registryReport());
  expect(await client.call("schedule.report")).toEqual(app.scheduleReport());
});

test("an App without the Inspection Protocol Plugin cannot be served", () => {
  expect(() => serveInspection(createApp({ plugins: [game] }))).toThrow(
    "The App has no Inspection Protocol: add icicle.inspection to its Plugins.",
  );
});

test("a call made from a System while the App steps fails with icicle.busy", async () => {
  let client: Optional<InspectionClient>;
  let during: Optional<Promise<unknown>>;
  const reenter = defineSystem({
    id: "game.reenter",
    run: () => {
      during = client?.call("game.add", { a: 1 });
    },
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      game,
      definePlugin({ name: "game.loop", build: (b) => void b.addSystems(Update, [reenter]) }),
    ],
  });
  client = createInspectionClient(serveInspection(app));
  await app.start();
  app.step(1 / 60);
  await expect(during).rejects.toMatchObject({ code: -32000, kind: "icicle.busy" });
  expect(await client.call("game.add", { a: 1 })).toBe(1);
});

test("a read-only connection refuses write and control methods with icicle.forbidden and answers reads", async () => {
  const method = (id: string, effect: "write" | "control") =>
    defineMethod({ ...add, id, effect, handle: () => 0 });
  const effects = definePlugin({
    name: "game",
    build(app) {
      app.add(InspectionMethodKind, add);
      app.add(InspectionMethodKind, method("game.set", "write"));
      app.add(InspectionMethodKind, method("game.pause", "control"));
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, effects] });
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  expect(await client.call("game.add", { a: 1, b: 2 })).toBe(3);
  for (const name of ["game.set", "game.pause"]) {
    await expect(client.call(name, { a: 1 })).rejects.toMatchObject({
      code: -32003,
      kind: "icicle.forbidden",
    });
  }
  expect(await createInspectionClient(serveInspection(app)).call("game.set", { a: 1 })).toBe(0);
});

/** A read method that reads a feed, and with `path` writes it to a file. */
const exporting = (calls: string[]) =>
  defineMethod({
    id: "game.export",
    summary: "Reads the records since a cursor, or writes them to path.",
    effect: "read",
    writeParams: ["path"],
    params: schema.object({
      since: schema.optional(schema.integer()),
      path: schema.optional(schema.string()),
    }),
    result: schema.object({ records: schema.array(schema.string()), cursor: schema.integer() }),
    handle({ path }) {
      calls.push(path ?? "");
      return { records: [], cursor: 0 };
    },
  });

test("a read-only connection refuses a read method's call that has one of its write params, subscribed to or not", async () => {
  const calls: string[] = [];
  const game = definePlugin({ name: "game", register: [exporting(calls)] });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  const client = createInspectionClient(serveInspection(app, { readOnly: true, notify: () => {} }));
  await client.call("game.export", {});
  await expect(client.call("game.export", { path: "a.txt" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
    hint: expect.stringContaining('"path"'),
  });
  await expect(
    client.call("rpc.subscribe", { method: "game.export", params: { path: "a.txt" } }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "method" });
  expect(calls).toEqual([""]);

  const { methods } = await client.call("rpc.discover");
  const write = (name: string) => methods.find((m) => m.name === name)?.["x-icicle-write-params"];
  expect(write("game.export")).toEqual(["path"]);
  expect(methods.find((m) => m.name === "app.info")).not.toHaveProperty("x-icicle-write-params");
});

test("a call with a write param notifies subscribers as a write does", async () => {
  const game = definePlugin({ name: "game", register: [exporting([])] });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const inbox: string[] = [];
  const client = createInspectionClient(serveInspection(app, { notify: (n) => inbox.push(n) }));
  await client.call("rpc.subscribe", { method: "log.read" });
  app.log.write("info", "game", "hello");
  await client.call("game.export", {});
  expect(inbox).toHaveLength(0);
  await client.call("game.export", { path: "a.txt" });
  expect(inbox).toHaveLength(1);
});
