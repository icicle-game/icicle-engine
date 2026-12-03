import {
  createApp,
  createInspectionClient,
  definePlugin,
  defineSystem,
  drive,
  Extract,
  FramePacing,
  type Host,
  type InspectionClient,
  InspectionPlugin,
  type Optional,
  type PresentationTarget,
  res,
  SceneId,
  StepNumber,
  serveInspection,
  Time,
  worldHash,
} from "@icicle-engine/core";
import type { RenderFeature } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { InstancePool } from "../pools/instance-pool.ts";
import { Camera, camera3d } from "./camera.ts";
import { MeshExtract, type MeshExtractTarget } from "./mesh-renderer.ts";
import { defineRenderFeature, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { Renderer, renderingRenderer } from "./renderer.ts";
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
const pipelines = new WeakMap<GPUDevice, Map<GPUTextureFormat, GPURenderPipeline>>();
const constant: GPUBlendComponent = { srcFactor: "constant", dstFactor: "zero" };

/** Fills the left half of the View target with the tint of the frame it is set up in. */
const fill: RenderFeature = {
  id: "acme.fill",
  setup(graph, view) {
    const color = [...tint];
    graph.rasterPass("fill", { color: [view.target] }, (pass, { device, texture }) => {
      const { format } = texture(view.target);
      let byFormat = pipelines.get(device);
      if (!byFormat) {
        byFormat = new Map();
        pipelines.set(device, byFormat);
      }
      let pipeline = byFormat.get(format);
      if (!pipeline) {
        const module = device.createShaderModule({ code: shader });
        const blend = { color: constant, alpha: constant };
        pipeline = device.createRenderPipeline({
          layout: "auto",
          vertex: { module },
          fragment: { module, targets: [{ format, blend }] },
        });
        byFormat.set(format, pipeline);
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

const extractTint = defineSystem({
  id: "acme.tint",
  on: Extract,
  params: { time: res(Time) },
  run({ time }) {
    tint = [(time.frame + 1) / 10, 0.5, 0, 1];
  },
});

/** Where Pick IDs point, without the Plugins that fill these pools. */
const Pools = definePlugin({
  name: "icicle.test_pools",
  register: [MeshExtract, SpritePool],
});

const Game = definePlugin({
  name: "acme",
  requires: [RenderPlugin, Pools],
  register: [
    defineRenderFeature(fill),
    defineRenderFeature(sceneIds),
    RenderPathKind.define({ id: "acme.path", features: ["acme.fill", "acme.ids"] }),
    extractTint,
  ],
});

interface Image {
  readonly width: number;
  readonly height: number;
  readonly data: Uint8Array;
}

async function start(clock?: Host["now"], gpu: GPU = navigator.gpu, more: Partial<Host> = {}) {
  ids.clear();
  const written = new Map<string, Image>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu,
    async writeImage(path, image) {
      written.set(path, image);
    },
    ...(clock && { now: clock }),
    ...more,
  };
  const app = createApp({
    plugins: [InspectionPlugin, Game],
    host,
    configure: { "icicle.render": { width: 4, height: 2 } },
  });
  await app.start();
  return { app, written, client: createInspectionClient(serveInspection(app)) };
}

test("a read-only connection screenshots into the engine's own folder and nowhere else", async () => {
  const { app, written } = await start();
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  app.world.spawn(...camera3d({ path: "acme.path" }));
  app.step(1 / 60);
  await client.call("render.screenshot", { name: "probe/a..b" });
  await expect(client.call("render.screenshot", { path: "out/a.png" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
  for (const name of ["..", "../../assets/albedo", "a/../../b", "..\\..\\albedo"]) {
    await expect(client.call("render.screenshot", { name })).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "name",
    });
  }
  expect([...written.keys()]).toEqual([".icicle/out/probe/a..b.png"]);
  await app.dispose();
});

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
  // Two Steps make the tint 0.2, which no GPU can round two ways (0.1 × 255 = 25.5).
  app.step(1 / 60);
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
  // Two Steps make the tint 0.2, which no GPU can round two ways (0.1 × 255 = 25.5).
  app.step(1 / 60);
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

/** A target that renders into a new texture of its canvas's size each frame, as a canvas does. */
const unsized = (): PresentationTarget => {
  const canvas = { width: 0, height: 0 } as OffscreenCanvas;
  let device: Optional<GPUDevice>;
  return {
    canvas,
    configure: (configuration) => {
      device = configuration.device;
    },
    unconfigure() {},
    getCurrentTexture: () =>
      (device as GPUDevice).createTexture({
        size: [canvas.width, canvas.height],
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
      }),
  };
};

test("a pick a Step renders another frame under is of that frame, though a canvas gives each its own texture", async () => {
  const presentationTargets = new Map([["main", unsized()]]);
  const { app, client } = await start(undefined, navigator.gpu, { presentationTargets });
  const camera = app.world.spawn(...camera3d({ path: "acme.path" }));
  const instances = new InstancePool();
  instances.allocate(camera, 1);
  app.world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  ids.set(`camera-${camera}`, 1);
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);
  const { pipelines } = (app.world.resource(Renderer) as Renderer).session;
  const compiling = () =>
    pipelines.entries().some(([key, p]) => key.startsWith("icicle.pick") && p.status === "pending");
  let resume = () => {};
  const ready = vi.spyOn(pipelines, "ready").mockImplementationOnce(async () => {
    await new Promise<void>((resolve) => {
      resume = resolve;
    });
    await pipelines.ready();
  });
  const picked = client.call("render.pick", { x: 1, y: 1 });
  await vi.waitFor(() => expect(ready).toHaveBeenCalled());
  expect(compiling()).toBe(true);
  app.step(1 / 60);
  resume();
  expect(await picked).toEqual({ entity: camera });
  await app.dispose();
});

test("a screenshot or a pick whose pixels cannot be read leaves no more on the GPU than one that reads them", async () => {
  const { app, client } = await start();
  ids.set(`camera-${app.world.spawn(...camera3d({ path: "acme.path" }))}`, 1);
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);
  const { session } = app.world.resource(Renderer) as Renderer;
  for (const capture of [
    () => client.call("render.screenshot", {}),
    () => client.call("render.pick", { x: 1, y: 1 }),
    () => client.call("render.pick_rect", { x: 0, y: 0, width: 4, height: 2 }),
  ]) {
    await capture();
    const kept = session.stats();
    await capture();
    expect(session.stats()).toEqual(kept);
    const read = vi.spyOn(session, "readTexture").mockRejectedValue(new Error("no pixels"));
    await expect(capture()).rejects.toThrow("no pixels");
    read.mockRestore();
    expect(session.stats()).toEqual(kept);
  }
  await app.dispose();
});

test.each([
  ["render.screenshot", {}],
  ["render.pick", { x: 1, y: 1 }],
  ["render.pick_rect", { x: 0, y: 0, width: 4, height: 2 }],
] as const)(
  "%s fails with icicle.bad_state when the GPU device is lost before its pixels are read",
  async (method, params) => {
    const { app, client } = await start();
    app.world.spawn(...camera3d({ path: "acme.path" }));
    app.step(1 / 60);
    await client.call("render.ready");
    app.step(1 / 60);
    // Compiles what the capture itself draws with, so the one that fails is reading.
    await client.call(method, params);
    const { session } = app.world.resource(Renderer) as Renderer;
    const read = session.readTexture;
    session.readTexture = (...args) => {
      const pixels = read(...args);
      session.device.destroy();
      return pixels;
    };
    await expect(client.call(method, params)).rejects.toMatchObject({
      kind: "icicle.bad_state",
      message: "The GPU device was lost; the render side is rebuilding on a new one.",
    });
    await app.dispose();
  },
);

test("render.pick_rect lists the Entities with a pixel in a rectangle of a Window, as the topmost View there shows them, most pixels first", async () => {
  const { app, client } = await start();
  const { world } = app;
  const below = world.spawn(...camera3d({ path: "acme.path", order: -1 }));
  const left = world.spawn(...camera3d({ path: "acme.path", viewport: [0, 0, 0.5, 1] }));
  const right = world.spawn(
    ...camera3d({ path: "acme.path", viewport: [0.5, 0, 0.5, 1], order: 1 }),
  );
  const crate = world.spawn([SceneId, "crate"]);
  const lamp = world.spawn();
  const hero = world.spawn([SceneId, "hero"]);
  const instances = new InstancePool();
  instances.allocate(crate, 1);
  instances.allocate(lamp, 1);
  world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  world.insertResource(SpritePool, {
    entityOf: (slot) => (slot === 0 ? hero : undefined),
  } as SpritePool);
  ids.set(`camera-${below}`, 2);
  ids.set(`camera-${left}`, 1);
  ids.set(`camera-${right}`, 0x80000001);
  app.step(1 / 60);

  const rect = { window: "main", x: 1, y: 0, width: 3, height: 2 };
  expect(await client.call("render.pick_rect", rect)).toEqual({
    entities: [
      { entity: hero, sceneId: "hero" },
      { entity: crate, sceneId: "crate" },
    ],
  });
  ids.set(`camera-${right}`, 0);
  expect(await client.call("render.pick_rect", rect)).toEqual({
    entities: [{ entity: lamp }, { entity: crate, sceneId: "crate" }],
  });
  expect(await client.call("render.pick_rect", { ...rect, x: 0, width: 1 })).toEqual({
    entities: [{ entity: crate, sceneId: "crate" }],
  });
  for (const bad of [{ width: 0 }, { x: 2 }, { y: -1 }]) {
    await expect(client.call("render.pick_rect", { ...rect, ...bad })).rejects.toMatchObject({
      kind: "icicle.invalid_params",
    });
  }
  world.spawn();
  expect(await client.call("render.pick_rect", rect)).toMatchObject({ stale: true });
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
  ).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "features[0]",
    candidates: ["acme.fill"],
  });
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
  const tier = app.world.resource(Renderer)?.session.tier;
  await vi.waitFor(async () =>
    expect(await client.call("render.frame_stats")).toMatchObject({
      sampleMs: 500,
      completedFps: 6,
      inFlight: 0,
      gpuSamples: 3,
      tier,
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

test("render.device_info gives the GPU Session's adapter, the graphics API the Host names, and the Capability Tier", async () => {
  const adapter = (await navigator.gpu.requestAdapter())?.info as GPUAdapterInfo;
  const { app, client } = await start(undefined, navigator.gpu, { gpuBackend: "vulkan" });
  expect(await client.call("render.device_info")).toEqual({
    adapter: {
      vendor: adapter.vendor,
      architecture: adapter.architecture,
      device: adapter.device,
      description: adapter.description,
      fallback: (adapter as GPUAdapterInfo & { isFallbackAdapter: boolean }).isFallbackAdapter,
    },
    backend: "vulkan",
    tier: app.world.resource(Renderer)?.session.tier,
  });
  await app.dispose();

  const unnamed = await start();
  expect(await unnamed.client.call("render.device_info")).toMatchObject({ backend: "unknown" });
  await unnamed.app.dispose();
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
    tier: app.world.resource(Renderer)?.session.tier,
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

/** `render.gpu_profiles` once the profile of Step `step`'s frame has come back from the GPU. */
function untilKept(client: InspectionClient, step: number) {
  return vi.waitFor(async () => {
    const kept = await client.call("render.gpu_profiles", {});
    expect(kept.profiles.at(-1)?.step).toBe(step);
    return kept;
  });
}

test("render.gpu_profiles keeps the GPU times of each Step's window frame by the Step number perf.profiles gives it; screenshots, picks, Redraws and disabled frames keep none", async () => {
  const { app, client } = await start(() => 0);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  for (let i = 0; i < 3; i++) app.step(1 / 60);
  const kept = await untilKept(client, 2);
  expect(kept).toMatchObject({ cursor: 3, passTiming: false });
  expect(kept.profiles.map((p) => p.step)).toEqual([0, 1, 2]);
  const { profiles: steps } = await client.call("perf.profiles", {});
  expect(steps.map((p) => p.step)).toEqual([0, 1, 2]);
  for (const profile of kept.profiles) {
    expect(profile.ms).toBeGreaterThanOrEqual(0);
    expect(profile).not.toHaveProperty("passes");
    expect(profile).not.toHaveProperty("quantized");
  }
  expect(await client.call("render.gpu_profiles", { since: 1, limit: 1 })).toMatchObject({
    cursor: 2,
    profiles: [{ step: 1 }],
  });
  // A cursor of an App that ran longer, such as before a rebuild.
  expect(await client.call("render.gpu_profiles", { since: 1000 })).toEqual(kept);

  await client.call("render.screenshot", {});
  await client.call("render.pick", { x: 0, y: 0 });
  expect(app.redraw()).toBe(true);
  await client.call("render.set_enabled", { enabled: false });
  app.step(1 / 60);
  await client.call("render.set_enabled", { enabled: true });
  app.step(1 / 60);
  const after = await untilKept(client, 4);
  expect(after.profiles.map((p) => p.step)).toEqual([0, 1, 2, 4]);
  expect(after.cursor).toBe(4);
  await app.dispose();
});

test("render.set_pass_timing times each raster and compute pass of the frames after it until turned off, as render.gpu_profiles says", async () => {
  const { app, client } = await start(() => 0);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  expect(await client.call("render.set_pass_timing", { enabled: true })).toEqual({});
  app.step(1 / 60);
  const on = await untilKept(client, 0);
  expect(on.passTiming).toBe(true);
  const { passes } = await client.call("render.graph_snapshot");
  const timed = passes.filter((p) => p.kind !== "copy" && p.culled === null).map((p) => p.id);
  expect(timed.length).toBeGreaterThan(0);
  expect(on.profiles[0]?.passes?.map((p) => p.id)).toEqual(timed);

  await client.call("render.set_pass_timing", { enabled: false });
  app.step(1 / 60);
  const off = await untilKept(client, 1);
  expect(off.passTiming).toBe(false);
  expect(off.profiles[1]).not.toHaveProperty("passes");
  await app.dispose();
});

test("after the GPU device is lost render.gpu_profiles answers while the render side rebuilds, keeps its cursor going, and pass timing stays on", async () => {
  const { app, client } = await start(() => 0);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  await client.call("render.set_pass_timing", { enabled: true });
  app.step(1 / 60);
  await untilKept(client, 0);

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  // Sent together, so the new device cannot be ready before either is answered.
  const [during] = await Promise.all([
    client.call("render.gpu_profiles", {}),
    client.call("render.set_pass_timing", { enabled: true }),
  ]);
  expect(lost.rebuilding).toBe(true);
  expect(during).toMatchObject({ cursor: 1, passTiming: true });
  for (let i = 0; i < 200 && app.world.resource(Renderer) === lost; i++) {
    app.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  await client.call("render.ready");
  app.step(1 / 60);
  const after = await untilKept(client, (app.world.resource(StepNumber) as StepNumber).value);
  expect(after).toMatchObject({ cursor: 2, passTiming: true });
  expect(after.profiles.at(-1)?.passes?.length).toBeGreaterThan(0);
  await app.dispose();
});

test("render.gpu_profiles says a device without timestamp queries cannot time frames, and keeps none", async () => {
  const gpu = {
    async requestAdapter(options?: GPURequestAdapterOptions) {
      const adapter = (await navigator.gpu.requestAdapter(options)) as GPUAdapter;
      return {
        features: new Set([...adapter.features].filter((f) => f !== "timestamp-query")),
        requestDevice: (descriptor?: GPUDeviceDescriptor) => adapter.requestDevice(descriptor),
      } as unknown as GPUAdapter;
    },
  } as GPU;
  const { app, client } = await start(() => 0, gpu);
  app.world.spawn(...camera3d({ path: "acme.path" }));
  await client.call("render.set_pass_timing", { enabled: true });
  app.step(1 / 60);
  await app.world.resource(Renderer)?.session.device.queue.onSubmittedWorkDone();
  expect(await client.call("render.gpu_profiles", {})).toEqual({
    cursor: 0,
    profiles: [],
    passTiming: true,
    gpuUnavailable: "unsupported",
  });
  await app.dispose();
});

test("disabling rendering before the first Step lets Steps run with window and image Cameras, and re-enabling renders them", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ path: "acme.path" }));
  const onImage = app.world.spawn(...camera3d({ path: "acme.path", target: "image", image: 7 }));
  const frames = async () =>
    (await client.call("perf.read", { names: ["icicle.render.frames"] })).counters[
      "icicle.render.frames"
    ];

  await client.call("render.set_enabled", { enabled: false });
  app.step(1 / 60);
  expect(await frames()).toBe(0);
  expect((await client.call("render.view_info", {})).views).toEqual([]);

  await client.call("render.set_enabled", { enabled: true });
  app.step(1 / 60);
  expect(await frames()).toBe(1);
  expect(await client.call("render.screenshot", {})).toMatchObject({ likelyBlank: false });
  expect(await client.call("render.screenshot", { view: `camera-${onImage}` })).toMatchObject({
    likelyBlank: false,
  });
  await app.dispose();
});

test("Renderer exposes only its public read-only contract and renderingRenderer tracks enabled state", async () => {
  const { app, client } = await start();
  const renderer = app.world.resource(Renderer) as Renderer;
  expect(Object.keys(renderer).sort()).toEqual([
    "enabled",
    "frames",
    "onSession",
    "pages",
    "paths",
    "rebuilding",
    "session",
    "textures",
  ]);
  expect(renderingRenderer(app)).toBe(renderer);

  await client.call("render.set_enabled", { enabled: false });
  expect(renderer.enabled).toBe(false);
  expect(() => renderingRenderer(app)).toThrow(
    expect.objectContaining({
      kind: "icicle.bad_state",
      message: "Rendering is disabled.",
    }),
  );

  await client.call("render.set_enabled", { enabled: true });
  expect(renderer.enabled).toBe(true);
  expect(renderingRenderer(app)).toBe(renderer);
  await app.dispose();
});

test("a Host target of no size yet takes its Window's size: main's configured one, an added Window main's", async () => {
  const presentationTargets = new Map([
    ["main", unsized()],
    ["b", unsized()],
  ]);
  const { app, client, written } = await start(undefined, navigator.gpu, { presentationTargets });
  expect(presentationTargets.get("main")?.canvas).toMatchObject({ width: 4, height: 2 });
  await client.call("render.add_window", { window: "b" });
  expect(presentationTargets.get("b")?.canvas).toMatchObject({ width: 4, height: 2 });
  app.step(1 / 60);
  await client.call("render.ready", {});
  const { path } = await client.call("render.screenshot", {});
  expect(written.get(path)).toMatchObject({ width: 4, height: 2 });
  await app.dispose();
});

test("a desktop surface target (bgra8unorm, no COPY_SRC, expired after present, 0x0 minimize) supports screenshot, pick, and restore", async () => {
  const canvas = { width: 4, height: 2 };
  let device: Optional<GPUDevice>;
  let configuredFormat: Optional<GPUTextureFormat>;
  let activeTexture: Optional<GPUTexture>;
  let expired = false;
  let presents = 0;

  const surfaceTarget: PresentationTarget = {
    canvas: canvas as unknown as HTMLCanvasElement,
    configure(config) {
      device = config.device;
      configuredFormat = config.format;
      activeTexture?.destroy();
      activeTexture = undefined;
      expired = false;
      return undefined;
    },
    unconfigure() {
      activeTexture?.destroy();
      activeTexture = undefined;
      device = undefined;
      return undefined;
    },
    getCurrentTexture() {
      if (!device || !configuredFormat) throw new Error("not configured");
      if (canvas.width <= 0 || canvas.height <= 0) throw new Error("minimized");
      if (!activeTexture || expired) {
        activeTexture?.destroy();
        // Surface swapchain texture has only RENDER_ATTACHMENT (no COPY_SRC) and expires at present().
        const backing = device.createTexture({
          label: "desktop.surface.sim",
          size: [canvas.width, canvas.height],
          format: configuredFormat,
          usage: GPUTextureUsage.RENDER_ATTACHMENT,
        });
        expired = false;
        activeTexture = new Proxy(backing, {
          get(target, prop) {
            if (prop === "createView") {
              return (desc?: GPUTextureViewDescriptor) => {
                if (expired) throw new Error("surface texture expired after present");
                return target.createView(desc);
              };
            }
            const value = Reflect.get(target, prop, target);
            return typeof value === "function" ? value.bind(target) : value;
          },
        });
      }
      return activeTexture;
    },
    present() {
      if (canvas.width <= 0 || canvas.height <= 0) return;
      presents++;
      expired = true;
    },
  };

  const { app, written, client } = await start(undefined, navigator.gpu, {
    name: "desktop",
    presentationTargets: new Map([["main", surfaceTarget]]),
  });
  expect(configuredFormat).toBe("bgra8unorm");
  const camera = app.world.spawn(...camera3d({ path: "acme.path" }));
  const crate = app.world.spawn([SceneId, "crate"]);
  const instances = new InstancePool();
  instances.allocate(crate, 1);
  app.world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  ids.set(`camera-${camera}`, 1);
  app.step(1 / 60);
  expect(presents).toBe(1);
  // After present(), the presented texture handle is expired, yet screenshot/pick still succeed.
  const shot = await client.call("render.screenshot", { path: "out/surface.png" });
  const img = written.get(shot.path);
  expect(img).toMatchObject({ width: 4, height: 2 });
  // Left pixel has R > 0, G ~ 128, B === 0 (proving no R/B channel swap on bgra8unorm).
  expect(img?.data[0]).toBeGreaterThan(20);
  expect(img?.data[1]).toBeGreaterThan(120);
  expect(img?.data[2]).toBe(0);
  expect(img?.data[3]).toBe(255);

  expect(await client.call("render.pick", { x: 1, y: 1 })).toEqual({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick_rect", { x: 0, y: 0, width: 4, height: 2 })).toEqual({
    entities: [{ entity: crate, sceneId: "crate" }],
  });

  // Minimize to 0x0: stepping skips acquiring/presenting cleanly, then restore resumes presenting.
  canvas.width = 0;
  canvas.height = 0;
  app.step(1 / 60);
  expect(presents).toBe(1);

  canvas.width = 4;
  canvas.height = 2;
  app.step(1 / 60);
  expect(presents).toBe(2);
  await client.call("render.screenshot", { path: "out/restored.png" });
  expect(written.get("out/restored.png")).toMatchObject({ width: 4, height: 2 });

  await app.dispose();
  activeTexture?.destroy();
});
