import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, mount } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

const gameA = new URL("./relay-page/game-a.ts", import.meta.url);
const gameB = new URL("./relay-page/game-b.ts", import.meta.url);

test("two Apps on one page each answer the clients connected to their appId", async () => {
  await mount(gameA, { appId: "a", inspect: true });
  await mount(gameB, { appId: "b", inspect: true });
  const a = createInspectionClient(connect("a"));
  const b = createInspectionClient(connect("b"));
  const again = createInspectionClient(connect("a"));
  expect(await Promise.all([a, b, again].map((c) => c.call("fixture.name")))).toEqual([
    "a",
    "b",
    "a",
  ]);
});

test("the App Worker's Host reports shared memory and blocking on a cross-origin isolated page", async () => {
  await mount(gameA, { appId: "host", inspect: true });
  expect(await createInspectionClient(connect("host")).call("fixture.host")).toMatchObject({
    sharedMemory: true,
    threads: true,
    canBlock: true,
    coreBudget: navigator.hardwareConcurrency,
  });
});

test("an App mounts in Play Mode unless mounted in Edit Mode", async () => {
  await mount(gameA, { appId: "edit", inspect: true, mode: "edit" });
  expect(await createInspectionClient(connect("edit")).call("app.info")).toEqual({ mode: "edit" });
  await mount(gameA, { appId: "play", inspect: true });
  expect(await createInspectionClient(connect("play")).call("app.info")).toEqual({ mode: "play" });
});

test("a mounted App presents to the page's canvas: a clear to a color reads back as that color", async () => {
  const canvas = Object.assign(document.createElement("canvas"), { width: 4, height: 4 });
  document.body.append(canvas);
  await mount(new URL("./relay-page/game-clear.ts", import.meta.url), {
    appId: "canvas",
    inspect: true,
    canvas,
  });
  const client = createInspectionClient(connect("canvas"));
  expect(await client.call("fixture.clear", { color: [1, 0.4, 0, 1] })).toEqual([255, 102, 0, 255]);
});

test("a paused App stops stepping on animation frames and app.step advances it one frame at a time", async () => {
  await mount(gameA, { appId: "paused", inspect: true });
  const client = createInspectionClient(connect("paused"));
  const { frame } = await client.call("app.pause");
  // Two animation frames on the page are at least one in the App Worker.
  await new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done)));
  expect(await client.call("app.step")).toMatchObject({ frame: frame + 1 });
  expect(await client.call("app.step")).toMatchObject({ frame: frame + 2 });
});

test("on a cross-origin isolated page a mounted App picks the Parallel Executor, and 1 and 3 Task Pool Workers step to the same World Hash", async () => {
  const swarm = new URL("./relay-page/game-swarm.ts", import.meta.url);
  const stepped = async (workers: number) => {
    const appId = `swarm-${workers}`;
    await mount(swarm, { appId, inspect: true, paused: true, workers });
    const client = createInspectionClient(connect(appId));
    const { executor } = await client.call("registry.report");
    const { worldHash } = await client.call("app.step", { frames: 30, hash: true });
    return { executor: executor.kind, worldHash };
  };
  const one = await stepped(1);
  expect(one.executor).toBe("parallel");
  expect(await stepped(3)).toEqual(one);
});

test("an App mounted without inspect has no Inspection Protocol to connect to", async () => {
  await mount(gameA, { appId: "closed" });
  expect(() => connect("closed")).toThrow(expect.objectContaining({ kind: "icicle.forbidden" }));
  expect(() => connect("nope")).toThrow(expect.objectContaining({ kind: "icicle.unknown_name" }));
});

test("a Game that fails to start rejects the mount and frees its appId", async () => {
  const broken = new URL("./relay-page/missing-game.ts", import.meta.url);
  await expect(mount(broken, { appId: "broken" })).rejects.toThrow(/failed to start/);
  await mount(gameB, { appId: "broken", inspect: true });
  expect(await createInspectionClient(connect("broken")).call("fixture.name")).toBe("b");
});

test("a client connected with notify hears of an Entity another client spawned within one frame, until it unsubscribes", async () => {
  await mount(gameA, { appId: "push", inspect: true });
  const inbox: { method: string; params: { subscription: number } }[] = [];
  const subscriber = createInspectionClient(
    connect("push", { notify: (message) => inbox.push(JSON.parse(message)) }),
  );
  const agent = createInspectionClient(connect("push"));
  const frame = () => new Promise((done) => requestAnimationFrame(done));
  const { subscription } = await subscriber.call("rpc.subscribe", {
    method: "world.changes",
    params: { components: ["icicle.SceneId"] },
  });

  await agent.call("world.spawn_entity", { components: {}, sceneId: "hero" });
  await frame();
  expect(inbox).toMatchObject([
    { method: "rpc.notify", params: { subscription, result: { structural: [{ kind: "spawn" }] } } },
  ]);

  await subscriber.call("rpc.unsubscribe", { subscription });
  await agent.call("world.spawn_entity", { components: {}, sceneId: "villain" });
  await frame();
  expect(inbox).toHaveLength(1);
  await expect(agent.call("rpc.subscribe", { method: "world.changes" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});
