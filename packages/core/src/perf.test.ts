import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, component, f32 } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { PerfCounterKind } from "./perf.ts";
import { definePlugin, type Host } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { mainSchedules, Update } from "./schedule.ts";
import { system } from "./system.ts";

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

async function connect(host?: Host) {
  const app = createApp({ plugins: [InspectionPlugin, game], ...(host && { host }) });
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
  const { app, client } = await connect(host);
  app.step(1 / 60);
  const { timings } = await client.call("perf.read", {});
  expect(Object.keys(timings.schedules ?? {})).toEqual(mainSchedules);
  expect(timings.schedules?.[Update]).toBe(3);
  expect(timings.systems).toEqual({
    "icicle.applyAssetLoads": 1,
    "icicle.spawnSceneInstances": 1,
    "game.spin": 1,
  });
});
