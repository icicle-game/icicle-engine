import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, f32 } from "./component.ts";
import { InspectionMethodKind, InspectionPlugin, serveInspection } from "./inspection.ts";
import { PerfCounterKind, StepNumber } from "./perf.ts";
import { definePlugin, type Host } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { saveScene } from "./scene.ts";
import { FixedUpdate, mainSchedules, Update } from "./schedule.ts";
import { defineSystem, res, resMut } from "./system.ts";

const Speed = defineComponent("game.Speed", { value: f32 });
const spin = defineSystem({ id: "game.spin", run: () => {} });
let launches = 0;

const game = definePlugin({
  name: "game",
  build(app) {
    app.add(ComponentKind, Speed).addSystems(Update, [spin]);
    app.add(PerfCounterKind, { id: "game.launches", read: () => launches });
  },
});

async function connect(host?: Host, profile = true) {
  const app = createApp({ plugins: [InspectionPlugin, game], ...(host && { host }), profile });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("perf.read gives the frame and every registered counter, or only the named ones", async () => {
  const { app, client } = await connect();
  app.world.spawn([Speed]);
  app.world.spawn([Speed]);
  app.step(1 / 60);
  launches = 7;
  expect(await client.call("perf.read", {})).toEqual({
    frame: 1,
    counters: { "icicle.entities": 2, "game.launches": 7 },
    timings: {},
  });
  expect(await client.call("perf.profile")).toEqual({ spans: [], schedules: [] });
  expect(await client.call("perf.read", { names: ["game.launches"] })).toMatchObject({
    counters: { "game.launches": 7 },
  });
  await expect(client.call("perf.read", { names: ["game.launch"] })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    message: 'There is no perf counter "game.launch".',
    path: "names[0]",
    candidates: ["game.launches"],
  });
});

test("timings are the last Step's milliseconds per Schedule and System by the Host's clock", async () => {
  let ms = 0;
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 1,
    now: () => ms++,
  };
  const { app, client } = await connect(host, false);
  app.step(1 / 60);
  const { timings } = await client.call("perf.read", {});
  expect(Object.keys(timings.schedules ?? {})).toEqual(mainSchedules);
  expect(timings.schedules?.[Update]).toBe(3);
  expect(timings.systems).toEqual({
    "icicle.applyAssetLoads": 1,
    "icicle.spawnSceneInstances": 1,
    "game.spin": 1,
  });
  expect(await client.call("perf.profile")).toEqual({ spans: [], schedules: [] });
});

test("the Single-Thread Executor measures disjoint spans and the longest chain of conflicting Systems", async () => {
  let ms = 0;
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 1,
    now: () => ms,
  };
  const Left = defineResource("chain.Left", { value: f32 });
  const Right = defineResource("chain.Right", { value: f32 });
  const Tail = defineResource("chain.Tail", { value: f32 });
  const spend = (duration: number) => () => {
    ms += duration;
  };
  const a = defineSystem({ id: "chain.a", params: { left: resMut(Left) }, run: spend(3) });
  const b = defineSystem({ id: "chain.b", params: { right: resMut(Right) }, run: spend(6) });
  const c = defineSystem({
    id: "chain.c",
    params: { left: res(Left), tail: resMut(Tail) },
    run: spend(4),
  });
  const d = defineSystem({
    id: "chain.d",
    params: { right: res(Right), tail: res(Tail) },
    run: spend(2),
  });
  const chain = definePlugin({
    name: "chain",
    build(app) {
      app
        .add(ResourceKind, Left)
        .add(ResourceKind, Right)
        .add(ResourceKind, Tail)
        .addSystems(Update, [a])
        .addSystems(Update, [c], { after: [a.id] })
        .addSystems(Update, [b], { after: [c.id] })
        .addSystems(Update, [d], { after: [b.id] });
    },
  });
  const app = createApp({ plugins: [chain], host, executor: "single" });
  app.world.insertResource(Left);
  app.world.insertResource(Right);
  app.world.insertResource(Tail);
  await app.start();
  app.step(1 / 60);
  expect(app.profile.spans.filter((s) => s.schedule === Update)).toEqual([
    {
      schedule: Update,
      iteration: 0,
      system: a.id,
      position: 0,
      thread: "app",
      startMs: 0,
      endMs: 3,
    },
    {
      schedule: Update,
      iteration: 0,
      system: c.id,
      position: 1,
      thread: "app",
      startMs: 3,
      endMs: 7,
    },
    {
      schedule: Update,
      iteration: 0,
      system: b.id,
      position: 2,
      thread: "app",
      startMs: 7,
      endMs: 13,
    },
    {
      schedule: Update,
      iteration: 0,
      system: d.id,
      position: 3,
      thread: "app",
      startMs: 13,
      endMs: 15,
    },
  ]);
  expect(app.profile.schedules.find((s) => s.schedule === Update)).toEqual({
    schedule: Update,
    wallMs: 15,
    workMs: 15,
    concurrency: 1,
    criticalPathMs: 9,
    criticalPath: [a.id, c.id, d.id],
  });
});

test("perf.profile reports iterations of a Schedule and leaves the World Hash intact", async () => {
  let ms = 0;
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 1,
    now: () => ms,
  };
  const fixed = defineSystem({
    id: "game.fixed",
    run: () => {
      ms += 2;
    },
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "game",
        build: (app) => void app.addSystems(FixedUpdate, [fixed]),
      }),
    ],
    host,
  });
  await app.start();
  app.step(2 / 60);
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  const before = await client.call("world.hash");
  const profile = await client.call("perf.profile");
  expect(profile.spans.filter((s) => s.schedule === FixedUpdate)).toEqual([
    {
      schedule: FixedUpdate,
      iteration: 0,
      system: fixed.id,
      position: 0,
      thread: "app",
      startMs: 0,
      endMs: 2,
    },
    {
      schedule: FixedUpdate,
      iteration: 1,
      system: fixed.id,
      position: 0,
      thread: "app",
      startMs: 2,
      endMs: 4,
    },
  ]);
  expect(profile.schedules.find((s) => s.schedule === FixedUpdate)).toEqual({
    schedule: FixedUpdate,
    wallMs: 4,
    workMs: 4,
    concurrency: 1,
    criticalPathMs: 4,
    criticalPath: [fixed.id, fixed.id],
  });
  expect(await client.call("perf.read")).toMatchObject({
    timings: { concurrency: { [FixedUpdate]: 1 }, criticalPath: { [FixedUpdate]: 4 } },
  });
  const method = app.registry.entries(InspectionMethodKind).find((e) => e.id === "perf.profile");
  expect(method?.value.result.check(profile, "")).toBeUndefined();
  expect(
    method?.value.result.check({ ...profile, spans: [{ thread: "worker" }] }, ""),
  ).toBeDefined();
  expect(await client.call("world.hash")).toEqual(before);
  app.step(0);
  expect((await client.call("perf.profile")).spans).toEqual(
    expect.not.arrayContaining([expect.objectContaining({ schedule: FixedUpdate })]),
  );
});

const clock = (): Host => {
  let ms = 0;
  return { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, now: () => ms++ };
};

async function profiled(options: { mode?: "edit"; host?: Host; profile?: boolean } = {}) {
  const app = createApp({ plugins: [InspectionPlugin, game], host: clock(), ...options });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test.each(["play", "edit"] as const)(
  "perf.profiles numbers every Step of a %s App from 0 and gives the Step after the last as the cursor",
  async (mode) => {
    const { app, client } = await profiled(mode === "edit" ? { mode } : {});
    for (let i = 0; i < 5; i++) app.step(1 / 60);
    const { cursor, profiles } = await client.call("perf.profiles", {});
    expect(cursor).toBe(5);
    expect(profiles.map((p) => p.step)).toEqual([0, 1, 2, 3, 4]);
    expect(profiles.map((p) => p.frame)).toEqual(
      mode === "edit" ? [0, 0, 0, 0, 0] : [0, 1, 2, 3, 4],
    );
    expect(profiles[4]?.schedules).toEqual((await client.call("perf.profile")).schedules);
    expect(profiles[4]?.wallMs).toBeGreaterThan(0);
    expect(profiles[4]?.startMs).toBeGreaterThan(profiles[3]?.startMs ?? Infinity);
  },
);

test("perf.profiles keeps the last 300 Steps and reads them a limited number at a time", async () => {
  const { app, client } = await profiled();
  for (let i = 0; i < 305; i++) app.step(1 / 60);
  const all = await client.call("perf.profiles", { since: 0 });
  expect(all.profiles).toHaveLength(300);
  expect(all.profiles[0]?.step).toBe(5);
  expect(all.cursor).toBe(305);
  const some = await client.call("perf.profiles", { since: 10, limit: 3 });
  expect(some.profiles.map((p) => p.step)).toEqual([10, 11, 12]);
  expect(some.cursor).toBe(13);
  const rest = await client.call("perf.profiles", { since: some.cursor });
  expect(rest.profiles[0]?.step).toBe(13);
  expect(rest.cursor).toBe(305);
  // A cursor of an App that ran longer, such as before a rebuild.
  expect((await client.call("perf.profiles", { since: 1000 })).profiles).toHaveLength(300);

  await expect(client.call("perf.profiles", { limit: 0 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "limit",
  });
});

test("perf.profiles gives spans only when asked, as perf.profile gave them", async () => {
  const { app, client } = await profiled();
  app.step(1 / 60);
  const { spans } = await client.call("perf.profile");
  expect(spans.length).toBeGreaterThan(0);
  expect((await client.call("perf.profiles", {})).profiles[0]).not.toHaveProperty("spans");
  expect((await client.call("perf.profiles", { spans: true })).profiles[0]?.spans).toEqual(spans);
});

test.each([
  [
    "no Host clock",
    { host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 } },
  ],
  ["profiling off", { profile: false }],
] as const)(
  "with %s perf.profiles keeps nothing but its cursor still moves",
  async (_, options) => {
    const { app, client } = await profiled(options);
    app.step(1 / 60);
    app.step(1 / 60);
    expect(await client.call("perf.profiles", {})).toEqual({ cursor: 2, profiles: [] });
  },
);

test("a Step that throws keeps no Step Profile, and the next Step takes the number after it", async () => {
  let fail = false;
  const faulty = defineSystem({
    id: "game.faulty",
    run: () => {
      if (fail) throw new Error("boom");
    },
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({ name: "game", build: (app) => void app.addSystems(Update, [faulty]) }),
    ],
    host: clock(),
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  app.step(1 / 60);
  fail = true;
  expect(() => app.step(1 / 60)).toThrow("boom");
  fail = false;
  app.step(1 / 60);
  expect(await client.call("perf.profiles", {})).toMatchObject({
    cursor: 3,
    profiles: [{ step: 0 }, { step: 2 }],
  });
});

test("a perf.profiles subscriber hears of exactly one new Step Profile after each Step", async () => {
  const { app } = await profiled();
  app.step(1 / 60);
  const inbox: { params: { result: { profiles: { step: number }[] } } }[] = [];
  const client = createInspectionClient(
    serveInspection(app, { notify: (message) => inbox.push(JSON.parse(message)) }),
  );
  const { result } = await client.call("rpc.subscribe", { method: "perf.profiles" });
  expect(result).toMatchObject({ cursor: 1, profiles: [{ step: 0 }] });
  app.step(1 / 60);
  app.step(1 / 60);
  expect(inbox.map((n) => n.params.result.profiles.map((p) => p.step))).toEqual([[1], [2]]);
});

test("the Step number stays out of the World Hash and saved Scenes", async () => {
  const { app, client } = await profiled();
  app.step(1 / 60);
  const before = await client.call("world.hash");
  const scene = saveScene(app.world);
  const number = app.world.resource(StepNumber);
  expect(number).toEqual({ value: 0 });
  if (number) number.value = 41;
  expect(await client.call("world.hash")).toEqual(before);
  expect(saveScene(app.world)).toEqual(scene);
  expect(scene.uncovered).not.toContain(StepNumber.id);
});
