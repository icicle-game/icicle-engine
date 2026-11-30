import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { camera2d } from "./camera.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { Renderer, stateOf } from "./renderer.ts";

const size = { width: 160, height: 64 };

/** An App whose Camera clears its main Window to grey. */
async function start() {
  const shots = new Map<string, Uint8Array>();
  const app = createApp({
    plugins: [InspectionPlugin, definePlugin({ name: "acme", requires: [RenderPlugins] })],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      async writeImage(path, image) {
        shots.set(path, image.data);
      },
    },
    configure: { "icicle.render": size },
  });
  await app.start();
  app.world.spawn(...camera2d({ clearColor: [0.5, 0.5, 0.5, 1] }));
  const client = createInspectionClient(serveInspection(app));
  const shot = async (params: { messages?: boolean; window?: string } = {}) =>
    shots.get((await client.call("render.screenshot", params)).path) as Uint8Array;
  /** The pixels of the Window's own texture, as a canvas would show it. */
  const shown = async (window = "main") => {
    const state = stateOf(app.world.resource(Renderer) as Renderer);
    const target = state.windows.get(window)?.target as GPUTexture;
    return state.session.readTexture(target);
  };
  return { app, client, shot, shown };
}

const differ = (a: Uint8Array, b: Uint8Array) => a.reduce((n, v, i) => n + (v === b[i] ? 0 : 1), 0);

test("a printed message is drawn over the Window's frame once the Text Engine has loaded, and gone once cleared", async () => {
  const { app, client, shot, shown } = await start();
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  const frame = async () => [
    (await client.call("perf.read", {})).counters["icicle.render.draws"],
    await client.call("render.graph_snapshot", {}),
  ];
  const before = await frame();
  const plain = await shot();
  await client.call("screen.print", { text: "hello", duration: null });
  const printed = await shot({ messages: true });
  expect(differ(printed, plain)).toBeGreaterThan(200);
  // The chip's first pixel, 8 px inside: grey darkened by translucent black.
  const at = (8 * size.width + 8) * 4;
  expect(plain[at]).toBeGreaterThan(100);
  expect((printed[at] as number) / (plain[at] as number)).toBeCloseTo(1 - 168 / 255, 1);

  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  expect(differ(await shown(), printed)).toBe(0);
  // What scripts assert on leaves out what depends on when the fonts have loaded.
  expect(await frame()).toEqual(before);
  // A screenshot leaves them out unless asked.
  expect(differ(await shot(), plain)).toBe(0);

  await client.call("screen.clear", {});
  app.step(1 / 60);
  expect(differ(await shown(), plain)).toBe(0);
});

test("a Window that is removed leaves no picture of its messages on the GPU", async () => {
  const { app, client, shot } = await start();
  await client.call("render.add_window", { window: "second" });
  await client.call("render.set_view_override", {
    window: "second",
    override: {
      transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
      projection: { kind: "orthographic", height: 2, near: 0.1, far: 10 },
    },
  } as never);
  await client.call("screen.print", { text: "one", window: "second", duration: null });
  app.step(1 / 60);
  const { session } = stateOf(app.world.resource(Renderer) as Renderer);
  const made = vi.spyOn(session, "createTexture");
  await shot({ messages: true, window: "second" });
  const picture = made.mock.results
    .map((r) => r.value as GPUTexture)
    .find((t) => t.label === "screen messages second") as GPUTexture;
  const destroy = vi.spyOn(picture, "destroy");
  await client.call("render.remove_window", { window: "second" });
  expect(destroy).toHaveBeenCalledOnce();
});

test("a message of one Window shows only there, and render.set_screen_layout moves each Window's", async () => {
  const { app, client, shot } = await start();
  await client.call("render.add_window", { window: "second" });
  await client.call("render.set_view_override", {
    window: "second",
    override: {
      transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
      projection: { kind: "orthographic", height: 2, near: 0.1, far: 10 },
    },
  } as never);
  app.step(1 / 60);
  const [main, second] = [await shot(), await shot({ window: "second" })];
  await client.call("screen.print", { text: "one", window: "second", duration: null });
  expect(differ(await shot({ messages: true }), main)).toBe(0);
  const there = await shot({ messages: true, window: "second" });
  expect(differ(there, second)).toBeGreaterThan(100);

  await client.call("render.set_screen_layout", { window: "second", inset: { top: 30 } });
  const moved = await shot({ messages: true, window: "second" });
  expect(
    differ(moved.subarray(0, 29 * size.width * 4), second.subarray(0, 29 * size.width * 4)),
  ).toBe(0);
  expect(differ(moved, second)).toBeGreaterThan(100);
  await client.call("render.set_screen_layout", { window: "second" });
  expect(differ(await shot({ messages: true, window: "second" }), there)).toBe(0);

  await expect(client.call("render.set_screen_layout", { window: "none" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
  });
  await expect(client.call("render.set_screen_layout", { scale: 0 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "scale",
  });
});
