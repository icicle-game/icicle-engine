import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera3d } from "./camera.ts";
import { RenderPathKind, RenderPlugin } from "./render-plugin.ts";

const Game = definePlugin({
  name: "acme",
  requires: [RenderPlugin],
  register: [RenderPathKind.define({ id: "acme.path", features: [] })],
});

async function start() {
  const app = createApp({
    plugins: [InspectionPlugin, Game],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
    configure: { "icicle.render": { width: 4, height: 2 } },
  });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

const near = (values: readonly number[]) => values.map((v) => expect.closeTo(v, 5));

/** 90° about +Y: the Camera's -Z looks down world -X. */
const quarterTurnY: [number, number, number, number] = [0, Math.SQRT1_2, 0, Math.SQRT1_2];

test("render.view_info gives each View its Camera, viewport, and view and projection matrices", async () => {
  const { app, client } = await start();
  const camera = app.world.spawn(...camera3d({ path: "acme.path" }), [
    Transform,
    { translation: [3, 0, 0], rotation: quarterTurnY },
  ]);
  app.step(1 / 60);

  expect(await client.call("render.view_info", {})).toEqual({
    views: [
      {
        id: `camera-${camera}`,
        camera,
        target: "window",
        window: "main",
        path: "acme.path",
        size: [4, 2],
        viewport: [0, 0, 4, 2],
        override: false,
        // Column-major view-from-world: the origin lies 3 m ahead, down view -Z.
        view: near([0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, -3, 1]),
        // Default perspective, fovY π/4 on a 2:1 viewport, reversed depth from 0.1 to 1000.
        projection: near([
          1.2071068, 0, 0, 0, 0, 2.4142136, 0, 0, 0, 0, 0.00010001, -1, 0, 0, 0.10001, 0,
        ]),
        mode: "lit",
      },
    ],
    windows: [
      {
        id: "main",
        size: [4, 2],
        enabled: true,
        presented: false,
        grid: null,
        upscaling: { enabled: false, backend: "auto", quality: "quality", sharpness: 0 },
      },
    ],
    enabled: true,
  });
  await app.dispose();
});

test("render.set_view_override replaces the lowest-order window View's matrices at once and every Step, without touching the World", async () => {
  const { app, client } = await start();
  const main = app.world.spawn(...camera3d({ path: "acme.path" }), [
    Transform,
    { translation: [3, 0, 0], rotation: quarterTurnY },
  ]);
  app.world.spawn(...camera3d({ path: "acme.path", order: 1 }));
  app.step(1 / 60);
  const before = await client.call("render.view_info", {});
  const hash = worldHash(app.world).hash;

  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
      projection: { kind: "orthographic", height: 4, near: 0.5, far: 50 },
    },
  });

  const overridden = {
    ...before.views[0],
    camera: main,
    override: true,
    view: near([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1]),
    // 4 m high and so 8 m wide on 2:1; reversed depth from 0.5 to 50.
    projection: near([0.25, 0, 0, 0, 0, 0.5, 0, 0, 0, 0, 1 / 49.5, 0, 0, 0, 50 / 49.5, 1]),
  };
  expect(await client.call("render.view_info", {})).toEqual({
    views: [overridden, before.views[1]],
    windows: before.windows,
    enabled: true,
  });
  expect(worldHash(app.world).hash).toBe(hash);
  app.step(1 / 60);
  expect(await client.call("render.view_info", {})).toEqual({
    views: [overridden, before.views[1]],
    windows: before.windows,
    enabled: true,
  });

  await client.call("render.set_view_override", { override: null });
  expect(await client.call("render.view_info", {})).toEqual(before);
  await app.dispose();
});
