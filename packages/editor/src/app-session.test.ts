import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonObject,
  type Nullable,
  type Optional,
  type Send,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, onTestFinished, test } from "vitest";
import { type AppSession, type Call, createAppSession } from "./app-session.ts";
import { NO_SELECTION } from "./selection/selection.ts";

/** An endpoint of a started Edit App holding an Entity for each of `sceneIds`. */
async function appWith(...sceneIds: string[]): Promise<Send> {
  const app: App = createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" });
  onTestFinished(() => app.dispose());
  await app.start();
  const send = serveInspection(app);
  await createInspectionClient(send).call("world.apply", {
    ops: sceneIds.map((sceneId) => ({ op: "spawn" as const, sceneId, components: {} })),
  });
  return send;
}

/** A session of the appId `main`, which `swap` gives to another App, and every message it sent. */
async function session(...sceneIds: string[]) {
  let toApp = await appWith(...sceneIds);
  let clock = 0;
  const answers: Record<string, (params: JsonObject) => unknown> = {};
  /** Awaited before each answer, as of a slow Host. */
  let slow: Optional<Promise<void>>;
  const sent: { method: string; params: JsonObject }[] = [];
  const heard: string[] = [];
  const app: AppSession = createAppSession({
    id: "main",
    connect: () => async (message, signal) => {
      const { id, method, params = {} } = JSON.parse(message);
      sent.push({ method, params });
      const answer = answers[method];
      const given = answer
        ? JSON.stringify({ jsonrpc: "2.0", id, result: answer(params) })
        : await toApp(message, signal);
      await slow;
      return given;
    },
    selection: { current: NO_SELECTION, set() {} },
    now: () => clock,
    changed: () => void heard.push("changed"),
  });
  app.onReplaced(() => void heard.push("replaced"));
  return {
    app,
    answers,
    heard,
    of: (method: string) => sent.filter((m) => m.method === method).map((m) => m.params),
    async swap(...ids: string[]) {
      toApp = await appWith(...ids);
    },
    wait(ms: number) {
      clock += ms;
    },
    slow(until: Promise<void>) {
      slow = until;
    },
  };
}

test("a pull that finds another App under the appId tells so once, before what the new one holds", async () => {
  const s = await session("a");
  await s.app.cache.pull();
  expect(s.heard).toEqual(["changed"]);
  await s.swap("b", "c");
  await s.app.cache.pull();
  expect(s.heard).toEqual(["changed", "replaced", "changed"]);
  await s.app.cache.pull();
  expect(s.heard).toHaveLength(3);
});

test("the Entity index of a replaced App is gone, and the next one reads the new World", async () => {
  const s = await session("a");
  await s.app.cache.pull();
  expect((await s.app.index()).selectable).toEqual(["a"]);
  expect(s.app.lastIndex?.selectable).toEqual(["a"]);
  await s.swap("b", "c");
  await s.app.cache.pull();
  expect(s.app.lastIndex).toBeUndefined();
  expect((await s.app.index()).selectable).toEqual(["b", "c"]);
});

test("what holds as long as the App runs is read once, again once it is replaced, and after a failure", async () => {
  const s = await session();
  await s.app.cache.pull();
  const read = s.app.once("registry.schema");
  expect(s.app.once("registry.schema")).toBe(read);
  await read;
  await s.swap();
  await s.app.cache.pull();
  expect(s.app.once("registry.schema")).not.toBe(read);
  await s.app.once("registry.schema");
  expect(s.of("registry.schema")).toHaveLength(2);

  await expect(s.app.once("render.device_info")).rejects.toThrow();
  s.answers["render.device_info"] = () => ({ tier: "T1" });
  expect(await s.app.once("render.device_info")).toEqual({ tier: "T1" });
});

test("render-side state is sent as it changes, and all of it again to an App that took the appId", async () => {
  const s = await session();
  await s.app.cache.pull();
  const send = (grid: Nullable<{ plane: "xz" }>) => {
    s.app.sync("grid", "render.set_grid", { window: "main", grid });
    s.app.sync("camera", "render.set_view_override", { window: "main", override: null });
  };
  s.app.assume("camera", { window: "main", override: null });
  expect([s.app.synced("camera"), s.app.synced("grid")]).toEqual([true, false]);
  send(null);
  send(null);
  expect(s.of("render.set_grid")).toEqual([{ window: "main", grid: null }]);
  expect(s.of("render.set_view_override")).toEqual([]);
  send({ plane: "xz" });
  expect(s.of("render.set_grid")).toHaveLength(2);

  await s.swap();
  await s.app.cache.pull();
  expect(s.app.synced("grid")).toBe(false);
  send({ plane: "xz" });
  expect(s.of("render.set_grid")).toHaveLength(3);
  expect(s.of("render.set_view_override")).toHaveLength(1);
});

test("calls of render.view_info with the same params share a quarter second's answer; a new upscaling or App asks again", async () => {
  const s = await session();
  await s.app.cache.pull();
  s.answers["render.view_info"] = (params) => ({ of: params });
  s.answers["render.set_upscaling"] = () => ({});
  const read = (params: JsonObject) => s.app.call("render.view_info", params);
  expect(await Promise.all([read({}), read({})])).toEqual([{ of: {} }, { of: {} }]);
  expect(await s.app.call("render.view_info")).toEqual({ of: {} });
  expect(await read({ window: "a" })).toEqual({ of: { window: "a" } });
  expect(s.of("render.view_info")).toEqual([{}, { window: "a" }]);
  s.wait(250);
  await read({});
  expect(s.of("render.view_info")).toHaveLength(3);
  await s.app.call("render.set_upscaling", { window: "main", enabled: true });
  await read({});
  expect(s.of("render.view_info")).toHaveLength(4);
  await s.swap();
  await s.app.cache.pull();
  await read({});
  expect(s.of("render.view_info")).toHaveLength(5);
});

test("forgetting an App tells so at once and leaves nothing of it, not even from a pull under way; the next one is new", async () => {
  const s = await session("a");
  await s.app.cache.pull();
  await s.app.index();
  const slow = Promise.withResolvers<void>();
  s.slow(slow.promise);
  const pull = s.app.cache.pull();
  s.app.forget();
  expect(s.heard).toEqual(["changed", "replaced"]);
  const { cache } = s.app;
  expect([cache.instance, cache.hierarchy, cache.log, s.app.lastIndex]).toEqual([
    undefined,
    [],
    [],
    undefined,
  ]);
  slow.resolve();
  await pull;
  expect(cache.instance).toBeUndefined();

  await s.swap("b");
  await cache.pull();
  expect(s.heard).toEqual(["changed", "replaced", "changed"]);
  expect((await s.app.index()).selectable).toEqual(["b"]);
});

test("the Entities as they are now include what was written while a pull was under way", async () => {
  const s = await session("a");
  await s.app.cache.pull();
  await s.app.index();
  const slow = Promise.withResolvers<void>();
  s.slow(slow.promise);
  const pull = s.app.cache.pull();
  s.slow(Promise.resolve());
  await s.app.call("world.apply", { ops: [{ op: "spawn", sceneId: "b", components: {} }] });
  const now = s.app.current();
  slow.resolve();
  expect((await now).selectable).toEqual(["a", "b"]);
  await pull;
});

test("a forgotten App's Undo Groups go with it, though not a replaced one's, whose World may be carried over", async () => {
  const s = await session("a");
  await s.app.cache.pull();
  const applied = await s.app.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "b", components: {} }],
  });
  await s.app.undo.group(
    () => "Create",
    (group) => group.record(applied),
  );
  await s.swap("a", "b");
  await s.app.cache.pull();
  expect(s.app.undo.depth).toBe(1);
  s.app.forget();
  expect(s.app.undo.depth).toBe(0);
});

test("writes outside the World go on the Undo of the session that keeps the files", async () => {
  const { app: main } = await session();
  const game = createAppSession({
    id: "play",
    connect: () => async () => undefined,
    selection: { current: NO_SELECTION, set() {} },
    now: () => 0,
    files: main.undo,
  });
  const action = { undo: async () => {}, redo: async () => {} };
  await game.undo.group(
    () => "Change Roughness",
    (group) => group.record(action),
  );
  expect([game.undo.depth, main.undo.depth]).toEqual([0, 1]);
});

test("a call takes a Selection id wherever a method takes an Entity, and nothing else is changed", async () => {
  const s = await session();
  for (const method of [
    "world.apply",
    "render.set_view_mode",
    "render.set_highlight",
    "asset.write",
  ])
    s.answers[method] = () => null;
  await s.app.call("world.apply", {
    ops: [
      { op: "reparent", entity: "#3", parent: "#4", before: "#5" },
      { op: "reparent", entity: "cube", parent: null, before: "#tag" },
      { op: "insert", entity: "#6", components: { "game.Tint": { color: "#123456" } } },
    ],
  });
  expect(s.of("world.apply")).toEqual([
    {
      ops: [
        { op: "reparent", entity: 3, parent: 4, before: 5 },
        { op: "reparent", entity: "cube", parent: null, before: "#tag" },
        { op: "insert", entity: 6, components: { "game.Tint": { color: "#123456" } } },
      ],
    },
  ]);
  await s.app.call("render.set_view_mode", { camera: "#7", mode: "lit" });
  expect(s.of("render.set_view_mode")).toEqual([{ camera: 7, mode: "lit" }]);
  s.app.sync("outline", "render.set_highlight", { entities: ["#8", "cube", 9] });
  expect(s.of("render.set_highlight")).toEqual([{ entities: [8, "cube", 9] }]);
  await s.app.call("asset.write", { path: "#1", json: { entity: "#2" } });
  expect(s.of("asset.write")).toEqual([{ path: "#1", json: { entity: "#2" } }]);
});

test("a call names a method the protocol has, with its params, and answers its result", () => {
  // Compiled only.
  (call: Call) => {
    // @ts-expect-error No such method.
    void call("asset.lst", {});
    // @ts-expect-error A param of the wrong type.
    void call("asset.info", { ref: 1 });
    // @ts-expect-error A param the method does not take.
    void call("asset.info", { ref: "", path: "" });
    // @ts-expect-error Params left out of a method that needs some.
    void call("asset.info");
    void call("app.info");
    // @ts-expect-error A result the method does not answer.
    const listed: Promise<{ files: string[] }> = call("asset.list", {});
    return listed;
  };
});
