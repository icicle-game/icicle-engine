import {
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  type PresentationTarget,
  SceneInstance,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  camera3d,
  type DebugShape,
  MeshRenderer,
  Renderer,
  RenderPlugins,
  type ViewOverride,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

/** Looks down -Z from 3 m: at the cube. */
const atCube: ViewOverride = {
  transform: { translation: [0, 0, 3], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective", near: 0.1, far: 100 },
};

/**
 * A canvas stand-in for Window `main`: each frame's texture is a new one, which `expire` destroys
 * as a browser does once the frame is presented.
 */
function canvasTarget(width: number, height: number) {
  let device: Optional<GPUDevice>;
  let format: GPUTextureFormat = "rgba8unorm";
  let usage = 0;
  let current: Optional<GPUTexture>;
  const canvas = { width, height } as OffscreenCanvas;
  const target: PresentationTarget = {
    canvas,
    configure(c) {
      ({ device, format } = c);
      usage = c.usage ?? 0;
    },
    unconfigure() {
      device = undefined;
    },
    getCurrentTexture() {
      current = (device as GPUDevice).createTexture({
        size: [canvas.width, canvas.height],
        format,
        usage,
      });
      return current;
    },
  };
  return { target, expire: () => current?.destroy() };
}

/** An App of the default render Plugins whose main Camera looks away from the cube, settled. */
async function start(presentationTargets?: ReadonlyMap<string, PresentationTarget>) {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      images.set(path, image);
    },
    ...(presentationTargets && { presentationTargets }),
  };
  const files = { "cube.glb": await cubeGlb() };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ImportersPlugin, Files],
    host,
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const { world, assets } = app;
  world.spawn([SceneInstance, { scene: assets.load("icicle.scene:cube.glb#scene") }]);
  // Half a turn about +Y: looks down +Z, away from the cube.
  world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3], rotation: [0, 1, 0, 0] },
  ]);
  for (let i = 0; i < 3; i++) {
    await app.assets.settled();
    app.step(1 / 60);
  }
  const client = createInspectionClient(serveInspection(app));
  const shot = async (params: { window?: string } = {}) => {
    const result = await client.call("render.screenshot", params);
    return { ...result, image: images.get(result.path) as RgbaImage };
  };
  /** Steps and waits for the pipelines the frame requested. */
  const step = async () => {
    app.step(1 / 60);
    await client.call("render.ready");
    app.step(1 / 60);
  };
  return { app, client, shot, step };
}

test("a Window added with render.add_window gets its own View Override, View, screenshot, pick and Debug Draw, the World unchanged", async () => {
  const { app, client, shot, step } = await start();
  const hash = () => worldHash(app.world).hash;
  const before = hash();
  await client.call("render.add_window", { window: "b", width: 48, height: 32 });
  await client.call("render.set_view_override", { window: "b", override: atCube });
  expect(hash()).toBe(before);
  await step();

  const info = await client.call("render.view_info", {});
  expect(info.views.map((v) => [v.id, v.window, v.size])).toEqual([
    [expect.stringMatching(/^camera-/), "main", [96, 64]],
    ["view-override:b", "b", [48, 32]],
  ]);
  expect(info.windows).toEqual([
    { id: "main", size: [96, 64], enabled: true, presented: false, grid: null },
    { id: "b", size: [48, 32], enabled: true, presented: false, grid: null },
  ]);

  let mid = hash();
  const b = await shot({ window: "b" });
  const main = await shot();
  expect([b.width, b.height, b.window, b.likelyBlank]).toEqual([48, 32, "b", false]);
  expect(b.name).toBe(`frame-${b.frame}-b`);
  expect([main.width, main.height, main.window]).toEqual([96, 64, "main"]);
  expect(main.pixelHash).not.toBe(b.pixelHash);

  const cube = await client.call("render.pick", { window: "b", x: 24, y: 16 });
  expect(app.world.get(cube?.entity as number, MeshRenderer)).toBeDefined();
  expect(await client.call("render.pick", { x: 24, y: 16 })).toBeNull();

  const line: DebugShape = {
    kind: "polyline",
    points: [
      [-2, 0, 0],
      [2, 0, 0],
    ],
    color: [0, 1, 0, 1],
  };
  await client.call("render.debug_draw", { layer: "acme", shapes: [line], windows: ["b"] });
  expect((await shot()).pixelHash).toBe(main.pixelHash);
  expect((await shot({ window: "b" })).pixelHash).not.toBe(b.pixelHash);
  expect(hash()).toBe(mid);

  await client.call("render.set_window_size", { window: "b", width: 40, height: 30 });
  expect((await shot({ window: "b" })).width).toBe(48);
  await step();
  const resized = await shot({ window: "b" });
  expect([resized.width, resized.height]).toEqual([40, 30]);

  mid = hash();
  await client.call("render.set_enabled", { window: "b", enabled: false });
  await expect(shot({ window: "b" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
    hint: 'Call render.set_enabled {"window": "b", "enabled": true}, then app.step.',
  });
  expect(hash()).toBe(mid);
  const renderer = app.world.resource(Renderer) as Renderer;
  const frames = renderer.frames;
  await step();
  expect(renderer.frames).toBe(frames + 2);
  const disabled = await client.call("render.view_info", {});
  expect(disabled.views.map((v) => v.window)).toEqual(["main"]);
  expect(disabled.windows[1]).toEqual({
    id: "b",
    size: [40, 30],
    enabled: false,
    presented: false,
    grid: null,
  });
  await expect(client.call("render.pick", { window: "b", x: 1, y: 1 })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });

  await client.call("render.set_enabled", { window: "b", enabled: true });
  await step();
  expect((await shot({ window: "b" })).likelyBlank).toBe(false);
  await app.dispose();
});

test("a Window without a View Override has no View, so its screenshot says to set one", async () => {
  const { app, client, shot, step } = await start();
  await client.call("render.add_window", { window: "b" });
  await step();
  const info = await client.call("render.view_info", {});
  expect(info.views.map((v) => v.window)).toEqual(["main"]);
  // Without a size it takes the main Window's.
  expect(info.windows[1]).toEqual({
    id: "b",
    size: [96, 64],
    enabled: true,
    presented: false,
    grid: null,
  });
  await expect(shot({ window: "b" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
    hint: expect.stringMatching(/View Override/),
  });
  await app.dispose();
});

test("render.add_window and render.remove_window keep at most 4 Windows, main among them for good", async () => {
  const { app, client } = await start();
  const add = (window: string) => client.call("render.add_window", { window });
  for (const window of ["b", "c", "d", "b"]) await add(window);
  await expect(add("e")).rejects.toMatchObject({
    kind: "icicle.bad_state",
    hint: expect.stringMatching(/render\.remove_window/),
  });
  await expect(add("Bad id")).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "window",
  });
  await expect(client.call("render.remove_window", { window: "main" })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "window",
  });
  await expect(client.call("render.remove_window", { window: "x" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "window",
  });
  await expect(client.call("render.screenshot", { window: "x" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "window",
  });

  await client.call("render.set_view_override", { window: "c", override: atCube });
  await client.call("render.set_view_mode", { window: "c", mode: "depth" });
  await client.call("render.remove_window", { window: "c" });
  await add("c");
  app.step(1 / 60);
  const info = await client.call("render.view_info", {});
  expect(info.windows.map((w) => w.id)).toEqual(["main", "b", "d", "c"]);
  // Removing a Window drops its View Override and View Mode: added again, it has neither.
  expect(info.views.map((v) => v.window)).toEqual(["main"]);
  await client.call("render.set_view_override", { window: "c", override: atCube });
  app.step(1 / 60);
  const again = await client.call("render.view_info", {});
  expect(again.views.map((v) => [v.window, v.mode])).toEqual([
    ["main", "lit"],
    ["c", "lit"],
  ]);
  await app.dispose();
});

test("a screenshot of one Window renders only it again, never another Window's presented texture", async () => {
  const canvas = canvasTarget(96, 64);
  const { app, client, shot, step } = await start(new Map([["main", canvas.target]]));
  await client.call("render.add_window", { window: "b", width: 48, height: 32 });
  await client.call("render.set_view_override", { window: "b", override: atCube });
  await step();
  expect((await client.call("render.view_info", {})).windows[0]).toMatchObject({
    id: "main",
    presented: true,
  });
  canvas.expire();

  const { device } = (app.world.resource(Renderer) as Renderer).session;
  device.pushErrorScope("validation");
  const b = await shot({ window: "b" });
  expect(await device.popErrorScope()).toBeNull();
  expect(b.likelyBlank).toBe(false);
  await app.dispose();
});

test("after the GPU device is lost every Window comes back on the new one, with its size and View Override", async () => {
  const { app, client, shot, step } = await start();
  await client.call("render.add_window", { window: "b", width: 48, height: 32 });
  await client.call("render.set_view_override", { window: "b", override: atCube });
  await step();
  const before = await shot({ window: "b" });

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  for (let i = 0; i < 200 && app.world.resource(Renderer) === lost; i++) {
    app.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  for (let i = 0; i < 200 && (app.world.resource(Renderer) as Renderer).rebuilding; i++) {
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  for (let i = 0; i < 3; i++) {
    await app.assets.settled();
    await step();
  }
  const after = await shot({ window: "b" });
  expect([after.width, after.height, after.likelyBlank]).toEqual([48, 32, false]);
  expect(after.pixelHash).toBe(before.pixelHash);
  await app.dispose();
});
