import {
  type App,
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  type Host,
  type InspectionClient,
  InspectionPlugin,
  memoryAssetSource,
  SceneInstance,
  serveInspection,
  Transform,
  tomlText,
  worldHash,
} from "@icicle-engine/core";
import type { GpuSession, ViewFeature } from "@icicle-engine/gpu";
import { encodePng, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  camera2d,
  camera3d,
  defineRenderFeature,
  Renderer,
  RenderPlugins,
  SceneLighting,
  Sorting,
  Sprite,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

const badgeShader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  return vec4f(vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0, 0.0, 1.0);
}
@fragment fn fs() -> @location(0) vec4f { return vec4f(0.9, 0.1, 0.8, 1.0); }
`;

/**
 * A third party's Render Feature that fills the View's top left 8x8 pixels with a pipeline it
 * makes from the GPU Session it is created with, recording each such session.
 */
function badge(sessions: GpuSession[]) {
  return defineRenderFeature({
    id: "acme.badge",
    create({ session }: { session: GpuSession }): ViewFeature {
      sessions.push(session);
      const module = session.device.createShaderModule({ code: badgeShader });
      const pipeline = session.device.createRenderPipeline({
        layout: "auto",
        vertex: { module },
        fragment: { module, targets: [{ format: "rgba8unorm" }] },
      });
      return {
        id: "acme.badge",
        after: ["icicle.tonemap"],
        setup(graph, view) {
          graph.rasterPass("badge", { color: [view.target] }, (pass) => {
            pass.setPipeline(pipeline);
            pass.setScissorRect(0, 0, 8, 8);
            pass.draw(3);
          });
        },
      };
    },
  });
}

interface Run {
  readonly app: App;
  readonly client: InspectionClient;
  readonly sessions: GpuSession[];
  readonly sprite: Entity;
  shot(): Promise<RgbaImage>;
  step(): void;
  steps(): number;
}

/** An App of the default render Plugins showing a glTF cube, a textured Sprite over it and a Debug Draw line. */
async function start(
  gpu: GPU = navigator.gpu,
  path: "icicle.forwardPlus" | "icicle.visibilityBuffer" = "icicle.forwardPlus",
): Promise<Run> {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu,
    async writeImage(path, image) {
      images.set(path, image);
    },
  };
  const [w, k] = [
    [255, 255, 255, 255],
    [40, 40, 200, 255],
  ];
  const files = {
    "cube.glb": await cubeGlb(),
    "checker.png": encodePng({
      width: 4,
      height: 2,
      data: new Uint8Array([w, k, w, k, k, w, k, w].flat()),
    }),
    "tint.material": tomlText({
      shadingModel: "icicle.unlit@1",
      params: { baseColorFactor: [1, 0.3, 0.1, 1] },
    }),
  };
  const sessions: GpuSession[] = [];
  const Game = definePlugin({
    name: "acme",
    requires: [RenderPlugins],
    register: [memoryAssetSource("acme.files", files), badge(sessions)],
  });
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ImportersPlugin, Game],
    host,
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  let steps = 0;
  const { world, assets } = app;
  world.spawn([SceneInstance, { scene: assets.load("icicle.scene:cube.glb#scene") }]);
  world.spawn(...camera3d({ path, clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  world.spawn(...camera2d({ order: 1, clear: "none" }));
  const sprite = world.spawn(
    [
      Sprite,
      {
        texture: assets.load("icicle.texture:checker.png"),
        material: assets.load("icicle.material:tint.material"),
        size: [0.4, 0.2],
      },
    ],
    [Transform, { translation: [0.2, -0.1, 0] }],
    [Sorting, {}],
  );
  const badged = await client.call("render.get_path", { id: path });
  await client.call("render.set_path", { ...badged, features: [...badged.features, "acme.badge"] });
  await client.call("render.debug_draw", {
    layer: "acme",
    shapes: [
      {
        kind: "polyline",
        points: [
          [-1, -0.5, 0],
          [1, 0.5, 0],
        ],
        color: [0, 1, 0, 1],
      },
    ],
  });
  return {
    app,
    client,
    sessions,
    sprite,
    async shot() {
      const { path } = await client.call("render.screenshot", {});
      return images.get(path) as RgbaImage;
    },
    step() {
      app.step(1 / 60);
      steps++;
    },
    steps: () => steps,
  };
}

/** Steps until every requested Asset has taken effect and every pipeline has compiled. */
async function settle(run: Run): Promise<void> {
  for (let i = 0; i < 3; i++) {
    await run.app.assets.settled();
    run.step();
  }
  await run.client.call("render.ready");
  run.step();
}

const generation = (client: InspectionClient): Promise<number> =>
  client.call("render.graph_snapshot").then(
    (s) => s.generation,
    () => 0,
  );

test("after the GPU device is lost the App keeps stepping, rebuilds the render side on a new device and renders the same frame, with the World as if nothing happened", async () => {
  const lossy = await start();
  const { app, client } = lossy;
  await settle(lossy);
  const before = await lossy.shot();
  const pipelines = Object.keys((await client.call("render.graph_snapshot")).pipelines).sort();
  expect(await generation(client)).toBe(1);
  const { cursor } = await client.call("log.read", {});

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  // None waits on the lost device or answers from it: each fails at once, saying why.
  const rebuilding = {
    kind: "icicle.bad_state",
    message: "The GPU device was lost; the render side is rebuilding on a new one.",
  };
  // Sent together, so the new device cannot be ready before any of them is answered.
  const calls = [
    client.call("render.screenshot", {}),
    client.call("render.pick", { x: 1, y: 1 }),
    client.call("render.graph_snapshot"),
    client.call("render.frame_stats"),
    client.call("render.residency", {}),
  ].map((p) =>
    p.then(
      () => undefined,
      (e: unknown) => e,
    ),
  );
  for (const call of calls) {
    const err = (await call) as { kind?: unknown; message?: unknown } | undefined;
    expect(err).toMatchObject({ kind: rebuilding.kind });
    expect(err?.message).toBe(rebuilding.message);
  }
  for (let i = 0; i < 200 && (await generation(client)) !== 2; i++) {
    lossy.step();
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  expect(await generation(client)).toBe(2);
  await settle(lossy);

  const renderer = app.world.resource(Renderer) as Renderer;
  expect(renderer.session).not.toBe(lost.session);
  expect(lossy.sessions).toEqual([lost.session, renderer.session]);
  const snapshot = await client.call("render.graph_snapshot");
  // The same pipelines, though requested in another order as the Materials come back at once.
  expect(Object.keys(snapshot.pipelines).sort()).toEqual(pipelines);
  expect(Object.values(snapshot.pipelines).every((p) => p.status === "ready")).toBe(true);
  const after = await lossy.shot();
  expect([after.width, after.height]).toEqual([before.width, before.height]);
  expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
  const { records } = await client.call("log.read", { since: cursor });
  expect(records.map((r) => [r.level, r.msg])).toEqual([
    ["warn", "The GPU device was lost; rebuilding the render side on a new one."],
    ["info", "The render side was rebuilt on GPU Session generation 2."],
  ]);

  const control = await start();
  await settle(control);
  while (control.steps() < lossy.steps()) control.step();
  expect(worldHash(app.world).hash).toBe(worldHash(control.app.world).hash);
  await app.dispose();
  await control.app.dispose();
});

test("after the GPU device is lost, an Asset released before stays released: the new device's residency leaves it out", async () => {
  const lossy = await start();
  const { app, client } = lossy;
  await settle(lossy);
  const checker = app.assets.load("icicle.texture:checker.png");
  const textured = await lossy.shot();
  app.assets.release("icicle.texture:checker.png");
  await settle(lossy);
  // The Sprite now samples white.
  const before = await lossy.shot();
  expect(Buffer.from(before.data).equals(Buffer.from(textured.data))).toBe(false);

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  for (let i = 0; i < 200 && (await generation(client)) !== 2; i++) {
    lossy.step();
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  expect(await generation(client)).toBe(2);
  await settle(lossy);

  expect(app.assets.info(checker).state).toBe("released");
  const after = await lossy.shot();
  expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
  await app.dispose();
});

test("after the GPU device is lost, Render Hiding still holds on the new device", async () => {
  const lossy = await start();
  const { app, client } = lossy;
  await settle(lossy);
  const shown = await lossy.shot();
  // Only the Sprite: the cube's Meshes are hidden.
  await client.call("render.set_hidden", { entities: [lossy.sprite], only: true });
  lossy.step();
  const before = await lossy.shot();
  expect(Buffer.from(before.data).equals(Buffer.from(shown.data))).toBe(false);

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  for (let i = 0; i < 200 && (await generation(client)) !== 2; i++) {
    lossy.step();
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  expect(await generation(client)).toBe(2);
  await settle(lossy);

  const after = await lossy.shot();
  expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
  await app.dispose();
});

for (const path of ["icicle.forwardPlus", "icicle.visibilityBuffer"] as const) {
  test(`${path} draws under the current Scene Lighting, and still does after the GPU device is lost`, async () => {
    const lossy = await start(navigator.gpu, path);
    const { app, client } = lossy;
    await settle(lossy);
    const byDefault = await lossy.shot();
    app.world.insertResource(SceneLighting, {
      sunDirection: [-1, 0.2, 1],
      sunColor: [0.2, 2, 0.2],
      sky: [0.5, 0, 0],
      ground: [0, 0, 0.5],
    });
    lossy.step();
    const before = await lossy.shot();
    expect(Buffer.from(before.data).equals(Buffer.from(byDefault.data))).toBe(false);

    const lost = app.world.resource(Renderer) as Renderer;
    lost.session.device.destroy();
    await lost.session.device.lost;
    for (let i = 0; i < 200 && (await generation(client)) !== 2; i++) {
      lossy.step();
      await new Promise((resolve) => setTimeout(resolve, 5));
    }
    expect(await generation(client)).toBe(2);
    await settle(lossy);

    const after = await lossy.shot();
    expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
    await app.dispose();
  });
}

test("when no new device can be had after the GPU device is lost, the App keeps stepping and render calls say the rebuild failed", async () => {
  let adapters = 0;
  // The first adapter is the real one; after the loss the GPU is gone.
  const gpu = {
    requestAdapter: (options?: GPURequestAdapterOptions) =>
      adapters++ === 0 ? navigator.gpu.requestAdapter(options) : Promise.resolve(null),
  } as GPU;
  const lossy = await start(gpu);
  const { app, client } = lossy;
  await settle(lossy);
  const { cursor } = await client.call("log.read", {});

  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  const failed = async () =>
    (await client.call("log.read", { since: cursor })).records.some((r) => r.level === "error");
  for (let i = 0; i < 200 && !(await failed()); i++) {
    lossy.step();
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  lossy.step();

  const { records } = await client.call("log.read", { since: cursor });
  expect(records.map((r) => [r.level, r.msg])).toEqual([
    ["warn", "The GPU device was lost; rebuilding the render side on a new one."],
    ["error", "Rebuilding the render side failed: No WebGPU adapter is available"],
  ]);
  const gone = {
    kind: "icicle.bad_state",
    message:
      "The GPU device was lost and rebuilding the render side failed: No WebGPU adapter is available",
  };
  await expect(client.call("render.screenshot", {})).rejects.toMatchObject(gone);
  await expect(client.call("render.graph_snapshot")).rejects.toMatchObject(gone);
  await app.dispose();
});
