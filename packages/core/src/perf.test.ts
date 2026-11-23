import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, component, f32 } from "./component.ts";
import { InspectionMethodKind, InspectionPlugin, serveInspection } from "./inspection.ts";
import { PerfCounterKind } from "./perf.ts";
import { definePlugin, type Host } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { ResourceKind, resource } from "./resource.ts";
import { FixedUpdate, mainSchedules, Update } from "./schedule.ts";
import { res, resMut, system } from "./system.ts";

const Speed = component("game.Speed", 1, { value: f32 });
const spin = system("game.spin", {}, () => {});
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
    message: 'No perf counter is named "game.launch".',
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
  const Left = resource("chain.Left", 1, { value: f32 });
  const Right = resource("chain.Right", 1, { value: f32 });
  const Tail = resource("chain.Tail", 1, { value: f32 });
  const spend = (duration: number) => () => {
    ms += duration;
  };
  const a = system("chain.a", { left: resMut(Left) }, spend(3));
  const b = system("chain.b", { right: resMut(Right) }, spend(6));
  const c = system("chain.c", { left: res(Left), tail: resMut(Tail) }, spend(4));
  const d = system("chain.d", { right: res(Right), tail: res(Tail) }, spend(2));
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
  const fixed = system("game.fixed", {}, () => {
    ms += 2;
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
