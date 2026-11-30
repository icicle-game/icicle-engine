import { afterEach, expect, test, vi } from "vitest";
import { type AppMode, createApp } from "./app.ts";
import { addressedDriver, drive } from "./driver.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type Host } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { worldHash } from "./scene.ts";
import { Update } from "./schedule.ts";
import { ScreenMessages, type ScreenPrinter } from "./screen.ts";
import { defineSystem, resMut, screen } from "./system.ts";
import { Time } from "./time.ts";

afterEach(() => {
  vi.useRealTimers();
});

/** An App whose System prints with `print` each Step. */
async function screenApp(
  print: (screen: ScreenPrinter, frame: number) => void = () => {},
  options: { readonly mode?: AppMode; readonly host?: Host } = {},
) {
  const show = defineSystem({
    id: "game.show",
    params: { screen: screen(), time: resMut(Time) },
    run: ({ screen, time }) => print(screen, time.frame),
  });
  const app = createApp({
    plugins: [
      InspectionPlugin,
      addressedDriver,
      definePlugin({ name: "game", build: (b) => void b.addSystems(Update, [show]) }),
    ],
    ...options,
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const texts = async () => (await client.call("screen.read", {})).messages.map((m) => m.text);
  return { app, client, texts };
}

/** A Host whose clock and timers are the fake ones. */
const clockHost = (): Host => ({
  sharedMemory: false,
  threads: false,
  canBlock: true,
  coreBudget: 1,
  now: () => Date.now(),
});

test("a System prints a message that stays 2 seconds of Steps by default, or its duration", async () => {
  const { app, texts } = await screenApp((screen, frame) => {
    if (frame > 0) return;
    screen.print("default");
    screen.print("short", { duration: 0.5 });
    screen.print("stays", { duration: null });
  });
  app.step(0.25);
  expect(await texts()).toEqual(["stays", "short", "default"]);
  app.step(0.25);
  app.step(0.25);
  expect(await texts()).toEqual(["stays", "default"]);
  for (let i = 0; i < 5; i++) app.step(0.25);
  expect(await texts()).toEqual(["stays", "default"]);
  app.step(0.25);
  expect(await texts()).toEqual(["stays"]);
});

test("a message of duration 0 shows until the next Step", async () => {
  const { app, texts } = await screenApp((screen, frame) => {
    if (frame === 0) screen.print("now", { duration: 0 });
  });
  app.step(0);
  expect(await texts()).toEqual(["now"]);
  app.redraw();
  expect(await texts()).toEqual(["now"]);
  app.step(0);
  expect(await texts()).toEqual([]);
});

test("a key replaces its message in place; keyed messages come first, in the order first printed, then the others, newest first", async () => {
  const { client, texts } = await screenApp();
  for (const params of [
    { text: "one" },
    { text: "fps 60", key: "fps" },
    { text: "two" },
    { text: "pos 0", key: "pos" },
    { text: "fps 59", key: "fps", color: [1, 0.5, 0] as [number, number, number] },
  ]) {
    await client.call("screen.print", params);
  }
  expect(await texts()).toEqual(["fps 59", "pos 0", "two", "one"]);
  const { messages } = await client.call("screen.read", {});
  expect(messages[0]).toEqual({ key: "fps", text: "fps 59", color: [1, 0.5, 0], remaining: 2 });
  expect(messages[2]).toEqual({ text: "two", color: [1, 1, 1], remaining: 2 });
});

test("screen.clear removes the message of a key, and without one every message", async () => {
  const { app, client, texts } = await screenApp((screen, frame) => {
    if (frame === 0) screen.print("a", { key: "a" });
    if (frame === 1) screen.clear("a");
  });
  app.step(0.1);
  await client.call("screen.print", { text: "b", key: "b", duration: null, window: "main" });
  expect((await client.call("screen.read", {})).messages[1]).toMatchObject({
    window: "main",
    remaining: null,
  });
  app.step(0.1);
  expect(await texts()).toEqual(["b"]);
  await client.call("screen.print", { text: "c" });
  expect(await client.call("screen.clear", { key: "none" })).toEqual({ cleared: 0 });
  expect(await client.call("screen.clear", {})).toEqual({ cleared: 2 });
  expect(await texts()).toEqual([]);
});

test("past 32 messages the oldest without a key goes, and text past 1000 characters is cut", async () => {
  const { client, texts } = await screenApp();
  await client.call("screen.print", { text: "kept", key: "kept" });
  for (let i = 0; i < 40; i++) await client.call("screen.print", { text: `line ${i}` });
  const shown = await texts();
  expect(shown).toHaveLength(32);
  expect([shown[0], shown[1], shown.at(-1)]).toEqual(["kept", "line 39", "line 9"]);
  for (let i = 0; i < 40; i++) await client.call("screen.print", { text: "k", key: `key ${i}` });
  expect((await client.call("screen.read", {})).messages.map((m) => m.key)).toEqual(
    Array.from({ length: 32 }, (_, i) => `key ${i + 8}`),
  );
  await client.call("screen.clear", {});
  await client.call("screen.print", { text: "x".repeat(5000) });
  expect((await texts())[0]).toBe(`${"x".repeat(999)}…`);
});

test("a read-only connection reads the messages but neither prints nor clears", async () => {
  const { app } = await screenApp();
  app.world.resource(ScreenMessages)?.print("seen");
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  expect((await client.call("screen.read", {})).messages).toHaveLength(1);
  await expect(client.call("screen.print", { text: "no" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
  await expect(client.call("screen.clear", {})).rejects.toMatchObject({ kind: "icicle.forbidden" });
});

test.each([
  [{ text: "x", duration: -1 }, "duration"],
  [{ text: "x", color: [1, 1] }, "color"],
  [{ text: "x", color: [2, 0, 0] }, "color"],
])("screen.print refuses %j", async (params, path) => {
  const { client } = await screenApp();
  await expect(client.call("screen.print", params as never)).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path,
  });
});

test("messages are no state: the World Hash is the same with and without them", async () => {
  const [a, b] = [await screenApp(), await screenApp((screen, n) => screen.print(`frame ${n}`))];
  for (const { app } of [a, b]) for (let i = 0; i < 3; i++) app.step(1 / 60);
  expect(worldHash(b.app.world).hash).toBe(worldHash(a.app.world).hash);
});

test("on an App nothing drives, real time does not age messages", async () => {
  vi.useFakeTimers();
  const { client, texts } = await screenApp(undefined, { host: clockHost() });
  await client.call("screen.print", { text: "kept" });
  vi.advanceTimersByTime(60_000);
  expect(await texts()).toEqual(["kept"]);
});

test("a paused App's messages age in real time, and the last frame is redrawn once when one goes", async () => {
  vi.useFakeTimers();
  let printed = false;
  const { app, client, texts } = await screenApp(
    (screen) => {
      if (!printed) screen.print("gone");
      printed = true;
    },
    { host: clockHost() },
  );
  const frames: ((now: number) => void)[] = [];
  let steps = 0;
  app.onStep(() => void steps++);
  drive(app, (callback) => void frames.push(callback));
  const frame = () => {
    for (const run of frames.splice(0)) run(Date.now());
  };
  frame();
  await client.call("app.pause", {});
  frame();
  frame();
  const before = steps;
  vi.advanceTimersByTime(1500);
  frame();
  expect(await texts()).toEqual(["gone"]);
  expect(steps).toBe(before);
  vi.advanceTimersByTime(600);
  frame();
  expect(await texts()).toEqual([]);
  expect(steps).toBe(before + 1);
  vi.advanceTimersByTime(60_000);
  frame();
  expect(steps).toBe(before + 1);
});

test("in Edit Mode, whose Steps take no time, messages age in real time", async () => {
  vi.useFakeTimers();
  const { app, client, texts } = await screenApp(undefined, { mode: "edit", host: clockHost() });
  const frames: ((now: number) => void)[] = [];
  drive(app, (callback) => void frames.push(callback));
  await client.call("screen.print", { text: "hello", duration: 1 });
  vi.advanceTimersByTime(900);
  for (const run of frames.splice(0)) run(Date.now());
  expect(await texts()).toEqual(["hello"]);
  vi.advanceTimersByTime(200);
  for (const run of frames.splice(0)) run(Date.now());
  expect(await texts()).toEqual([]);
});

test("a message printed before a Driver came ages in real time once a paused App shows it", async () => {
  vi.useFakeTimers();
  const { app, client, texts } = await screenApp(undefined, { host: clockHost() });
  await client.call("screen.print", { text: "gone" });
  const frames: ((now: number) => void)[] = [];
  let steps = 0;
  app.onStep(() => void steps++);
  drive(app, (callback) => void frames.push(callback));
  const frame = () => {
    for (const run of frames.splice(0)) run(Date.now());
  };
  frame();
  await client.call("app.pause", {});
  frame();
  frame();
  // As the Renderer reads what it draws.
  expect(await texts()).toEqual(["gone"]);
  const before = steps;
  vi.advanceTimersByTime(2100);
  frame();
  expect(steps).toBe(before + 1);
  expect(await texts()).toEqual([]);
});

test("a disposed App leaves no timer", async () => {
  vi.useFakeTimers();
  const { app, client } = await screenApp(undefined, { mode: "edit", host: clockHost() });
  drive(app, () => {});
  await client.call("screen.print", { text: "hello" });
  await app.dispose();
  expect(vi.getTimerCount()).toBe(0);
});
