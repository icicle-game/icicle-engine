import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  Time,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { DriverPlugin, drive } from "./driver.ts";

/** A started App on a real-time Driver whose animation frames the test fires by hand. */
async function driven(options?: { paused?: boolean }) {
  let pending: ((now: number) => void) | undefined;
  const app = createApp({ plugins: [InspectionPlugin, DriverPlugin] });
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

test("a Driver started paused steps only by app.step until app.resume", async () => {
  const { client, frame, time } = await driven({ paused: true });
  frame(0);
  frame(16);
  expect(time().frame).toBe(0);
  expect(await client.call("app.step")).toMatchObject({ frame: 1 });
  await client.call("app.resume");
  frame(32);
  expect(time().frame).toBe(2);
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
