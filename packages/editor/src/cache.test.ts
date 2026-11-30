import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type Send,
  serveInspection,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { createProtocolCache } from "./cache.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(): Promise<App> {
  const app = createApp({ plugins: [InspectionPlugin] });
  apps.push(app);
  await app.start();
  return app;
}

/** An endpoint that reaches whichever App holds it at each message, as an App Host's does. */
function endpoint(first: App): { send: Send; swap(app: App): void } {
  let current = serveInspection(first);
  return {
    send: (message, signal) => current(message, signal),
    swap(app) {
      current = serveInspection(app);
    },
  };
}

test("the protocol cache holds an App's Hierarchy order, and each pull follows the App's Change Feed", async () => {
  const main = await started();
  const agent = createInspectionClient(serveInspection(main));
  await agent.call("world.apply", { ops: [{ op: "spawn", components: {}, sceneId: "a" }] });
  let changes = 0;
  const cache = createProtocolCache(createInspectionClient(serveInspection(main)), () => changes++);

  await cache.pull();
  expect(cache.instance).toBe(main.instance);
  expect(cache.hierarchy).toEqual((await agent.call("world.hierarchy")).order);
  expect(changes).toBe(1);

  await cache.pull();
  expect(changes).toBe(1);

  await agent.call("world.apply", { ops: [{ op: "spawn", components: {}, sceneId: "b" }] });
  await cache.pull();
  expect(changes).toBe(2);
  expect(cache.hierarchy).toEqual((await agent.call("world.hierarchy")).order);
  expect(cache.hierarchy).toHaveLength(2);
});

test("a rename or a move to another parent counts as a change of structure, as a spawn does", async () => {
  const main = await started();
  const agent = createInspectionClient(serveInspection(main));
  const spawn = (sceneId: string) => ({ op: "spawn" as const, components: {}, sceneId });
  await agent.call("world.apply", { ops: [spawn("a"), spawn("b"), spawn("c")] });
  await agent.call("world.apply", { ops: [{ op: "reparent", entity: "c", parent: "a" }] });
  const cache = createProtocolCache(createInspectionClient(serveInspection(main)));
  await cache.pull();
  const before = cache.structure;

  await agent.call("world.apply", {
    ops: [{ op: "insert", entity: "a", components: { "icicle.SceneId": "z" } }],
  });
  await cache.pull();
  expect(cache.structure).toBe(before + 1);
  await agent.call("world.apply", { ops: [{ op: "reparent", entity: "c", parent: "b" }] });
  await cache.pull();
  expect(cache.structure).toBe(before + 2);
  expect(cache.hierarchy).toEqual((await agent.call("world.hierarchy")).order);
});

test("the protocol cache reads the World again when another App takes the appId", async () => {
  const first = await started();
  const { send, swap } = endpoint(first);
  const cache = createProtocolCache(createInspectionClient(send));
  await cache.pull();

  const next = await started();
  await createInspectionClient(serveInspection(next)).call("world.apply", {
    ops: [{ op: "spawn", components: {} }],
  });
  swap(next);
  await cache.pull();
  expect(cache.instance).toBe(next.instance);
  expect(cache.hierarchy).toHaveLength(1);
});

test("a pull while another is under way joins it", async () => {
  const main = await started();
  const sent: string[] = [];
  const inner = serveInspection(main);
  const cache = createProtocolCache(
    createInspectionClient((message, signal) => {
      sent.push(JSON.parse(message).method);
      return inner(message, signal);
    }),
  );
  await Promise.all([cache.pull(), cache.pull()]);
  expect(sent.filter((m) => m === "world.hierarchy")).toHaveLength(1);
});

test("the protocol cache holds the App's log, appends each pull's new records, and starts over for another App", async () => {
  const first = await started();
  first.log.write("info", "game", "one");
  const { send, swap } = endpoint(first);
  let changes = 0;
  const cache = createProtocolCache(createInspectionClient(send), () => changes++);

  await cache.pull();
  expect(cache.log.map((r) => r.msg)).toEqual(["one"]);
  expect(cache.logStart).toBe(0);

  first.log.write("warn", "game", "two");
  await cache.pull();
  expect(cache.log.map((r) => [r.level, r.msg])).toEqual([
    ["info", "one"],
    ["warn", "two"],
  ]);
  expect(changes).toBe(2);
  await cache.pull();
  expect(changes).toBe(2);

  const next = await started();
  next.log.write("error", "game", "fresh");
  swap(next);
  await cache.pull();
  expect(cache.log.map((r) => r.msg)).toEqual(["fresh"]);
  expect(cache.logStart).toBe(0);
});
