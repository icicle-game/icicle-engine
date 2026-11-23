import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { type DriveOptions, DriverPlugin, drive } from "./driver.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { worldHash } from "./scene.ts";
import { Update } from "./schedule.ts";
import { logger, system } from "./system.ts";
import { Time } from "./time.ts";

/** A started App on a real-time Driver whose animation frames the test fires by hand. */
async function driven(options?: DriveOptions, extra = definePlugin({ name: "none", build() {} })) {
  let pending: ((now: number) => void) | undefined;
  const app = createApp({ plugins: [InspectionPlugin, DriverPlugin, extra] });
  await app.start();
  drive(
    app,
    (callback) => {
      pending = callback;
    },
    options,
  );
  return {
    app,
    client: createInspectionClient(serveInspection(app)),
    frame: (now: number) => pending?.(now),
    time: () => app.world.resource(Time),
  };
}

test("the real-time Driver steps once per animation frame with dt from the frame timestamps", async () => {
  const { frame, time } = await driven();
  frame(1000);
  frame(1016);
  expect(time()).toMatchObject({ frame: 2, dt: expect.closeTo(0.016) });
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
    paused: false,
  });
  await client.call("app.pause");
  expect(await client.call("app.info")).toEqual({
    instance: expect.any(String),
    mode: "play",
    seed: 0,
    executor: "single",
    threads: 1,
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
        system("failing.boom", {}, () => {
          throw new Error("boom");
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
        system("failing.calm", { log: logger() }, ({ log }) => log.info("calm")),
        system("failing.boom", { log: logger() }, ({ log }) => {
          log.warn("about to throw");
          throw new Error("boom");
        }),
        system("failing.after", { log: logger() }, ({ log }) => log.info("never")),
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
