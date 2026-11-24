import {
  createApp,
  createInspectionClient,
  definePlugin,
  drive,
  Extract,
  FramePacing,
  type Host,
  InspectionPlugin,
  ResourceKind,
  res,
  SceneId,
  serveInspection,
  system,
  Time,
  worldHash,
} from "@icicle-engine/core";
import type { RenderFeature } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { InstancePool } from "../pools/instance-pool.ts";
import { Camera, camera3d } from "./camera.ts";
import { MeshExtract, type MeshExtractTarget } from "./mesh-renderer.ts";
import { Renderer, RenderFeatureKind, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { SpritePool } from "./sprites.ts";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

@fragment fn fs() -> @location(0) vec4f {
  return vec4f(1.0);
}
`;

/** The color Extract last handed the render side, from the number of the Step it ends. */
let tint = [0, 0, 0, 0];
const pipelines = new WeakMap<GPUDevice, GPURenderPipeline>();
const constant: GPUBlendComponent = { srcFactor: "constant", dstFactor: "zero" };

/** Fills the left half of the View target with the tint of the frame it is set up in. */
const fill: RenderFeature = {
  id: "acme.fill",
  setup(graph, view) {
    const color = [...tint];
    graph.rasterPass("fill", { color: [view.target] }, (pass, { device }) => {
      let pipeline = pipelines.get(device);
      if (!pipeline) {
        const module = device.createShaderModule({ code: shader });
        const blend = { color: constant, alpha: constant };
        pipeline = device.createRenderPipeline({
          layout: "auto",
          vertex: { module },
          fragment: { module, targets: [{ format: "rgba8unorm", blend }] },
        });
        pipelines.set(device, pipeline);
      }
      pass.setPipeline(pipeline);
      pass.setBlendConstant(color);
      pass.setScissorRect(0, 0, view.width / 2, view.height);
      pass.draw(3);
    });
  },
};

/** The Pick ID each View writes everywhere into its `icicle.sceneId`, by View id; 0 when unset. */
const ids = new Map<string, number>();

const sceneIds: RenderFeature = {
  id: "acme.ids",
  publishes: ["icicle.sceneId"],
  setup(graph, view) {
    const clear = [ids.get(view.id) ?? 0, 0, 0, 0];
    const texture = graph.createTexture("sceneId", { format: "r32uint", clear });
    graph.rasterPass("ids", { color: [texture] }, () => {});
    graph.publish("icicle.sceneId", texture);
  },
};

const extractTint = system("acme.tint", { time: res(Time) }, ({ time }) => {
  tint = [(time.frame + 1) / 10, 0.5, 0, 1];
});

/** Where Pick IDs point, without the Plugins that fill these pools. */
const Pools = definePlugin({
  name: "icicle.test_pools",
  build: (app) => void app.add(ResourceKind, MeshExtract).add(ResourceKind, SpritePool),
});

const Game = definePlugin({
  name: "acme",
  requires: [RenderPlugin, Pools],
  build(app) {
    app
      .add(RenderFeatureKind, fill)
      .add(RenderFeatureKind, sceneIds)
      .add(RenderPathKind, { id: "acme.path", features: ["acme.fill", "acme.ids"] })
      .addSystems(Extract, [extractTint]);
  },
});

interface Image {
  readonly width: number;
  readonly height: number;
  readonly data: Uint8Array;
}

async function start(clock?: Host["now"]) {
  ids.clear();
  const written = new Map<string, Image>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      written.set(path, image);
    },
    ...(clock && { now: clock }),
  };
  const app = createApp({
    plugins: [InspectionPlugin, Game],
    host,
    configure: { "icicle.render": { width: 4, height: 2 } },
  });
  await app.start();
  return { app, written, client: createInspectionClient(serveInspection(app)) };
}

test("a paused App's screenshot re-renders the last completed Step: twice the same pixels, World unchanged", async () => {
  const { app, written, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  app.step(1 / 60);
  const frame = app.world.resource(Time).frame;
  const hash = worldHash(app.world).hash;

  const first = await client.call("render.screenshot", { name: "first", path: "out/first.png" });
  const second = await client.call("render.screenshot", { name: "second", path: "out/second.png" });

  const lit = [Math.round((frame / 10) * 255), 128, 0, 255];
  expect(first).toEqual({
    name: "first",
    frame,
    view: "window",
    window: "main",
    path: "out/first.png",
    width: 4,
    height: 2,
    pixelHash: expect.stringMatching(/^[0-9a-f]{8}$/),
    likelyBlank: false,
    meanColor: lit.map((c) => Math.round(c / 2)),
  });
  expect(second).toMatchObject({ frame, pixelHash: first.pixelHash });
  const pixels = [...(written.get("out/first.png")?.data ?? [])];
  expect(pixels.slice(0, 8)).toEqual([...lit, ...lit]);
  expect(pixels.slice(8, 16)).toEqual([0, 0, 0, 0, 0, 0, 0, 0]);
  expect(written.get("out/second.png")?.data).toEqual(written.get("out/first.png")?.data);
  expect(app.world.resource(Time).frame).toBe(frame);
  expect(worldHash(app.world).hash).toBe(hash);
  await app.dispose();
});

test("render.screenshot of a View writes only its viewport, named after the View by default", async () => {
  const { app, written, client } = await start();
  const camera = app.world.spawn(...camera3d({ path: "acme.path", viewport: [0.25, 0, 0.5, 1] }));
  app.step(1 / 60);
  const frame = app.world.resource(Time).frame;
  const view = `camera-${camera}`;

  const shot = await client.call("render.screenshot", { view });

  const name = `frame-${frame}-${view}`;
  expect(shot).toMatchObject({
    name,
    view,
    path: `.icicle/out/${name}.png`,
    width: 2,
    height: 2,
    likelyBlank: false,
  });
  // The window's left half is lit, so the viewport from x = 1 shows one lit column, one dark.
  const lit = [Math.round((frame / 10) * 255), 128, 0, 255];
  const dark = [0, 0, 0, 0];
  expect([...(written.get(shot.path)?.data ?? [])]).toEqual([...lit, ...dark, ...lit, ...dark]);
  await expect(client.call("render.screenshot", { view: "camera-99" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "view",
    candidates: [view],
  });
  await app.dispose();
});

test("a Camera renders to an image the size of the window, and render.screenshot of its View reads that image", async () => {
  const { app, written, client } = await start();
  const onImage = app.world.spawn(...camera3d({ path: "acme.path", target: "image", image: 7 }));
  app.step(1 / 60);
  const frame = app.world.resource(Time).frame;
  const view = `camera-${onImage}`;
  const { views } = await client.call("render.view_info", {});
  expect(views.map((v) => [v.id, v.target, v.viewport])).toEqual([[view, "image", [0, 0, 4, 2]]]);

  const image = await client.call("render.screenshot", { view });
  const window = await client.call("render.screenshot", {});

  expect(image).toMatchObject({ view, width: 4, height: 2 });
  // The View fills the left half of the image; no View renders to the window.
  const lit = [Math.round((frame / 10) * 255), 128, 0, 255];
  const dark = [0, 0, 0, 0];
  const row = [...lit, ...lit, ...dark, ...dark];
  expect([...(written.get(image.path)?.data ?? [])]).toEqual([...row, ...row]);
  expect(window).toMatchObject({ view: "window", likelyBlank: true, meanColor: dark });
  await app.dispose();
});

test("a Camera renders to an image of its width and height, which render.view_info reports; new sizes remake the image", async () => {
  const { app, client } = await start();
  const image = { path: "acme.path", target: "image", image: 7 } as const;
  const onImage = app.world.spawn(...camera3d({ ...image, width: 6, height: 4 }));
  const sized = async () =>
    (await client.call("render.view_info", {})).views.map((v) => [v.size, v.viewport]);
  const shot = () => client.call("render.screenshot", { view: `camera-${onImage}` });
  app.step(1 / 60);
  expect(await sized()).toEqual([
    [
      [6, 4],
      [0, 0, 6, 4],
    ],
  ]);
  expect(await shot()).toMatchObject({ width: 6, height: 4 });

  app.world.insert(onImage, Camera, { ...image, width: 3, height: 5 });
  app.step(1 / 60);
  expect(await sized()).toEqual([
    [
      [3, 5],
      [0, 0, 3, 5],
    ],
  ]);
  expect(await shot()).toMatchObject({ width: 3, height: 5 });

  // Zero takes the window's size, and follows it.
  app.world.insert(onImage, Camera, image);
  await client.call("render.set_window_size", { width: 5, height: 3 });
  app.step(1 / 60);
  expect(await sized()).toEqual([
    [
      [5, 3],
      [0, 0, 5, 3],
    ],
  ]);
  expect(await shot()).toMatchObject({ width: 5, height: 3 });
  await app.dispose();
});

test("a Step fails naming the Cameras when two give one image different sizes, or one gives a size past the device's largest texture", async () => {
  const { app } = await start();
  const { world } = app;
  const max = world.resource(Renderer)?.session.device.limits.maxTextureDimension2D as number;
  const image = { path: "acme.path", target: "image", image: 7 } as const;
  const a = world.spawn(...camera3d({ ...image, width: 6, height: 4 }));
  const b = world.spawn(...camera3d({ ...image, width: 6, height: 2 }));
  expect(() => app.step(1 / 60)).toThrow(
    `Cameras ${a} and ${b} give image 7 different sizes: 6×4 and 6×2.`,
  );
  world.despawn(b);
  world.insert(a, Camera, { ...image, width: max + 1, height: 4 });
  expect(() => app.step(1 / 60)).toThrow(
    `Camera ${a} gives image 7 a size of ${max + 1}×4, past the device's largest texture of ${max}.`,
  );
  await app.dispose();
});

test("render.pick reads the Pick ID under a pixel of the topmost View there: Instance Pool slot, or Sprite Pool slot with the high bit", async () => {
  const { app, client } = await start();
  const { world } = app;
  const left = world.spawn(...camera3d({ path: "acme.path", viewport: [0, 0, 0.5, 1] }));
  const right = world.spawn(
    ...camera3d({ path: "acme.path", viewport: [0.5, 0, 0.5, 1], order: 1 }),
  );
  const crate = world.spawn([SceneId, "crate"]);
  const hero = world.spawn([SceneId, "hero"]);
  const instances = new InstancePool();
  instances.allocate(world.spawn(), 1);
  instances.allocate(crate, 1);
  world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  world.insertResource(SpritePool, {
    entityOf: (slot) => (slot === 0 ? hero : undefined),
  } as SpritePool);
  ids.set(`camera-${left}`, 2);
  ids.set(`camera-${right}`, 0x80000001);
  app.step(1 / 60);

  expect(await client.call("render.pick", { x: 1, y: 0 })).toEqual({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick", { x: 3, y: 1 })).toEqual({
    entity: hero,
    sceneId: "hero",
  });
  ids.set(`camera-${right}`, 0);
  expect(await client.call("render.pick", { x: 3, y: 1 })).toBeNull();
  await expect(client.call("render.pick", { x: 4, y: 0 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
  });
  await app.dispose();
});

test("render.pick with a View picks only in that View, at a pixel of its target", async () => {
  const { app, client } = await start();
  const { world } = app;
  const below = world.spawn(...camera3d({ path: "acme.path" }));
  const above = world.spawn(...camera3d({ path: "acme.path", order: 1 }));
  const onImage = world.spawn(
    ...camera3d({ path: "acme.path", target: "image", image: 7, viewport: [0, 0, 0.5, 1] }),
  );
  const crate = world.spawn([SceneId, "crate"]);
  const hero = world.spawn([SceneId, "hero"]);
  const instances = new InstancePool();
  instances.allocate(crate, 1);
  world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  world.insertResource(SpritePool, {
    entityOf: (slot) => (slot === 0 ? hero : undefined),
  } as SpritePool);
  ids.set(`camera-${below}`, 1);
  ids.set(`camera-${above}`, 0x80000001);
  ids.set(`camera-${onImage}`, 1);
  app.step(1 / 60);

  const pick = (x: number, view?: string) =>
    client.call("render.pick", { x, y: 1, ...(view && { view }) });
  expect(await pick(1)).toEqual({ entity: hero, sceneId: "hero" });
  expect(await pick(1, `camera-${below}`)).toEqual({ entity: crate, sceneId: "crate" });
  expect(await pick(1, `camera-${onImage}`)).toEqual({ entity: crate, sceneId: "crate" });
  // Past the image View's viewport, though inside its image.
  expect(await pick(3, `camera-${onImage}`)).toBeNull();
  await expect(pick(0, "camera-99")).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "view",
  });
  await app.dispose();
});

test("after the World changes between Steps, screenshots and picks say the frame is behind it until the next Step", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  app.step(1 / 60);
  const frame = app.world.resource(Time).frame;
  const behind = {
    stale: true,
    hint: `World changed since frame ${frame}; call app.step to render it.`,
  };
  const fresh = await client.call("render.screenshot", {});
  expect(fresh).not.toHaveProperty("stale");
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();

  await client.call("world.spawn_entity", { sceneId: "probe", components: {} });
  expect(await client.call("render.screenshot", {})).toMatchObject({
    frame,
    pixelHash: fresh.pixelHash,
    ...behind,
  });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toEqual({ entity: null, ...behind });

  app.step(1 / 60);
  expect(await client.call("render.screenshot", {})).not.toHaveProperty("stale");
  app.world.spawn();
  expect(await client.call("render.screenshot", {})).toMatchObject({ stale: true });
  await app.dispose();
});

test("a paused App a Driver drives says its next frame renders the changed World, and is no longer stale after that Redraw", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  const frame = app.world.resource(Time).frame;
  const frames: ((now: number) => void)[] = [];
  drive(app, (callback) => frames.push(callback), { paused: true });

  await client.call("world.spawn_entity", { sceneId: "probe", components: {} });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toEqual({
    entity: null,
    stale: true,
    hint: `World changed since frame ${frame}; the Driver renders it at the next frame.`,
  });

  for (const callback of frames.splice(0)) callback(0);
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  expect(app.world.resource(Time).frame).toBe(frame);
  await app.dispose();
});

test("render.graph_snapshot is the last Step's Graph Snapshot, which screenshots and picks leave as it was", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  expect(await client.call("render.ready")).toEqual({});
  const snapshot = await client.call("render.graph_snapshot");
  await client.call("render.screenshot", {});
  await client.call("render.pick", { x: 0, y: 0 });
  expect(await client.call("render.graph_snapshot")).toEqual(snapshot);
  await expect(`${JSON.stringify(snapshot, null, 2)}\n`).toMatchFileSnapshot(
    "./__snapshots__/render-graph-snapshot.json",
  );
  await app.dispose();
});

test("render.set_path changes which features a Render Path runs from the next frame, leaving the World as it was", async () => {
  const { app, client } = await start();
  const camera = app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  const hash = worldHash(app.world).hash;
  expect(await client.call("render.get_path", { id: "acme.path" })).toEqual({
    id: "acme.path",
    features: ["acme.fill", "acme.ids"],
  });
  const path = { id: "acme.path", features: ["acme.ids"], options: { exposure: 2 } };
  expect(await client.call("render.set_path", path)).toEqual(path);
  expect(await client.call("render.get_path", { id: "acme.path" })).toEqual(path);
  await expect(
    client.call("render.set_path", { id: "acme.path", features: ["acme.fil"] }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", candidates: ["acme.fill"] });
  await expect(client.call("render.get_path", { id: "acme.paht" })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    candidates: ["acme.path"],
  });
  expect(worldHash(app.world).hash).toBe(hash);

  app.step(1 / 60);
  const { views } = await client.call("render.graph_snapshot");
  expect(views).toEqual([{ id: `camera-${camera}`, path: "acme.path", features: ["acme.ids"] }]);
  await app.dispose();
});

test("render.set_window_size resizes the window from the next frame: viewports, projections and screenshots follow, the World as it was", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  const hash = worldHash(app.world).hash;

  expect(await client.call("render.set_window_size", { width: 3, height: 3 })).toEqual({});
  expect(worldHash(app.world).hash).toBe(hash);
  expect(await client.call("render.screenshot", {})).toMatchObject({ width: 4, height: 2 });

  app.step(1 / 60);
  const [view] = (await client.call("render.view_info", {})).views;
  expect(view?.viewport).toEqual([0, 0, 3, 3]);
  // Default perspective, fovY π/4, now on a square viewport.
  expect(view?.projection[0]).toBeCloseTo(2.4142136, 5);
  expect(view?.projection[5]).toBeCloseTo(2.4142136, 5);
  expect(await client.call("render.screenshot", {})).toMatchObject({ width: 3, height: 3 });
  await app.dispose();
});

test("render.set_enabled false stops rendering: Steps submit no GPU work, icicle.render.frames stays, screenshots and picks say why; true renders again from the next Step", async () => {
  const { app, written, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  const frames = async () =>
    (await client.call("perf.read", { names: ["icicle.render.frames"] })).counters[
      "icicle.render.frames"
    ];
  app.step(1 / 60);
  app.step(1 / 60);
  expect(await frames()).toBe(2);
  const queue = app.world.resource(Renderer)?.session.device.queue as GPUQueue;
  const submit = vi.spyOn(queue, "submit");

  expect(await client.call("render.set_enabled", { enabled: false })).toEqual({});
  app.step(1 / 60);
  app.step(1 / 60);

  expect(submit).not.toHaveBeenCalled();
  expect(await frames()).toBe(2);
  const disabled = { kind: "icicle.bad_state", message: "Rendering is disabled." };
  await expect(client.call("render.screenshot", {})).rejects.toMatchObject(disabled);
  await expect(client.call("render.pick", { x: 0, y: 0 })).rejects.toMatchObject(disabled);
  expect(submit).not.toHaveBeenCalled();

  expect(await client.call("render.set_enabled", { enabled: true })).toEqual({});
  app.step(1 / 60);
  expect(await frames()).toBe(3);
  const frame = app.world.resource(Time).frame;
  const shot = await client.call("render.screenshot", { path: "out/again.png" });
  expect(shot).toMatchObject({ frame, likelyBlank: false });
  const lit = [Math.round((frame / 10) * 255), 128, 0, 255];
  expect([...(written.get("out/again.png")?.data ?? [])].slice(0, 4)).toEqual(lit);
  await app.dispose();
});

test("render.frame_stats counts the frames Steps completed and times them on the GPU; screenshots and picks add none; the World is unchanged", async () => {
  let ms = 0;
  const { app, client } = await start(() => ms);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  for (let i = 0; i < 3; i++) app.step(1 / 60);
  const hash = worldHash(app.world).hash;
  ms = 500;
  await vi.waitFor(async () =>
    expect(await client.call("render.frame_stats")).toMatchObject({
      sampleMs: 500,
      completedFps: 6,
      inFlight: 0,
      gpuSamples: 3,
    }),
  );
  const stats = await client.call("render.frame_stats");
  expect(stats.gpuFrameMs).toBeGreaterThanOrEqual(0);
  expect(stats.gpuUnavailable).toBeUndefined();

  await client.call("render.screenshot", {});
  await client.call("render.pick", { x: 0, y: 0 });
  await app.world.resource(Renderer)?.session.device.queue.onSubmittedWorkDone();
  await new Promise((r) => setTimeout(r, 10));
  expect(await client.call("render.frame_stats")).toEqual(stats);
  expect(worldHash(app.world).hash).toBe(hash);
  await app.dispose();
});

test("FramePacing holds the real-time Driver back while two frames are in flight, counting each ask, and never while rendering is disabled", async () => {
  let ms = 0;
  const { app, client } = await start(() => ms);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  const pacing = app.world.resource(FramePacing);
  expect(pacing?.ready()).toBe(true);
  app.step(1 / 60);
  app.step(1 / 60);
  expect(pacing?.ready()).toBe(false);
  ms = 500;
  await vi.waitFor(() => expect(pacing?.ready()).toBe(true));
  const { requestedFps } = await client.call("render.frame_stats");
  expect(requestedFps).toBeGreaterThanOrEqual(6);

  await client.call("render.set_enabled", { enabled: false });
  app.step(1 / 60);
  app.step(1 / 60);
  expect(pacing?.ready()).toBe(true);
  await app.dispose();
});

test("icicle.render.draws counts the draws of the last Step's frame, as its Graph Snapshot does", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  await client.call("render.pick", { x: 0, y: 0 });
  const { counters } = await client.call("perf.read", { names: ["icicle.render.draws"] });
  const { passes } = await client.call("render.graph_snapshot");
  expect(counters["icicle.render.draws"]).toBe(2);
  expect(passes.reduce((n, p) => n + p.draws, 0)).toBe(2);
  await app.dispose();
});

test("while rendering is disabled render.frame_stats answers with no frames rather than failing", async () => {
  let ms = 0;
  const { app, client } = await start(() => ms);
  await client.call("render.set_enabled", { enabled: false });
  app.step(1 / 60);
  ms = 500;
  expect(await client.call("render.frame_stats")).toEqual({
    sampleMs: 500,
    completedFps: 0,
    inFlight: 0,
    gpuSamples: 0,
    gpuUnavailable: "no_samples",
  });
  await app.dispose();
});

test("render.set_window_size rejects a zero size and one past the device's largest texture", async () => {
  const { app, client } = await start();
  const max = app.world.resource(Renderer)?.session.device.limits.maxTextureDimension2D as number;
  await expect(
    client.call("render.set_window_size", { width: 0, height: 2 }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "width" });
  await expect(
    client.call("render.set_window_size", { width: 4, height: max + 1 }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "height" });
  await app.dispose();
});
