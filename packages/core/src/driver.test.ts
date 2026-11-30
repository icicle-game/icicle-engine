import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { type AssetKind, AssetKindKind, AssetSourceKind, memoryAssetSource } from "./asset.ts";
import type { JsonObject } from "./component.ts";
import { ComponentKind, defineComponent, f32 } from "./component.ts";
import {
  type DriveOptions,
  DriverPlugin,
  drive,
  FramePacing,
  RedrawRequest,
  stopDriver,
} from "./driver.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { worldHash } from "./scene.ts";
import { Render, Update } from "./schedule.ts";
import { defineSystem, logger } from "./system.ts";
import { Time } from "./time.ts";
import { tomlText } from "./toml.ts";

/**
 * A started App on a real-time Driver whose animation frames the test fires by hand; `runs`
 * counts its Steps and Redraws.
 */
async function driven(options?: DriveOptions, extra = definePlugin({ name: "none", build() {} })) {
  const pending: ((now: number) => void)[] = [];
  const app = createApp({ plugins: [InspectionPlugin, DriverPlugin, extra] });
  await app.start();
  let runs = 0;
  app.onStep(() => runs++);
  drive(app, (callback) => pending.push(callback), options);
  return {
    app,
    client: createInspectionClient(serveInspection(app)),
    /** Calls back every frame request made before it, like an animation frame. */
    frame: (now: number) => {
      for (const callback of pending.splice(0)) callback(now);
    },
    requested: () => pending.length,
    runs: () => runs,
    time: () => app.world.resource(Time),
  };
}

const Mark = defineComponent("game.Mark", { x: f32 });
const marked = definePlugin({ name: "game", build: (b) => void b.add(ComponentKind, Mark) });

/** A paused App on a Driver, after one Step and the Redraw that app.pause asked for, with an Entity to write. */
async function pausedDriven(extra = marked) {
  const driver = await driven({}, extra);
  driver.frame(0);
  await driver.client.call("app.pause");
  driver.frame(16);
  const entity = driver.app.world.spawn([Mark]);
  const mark = (x: number) =>
    driver.client.call("world.mutate_components", { entity, components: { "game.Mark": { x } } });
  return { ...driver, mark };
}

test("the real-time Driver steps once per animation frame with dt from the frame timestamps", async () => {
  const { frame, time } = await driven();
  frame(1000);
  frame(1016);
  expect(time()).toMatchObject({ frame: 2, dt: expect.closeTo(0.016) });
});

test("a frame long after the last one Steps by at most a tenth of a second, and the rest of the wait is dropped", async () => {
  const { frame, time } = await driven();
  const steps = [1000, 1016, 6016, 6032].map((now) => {
    frame(now);
    return Number(time().dt.toFixed(3));
  });
  expect(steps).toEqual([0, 0.016, 0.1, 0.016]);
});

test("with dt every frame Steps by it, the first one, after a stall and while FramePacing is not ready too", async () => {
  const { app, client, frame, time } = await driven({ dt: 0.5 });
  app.world.insertResource(FramePacing, { ready: () => false });
  for (const now of [1000, 1016, 6016]) frame(now);
  expect(time()).toMatchObject({ frame: 3, dt: 0.5, elapsed: 1.5 });
  await client.call("app.pause");
  await client.call("app.resume");
  app.world.insertResource(FramePacing, { ready: () => true });
  frame(6032);
  expect(time()).toMatchObject({ frame: 4, dt: 0.5, elapsed: 2 });
});

test("after app.pause animation frames no longer step, and app.step advances exactly the frames asked", async () => {
  const { client, frame, time } = await driven();
  frame(0);
  expect(await client.call("app.pause")).toEqual({ frame: 1 });
  frame(16);
  frame(32);
  expect(time().frame).toBe(1);
  expect(await client.call("app.step")).toEqual({ frame: 2, time: expect.closeTo(1 / 60) });
  expect(time().frame).toBe(2);
  expect(await client.call("app.step", { frames: 3, dt: 0.5 })).toEqual({
    frame: 5,
    time: expect.closeTo(1 / 60 + 1.5),
  });
});

test("app.step with hash also returns the World Hash after the last Step", async () => {
  const { app, client, frame } = await driven();
  frame(0);
  await client.call("app.pause");
  const { worldHash: hash } = await client.call("app.step", { hash: true });
  expect(hash).toBe(worldHash(app.world).hash);
  expect(await client.call("app.step")).not.toHaveProperty("worldHash");
});

test("app.step on a running App fails with icicle.bad_state", async () => {
  const { client } = await driven();
  await expect(client.call("app.step")).rejects.toMatchObject({
    kind: "icicle.bad_state",
    hint: "Call app.pause first.",
  });
});

test("app.resume steps on the next animation frame with dt 0, not the time spent paused", async () => {
  const { client, frame, time } = await driven();
  frame(0);
  await client.call("app.pause");
  frame(5000);
  expect(await client.call("app.resume")).toEqual({ frame: 1 });
  frame(9000);
  expect(time()).toMatchObject({ frame: 2, dt: 0 });
});

test("app.info reports whether the Driver has paused the App, and each change reaches onPausedChange", async () => {
  const changes: boolean[] = [];
  const { client } = await driven({ onPausedChange: (paused) => changes.push(paused) });
  expect(await client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: expect.any(Number),
    time: expect.any(Number),
    paused: false,
  });
  await client.call("app.pause");
  expect(await client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: expect.any(Number),
    time: expect.any(Number),
    paused: true,
  });
  await client.call("app.resume");
  expect(changes).toEqual([true, false]);
});

test("an App no Driver drives has no paused in app.info", async () => {
  const app = createApp({ plugins: [InspectionPlugin] });
  await app.start();
  expect(await createInspectionClient(serveInspection(app)).call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
    frame: expect.any(Number),
    time: expect.any(Number),
  });
});

test("a Driver made paused steps only by app.step until app.resume", async () => {
  const { client, frame, time } = await driven({ paused: true });
  frame(0);
  expect(time().frame).toBe(0);
  expect(await client.call("app.step")).toMatchObject({ frame: 1 });
  await client.call("app.resume");
  frame(16);
  expect(time().frame).toBe(2);
});

test("a Step that throws pauses the Driver, logs the error and gives onPausedChange the reason", async () => {
  const failing = definePlugin({
    name: "failing",
    build: (app) =>
      void app.addSystems(Update, [
        defineSystem({
          id: "failing.boom",
          run: () => {
            throw new Error("boom");
          },
        }),
      ]),
  });
  const changes: [boolean, string?][] = [];
  const onPausedChange = (paused: boolean, reason?: string) =>
    changes.push(reason === undefined ? [paused] : [paused, reason]);
  const { app, client, frame } = await driven({ onPausedChange }, failing);
  frame(0);
  expect(await client.call("app.info")).toMatchObject({ paused: true });
  const { records } = app.log.read({ since: 0 });
  expect(records.at(-1)).toMatchObject({
    level: "error",
    source: "host",
    msg: "The Driver paused: a Step failed: boom",
  });
  expect(changes).toEqual([[true, "The Driver paused: a Step failed: boom"]]);
});

test("records Systems wrote in the Schedule Run whose System threw still reach the log, before the Driver's error", async () => {
  const failing = definePlugin({
    name: "failing",
    build: (app) =>
      void app.addSystems(Update, [
        defineSystem({
          id: "failing.calm",
          params: { log: logger() },
          run: ({ log }) => log.info("calm"),
        }),
        defineSystem({
          id: "failing.boom",
          params: { log: logger() },
          run: ({ log }) => {
            log.warn("about to throw");
            throw new Error("boom");
          },
        }),
        defineSystem({
          id: "failing.after",
          params: { log: logger() },
          run: ({ log }) => log.info("never"),
        }),
      ]),
  });
  const { app, frame } = await driven({}, failing);
  frame(0);
  expect(app.log.read().records.map((r) => [r.source, r.msg])).toEqual([
    ["failing.calm", "calm"],
    ["failing.boom", "about to throw"],
    ["host", "The Driver paused: a Step failed: boom"],
  ]);
});

/** A started App on a Driver whose frames the test fires, held back while `pacing.ready` is false. */
async function paced() {
  const pacing = { ready: true, asked: 0 };
  const driver = await driven();
  driver.app.world.insertResource(FramePacing, {
    ready: () => {
      pacing.asked++;
      return pacing.ready;
    },
  });
  return { ...driver, pacing };
}

test("a Driver frame while FramePacing is not ready passes without a Step, and the next Step's dt covers it", async () => {
  const { frame, time, pacing } = await paced();
  frame(1000);
  pacing.ready = false;
  frame(1016);
  frame(1033);
  expect(time().frame).toBe(1);
  pacing.ready = true;
  frame(1050);
  expect(time()).toMatchObject({ frame: 2, dt: expect.closeTo(0.05) });
  expect(pacing.asked).toBe(4);
});

test("app.step steps whatever FramePacing answers, and never asks it", async () => {
  const { client, frame, time, pacing } = await paced();
  frame(0);
  await client.call("app.pause");
  pacing.ready = false;
  pacing.asked = 0;
  expect(await client.call("app.step", { frames: 3 })).toMatchObject({ frame: 4 });
  expect(time().frame).toBe(4);
  expect(pacing.asked).toBe(0);
});

test("FramePacing is not World state: the World Hash is the same with and without it", async () => {
  const app = createApp({ plugins: [] });
  await app.start();
  app.step(1 / 60);
  const { hash } = worldHash(app.world);
  app.world.insertResource(FramePacing, { ready: () => false });
  expect(worldHash(app.world)).toEqual({ hash, uncovered: [] });
});

test("a paused Driver asks for a frame only after a method that is not a read, once however many come before it, and Redraws there without a Step", async () => {
  const { client, frame, requested, runs, time, mark } = await pausedDriven();
  expect([time().frame, runs(), requested()]).toEqual([1, 2, 0]);
  await client.call("world.hash");
  expect(requested()).toBe(0);
  await mark(1);
  await mark(2);
  expect(requested()).toBe(1);
  frame(32);
  expect([time().frame, runs(), requested()]).toEqual([1, 3, 0]);
});

test("a running App's RedrawRequest does nothing: its Steps already render", async () => {
  const { app, frame, requested, runs } = await driven();
  frame(0);
  app.world.resource(RedrawRequest)?.request();
  expect(requested()).toBe(1);
  frame(16);
  expect(runs()).toBe(2);
});

test("a Redraw frame while FramePacing is not ready asks for another frame and redraws there", async () => {
  const { app, frame, requested, runs, mark } = await pausedDriven();
  let ready = false;
  app.world.insertResource(FramePacing, { ready: () => ready });
  await mark(1);
  frame(32);
  expect([runs(), requested()]).toEqual([2, 1]);
  ready = true;
  frame(48);
  expect([runs(), requested()]).toEqual([3, 0]);
});

test("a Redraw asked for before app.resume or stopDriver never runs", async () => {
  const resumed = await pausedDriven();
  await resumed.mark(1);
  await resumed.client.call("app.resume");
  resumed.frame(32);
  // Only the Step of the resumed Driver ran.
  expect([resumed.time().frame, resumed.runs()]).toEqual([2, 3]);

  const stopped = await pausedDriven();
  await stopped.mark(1);
  stopDriver(stopped.app);
  stopped.frame(32);
  expect(stopped.runs()).toBe(2);
});

test("a Redraw that throws logs the error and leaves the Driver paused; the next request redraws again", async () => {
  let fail = false;
  const failing = definePlugin({
    name: "game",
    build: (b) =>
      void b.add(ComponentKind, Mark).addSystems(Render, [
        defineSystem({
          id: "game.boom",
          run: () => {
            if (fail) throw new Error("boom");
          },
        }),
      ]),
  });
  const { app, client, frame, runs, mark } = await pausedDriven(failing);
  fail = true;
  await mark(1);
  frame(32);
  expect(app.log.read().records.at(-1)).toMatchObject({
    level: "error",
    source: "host",
    msg: "The Driver could not redraw the paused App: boom",
  });
  expect(await client.call("app.info")).toMatchObject({ paused: true });
  fail = false;
  await mark(2);
  frame(48);
  expect(runs()).toBe(3);
});

test("asset.preview on a paused App takes effect at the Redraw it asks for, without a Step", async () => {
  const note: AssetKind<string> = {
    id: "game.note",
    extensions: [".game.note.toml"],
    decode: (bytes) => new TextDecoder().decode(bytes),
    author: (json) => new TextEncoder().encode(tomlText(json as JsonObject)),
  };
  const notes = definePlugin({
    name: "game",
    build: (b) =>
      void b
        .add(ComponentKind, Mark)
        .add(AssetKindKind, note)
        .add(AssetSourceKind, memoryAssetSource("game.files", { "n.game.note.toml": "v = 1\n" })),
  });
  const { app, client, frame, requested, time } = await pausedDriven(notes);
  const n = app.assets.load("game.note:n.game.note.toml");
  await app.assets.settled();
  await client.call("app.step");

  const { generation } = await client.call("asset.preview", {
    ref: "game.note:n.game.note.toml",
    json: { v: 2 },
  });
  await app.assets.settled();
  expect(requested()).toBe(1);
  frame(48);
  expect(app.assets.info(n)).toMatchObject({ generation, pending: false, previewed: true });
  expect(app.assets.get(n)).toBe("v = 2\n");
  expect(time().frame).toBe(2);
});
