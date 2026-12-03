import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, type MountOptions, mount } from "@icicle-engine/host-browser";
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

test("an App Worker whose App has not started refuses a port's calls", async () => {
  const worker = new Worker(
    new URL("../packages/host-browser/src/app-worker.ts", import.meta.url),
    { type: "module" },
  );
  const { port1, port2 } = new MessageChannel();
  const answer = new Promise((resolve) => {
    port1.onmessage = ({ data }) => resolve(data);
  });
  worker.postMessage({ kind: "open-port", readOnly: false, push: false }, [port2]);
  port1.postMessage({ seq: 1, message: "{}" });
  expect(await answer).toEqual({ seq: 1, refused: expect.stringContaining("not started") });
  worker.terminate();
});

test("the App Worker's Host reports shared memory and blocking on a cross-origin isolated page", async () => {
  await mount(gameA, { appId: "host", inspect: true });
  expect(await createInspectionClient(connect("host")).call("fixture.host")).toMatchObject({
    sharedMemory: true,
    threads: true,
    canBlock: true,
    coreBudget: Math.min(navigator.hardwareConcurrency, 10),
  });
});

test("an App mounts in Play Mode unless mounted in Edit Mode", async () => {
  await mount(gameA, { appId: "edit", inspect: true, mode: "edit" });
  expect(await createInspectionClient(connect("edit")).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "edit",
    seed: 0,
    host: "browser",
    executor: "parallel",
    threads: Math.max(1, Math.min(navigator.hardwareConcurrency, 10) - 2),
    paused: false,
    frame: 0,
    time: 0,
  });
  await mount(gameA, { appId: "play", inspect: true });
  expect(await createInspectionClient(connect("play")).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    host: "browser",
    executor: "parallel",
    threads: Math.max(1, Math.min(navigator.hardwareConcurrency, 10) - 2),
    paused: false,
    frame: expect.any(Number),
    time: expect.any(Number),
  });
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

test("a presentation target's scale is its canvas's pixels per CSS pixel, as the page shows it now", async () => {
  const canvas = Object.assign(document.createElement("canvas"), { width: 40, height: 40 });
  canvas.style.width = "20px";
  document.body.append(canvas);
  await mount(new URL("./relay-page/game-clear.ts", import.meta.url), {
    appId: "scale",
    inspect: true,
    canvas,
  });
  const client = createInspectionClient(connect("scale"));
  await expect.poll(() => client.call("fixture.scale")).toBe(2);
  canvas.style.width = "10px";
  await expect.poll(() => client.call("fixture.scale")).toBe(4);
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
    const { threads } = await client.call("app.info");
    const { worldHash } = await client.call("app.step", { frames: 30, hash: true });
    return { executor: executor.kind, threads, worldHash };
  };
  const one = await stepped(1);
  expect(one).toMatchObject({ executor: "parallel", threads: 1 });
  expect(await stepped(3)).toEqual({ ...one, threads: 3 });
});

test("on a cross-origin isolated page mount({ executor: 'single' }) still builds the App with the Single-Thread Executor", async () => {
  await mount(gameA, { appId: "single", inspect: true, executor: "single" });
  const client = createInspectionClient(connect("single"));
  expect((await client.call("registry.report")).executor.kind).toBe("single");
  expect(await client.call("app.info")).toMatchObject({ executor: "single", threads: 1 });
});

test("an App mounted with an Executor's address runs that Executor, and 30 frames step to the same World Hash as single", async () => {
  const swarm = new URL("./relay-page/game-swarm.ts", import.meta.url);
  const reversed = new URL("../packages/cli/src/test/executor-reversed.ts", import.meta.url);
  const stepped = async (appId: string, executor: NonNullable<MountOptions["executor"]>) => {
    await mount(swarm, { appId, inspect: true, paused: true, executor });
    const client = createInspectionClient(connect(appId));
    const { kind } = (await client.call("registry.report")).executor;
    const { worldHash } = await client.call("app.step", { frames: 30, hash: true });
    return { kind, worldHash };
  };
  const single = await stepped("reference", "single");
  // Relative to the page, like the Game.
  const module = reversed.pathname;
  expect(await stepped("addressed", { module, export: "Executor" })).toEqual({
    kind: "test.reversed",
    worldHash: single.worldHash,
  });
});

test("an App mounted without inspect has no Inspection Protocol to connect to", async () => {
  await mount(gameA, { appId: "closed" });
  expect(() => connect("closed")).toThrow(expect.objectContaining({ kind: "icicle.forbidden" }));
  expect(() => connect("nope")).toThrow(expect.objectContaining({ kind: "icicle.unknown_name" }));
});

test("a Game that fails to start rejects the mount and frees its appId", async () => {
  const broken = new URL("./relay-page/missing-game.ts", import.meta.url);
  await expect(mount(broken, { appId: "broken" })).rejects.toThrow(
    `The Game ${broken.href} failed to start: `,
  );
  await mount(gameB, { appId: "broken", inspect: true });
  expect(await createInspectionClient(connect("broken")).call("fixture.name")).toBe("b");
});

test("a mount whose Executor address cannot be imported fails with the address and why, not as a Game failing to start", async () => {
  const missing = new URL("/test/relay-page/no-such-executor.ts", location.href).href;
  const error = await mount(gameA, {
    appId: "unexecuted",
    executor: { module: missing, export: "Executor" },
  }).catch((e: Error) => e);
  expect((error as Error).message).toBe(badExecutor(missing));
  await mount(gameB, { appId: "unexecuted", inspect: true });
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

test("a client whose signal aborted is gone from the App Worker: its subscription is read no more", async () => {
  await mount(gameA, { appId: "gone", inspect: true });
  const ended = new AbortController();
  const subscriber = createInspectionClient(
    connect("gone", { notify: () => {}, signal: ended.signal }),
  );
  const agent = createInspectionClient(connect("gone"));
  await agent.call("app.pause");
  const reads = async () => ((await agent.call("fixture.feed")) as { cursor: number }).cursor;
  await subscriber.call("rpc.subscribe", { method: "fixture.feed", params: { since: 0 } });
  const before = await reads();
  await agent.call("app.step");
  const stepped = await reads();
  expect(stepped).toBeGreaterThan(before);

  ended.abort();
  // Its port's last message and the agent's calls come on different ports, in no set order.
  await expect
    .poll(async () => {
      const before = await reads();
      await agent.call("app.step");
      return (await reads()) - before;
    })
    .toBe(0);
  await expect(subscriber.call("app.info")).rejects.toMatchObject({
    kind: "icicle.disconnected",
  });
});

test("a client connected with no appId reaches the Host: host.apps lists the page's Apps and their status", async () => {
  await mount(gameA, { appId: "listed", inspect: true });
  const host = createInspectionClient(connect());
  const { instance } = await createInspectionClient(connect("listed")).call("app.info");
  expect(await host.call("host.apps")).toContainEqual({
    appId: "listed",
    mode: "play",
    role: "game",
    game: String(gameA),
    executor: "parallel",
    generation: 0,
    instance,
    status: "running",
  });
  await createInspectionClient(connect("listed")).call("app.pause");
  expect(await host.call("host.apps")).toContainEqual(
    expect.objectContaining({ appId: "listed", status: "paused" }),
  );
  await expect(host.call("app.info")).rejects.toMatchObject({ kind: "icicle.method_not_found" });
  await expect(host.call("host.create_app", { appId: "x", mode: "play" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});

test("clients connected with notify hear host.apps_changed when an App is mounted or disposed", async () => {
  const heard: { method: string; params: { apps: { appId: string }[] } }[] = [];
  connect(undefined, { notify: (message) => heard.push(JSON.parse(message)) });
  const app = await mount(gameA, { appId: "noticed", inspect: true });
  expect(heard.at(-1)).toMatchObject({ method: "host.apps_changed" });
  expect(heard.at(-1)?.params.apps.map((a) => a.appId)).toContain("noticed");
  app.dispose();
  expect(heard.at(-1)?.params.apps.map((a) => a.appId)).not.toContain("noticed");
});

test("host.rebuild_app swaps in a new App with the same World, the next generation and another Instance Id; clients follow it", async () => {
  await mount(gameA, { appId: "rebuilt", inspect: true, mode: "edit" });
  const client = createInspectionClient(connect("rebuilt"));
  await client.call("world.spawn_entity", { components: {}, sceneId: "kept" });
  const { hash } = await client.call("world.hash");
  const host = createInspectionClient(connect());
  const listed = async () => (await host.call("host.apps")).find((a) => a.appId === "rebuilt");
  const { instance } = await client.call("app.info");
  expect(await listed()).toMatchObject({ instance });
  const rebuilt = await host.call("host.rebuild_app", { appId: "rebuilt" });
  expect(rebuilt).toMatchObject({ appId: "rebuilt", mode: "edit", generation: 1 });
  expect(rebuilt.instance).not.toBe(instance);
  expect((await client.call("world.hash")).hash).toBe(hash);
  expect(await client.call("app.info")).toMatchObject({ mode: "edit", instance: rebuilt.instance });
  expect(await listed()).toMatchObject({ instance: rebuilt.instance });
});

test("an overtaken rebuild cannot set the current App's lastError", async () => {
  const appId = "concurrent-rebuild";
  const mounted = await mount(gameA, { appId, inspect: true, mode: "edit", executor: "single" });
  const host = createInspectionClient(connect());
  try {
    const results = await Promise.allSettled([
      host.call("host.rebuild_app", { appId }),
      host.call("host.rebuild_app", { appId }),
    ]);
    const [kept] = results.filter((r) => r.status === "fulfilled");
    expect(results.map((r) => r.status).sort()).toEqual(["fulfilled", "rejected"]);
    const current = (await host.call("host.apps")).find((app) => app.appId === appId);
    expect(current).toEqual(kept?.value);
    expect(current?.lastError).toBeUndefined();
  } finally {
    mounted.dispose();
  }
});

test("disposing an old mount does not dispose another App mounted on the same appId", async () => {
  const appId = "reused";
  const host = createInspectionClient(connect());
  const earlier = await mount(gameA, { appId, inspect: true, executor: "single" });
  await host.call("host.dispose_app", { appId });
  const current = await mount(gameB, { appId, inspect: true, executor: "single" });
  try {
    earlier.dispose();
    const client = createInspectionClient(connect(appId));
    expect(await client.call("fixture.name")).toBe("b");
  } finally {
    current.dispose();
  }
});

test("host.rebuild_app with an executor rebuilds the App on it; host.apps and app.info show the new one, and a later rebuild keeps it", async () => {
  await mount(gameA, { appId: "switched", inspect: true });
  const client = createInspectionClient(connect("switched"));
  const host = createInspectionClient(connect());
  const listed = async () =>
    (await host.call("host.apps")).find((a) => a.appId === "switched")?.executor;
  expect(await listed()).toBe("parallel");
  expect(
    await host.call("host.rebuild_app", { appId: "switched", executor: "single" }),
  ).toMatchObject({ executor: "single", generation: 1 });
  expect(await listed()).toBe("single");
  expect(await client.call("app.info")).toMatchObject({ executor: "single" });
  await host.call("host.rebuild_app", { appId: "switched" });
  expect(await client.call("app.info")).toMatchObject({ executor: "single" });
  expect(await listed()).toBe("single");
});

test("when host.rebuild_app cannot build on the executor it was given, the old App keeps running and lastError says why", async () => {
  await mount(gameA, { appId: "kept", inspect: true, executor: "single" });
  const client = createInspectionClient(connect("kept"));
  const host = createInspectionClient(connect());
  const { instance } = await client.call("app.info");
  const executor = { module: "/test/relay-page/no-such-executor.ts", export: "Executor" };
  await expect(host.call("host.rebuild_app", { appId: "kept", executor })).rejects.toMatchObject({
    kind: "icicle.method_failed",
  });
  expect((await host.call("host.apps")).find((a) => a.appId === "kept")).toMatchObject({
    generation: 0,
    instance,
    executor: "single",
    status: "running",
    lastError: badExecutor(new URL(executor.module, location.href).href),
  });
  expect(await client.call("app.info")).toMatchObject({ executor: "single" });
  // A rebuild without an executor keeps the one the App runs, not the one that failed.
  expect(await host.call("host.rebuild_app", { appId: "kept" })).toMatchObject({
    generation: 1,
    executor: "single",
  });
});

test("host.dispose_app drops an App; its clients then fail with icicle.unknown_name", async () => {
  await mount(gameA, { appId: "dropped", inspect: true });
  const client = createInspectionClient(connect("dropped"));
  expect(
    await createInspectionClient(connect()).call("host.dispose_app", { appId: "dropped" }),
  ).toBe(null);
  await expect(client.call("app.info")).rejects.toMatchObject({ kind: "icicle.unknown_name" });
});

test("when a module the Game imports throws, mount fails with the error's message and the file and line it was thrown at", async () => {
  const game = new URL("./relay-page/game-throws.ts", import.meta.url);
  await expect(mount(game, { appId: "throws" })).rejects.toThrow(
    /the thrower module failed.*thrower\.ts[^:\s]*:\d+:\d+/,
  );
});

test("when an error nothing catches stops the App Worker while the App starts, mount fails with its message and file", async () => {
  const game = new URL("./relay-page/game-uncaught.ts", import.meta.url);
  await expect(mount(game, { appId: "uncaught" })).rejects.toThrow(
    /thrown outside the start.*game-uncaught\.ts[^:\s]*:\d+:\d+/,
  );
});

function badExecutor(module: string): string {
  return `executor/bad-address Cannot import the Executor "${module}#Executor": Failed to fetch dynamically imported module: ${module}. Export an ExecutorFactory, a function (ctx) => Executor, from the module under that name.`;
}
