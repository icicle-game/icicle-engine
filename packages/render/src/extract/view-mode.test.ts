import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { Camera, camera3d } from "./camera.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

/** An App with RenderViewsPlugin over stand-in targets: a window and image 1. */
async function start() {
  const app = createApp({ plugins: [InspectionPlugin, RenderViewsPlugin] });
  await app.start();
  app.world.insertResource(
    RenderViews,
    createRenderViews({
      windows: new Map([["main", texture(4, 2)]]),
      images: new Map([[1, texture(2, 2)]]),
      paths: [{ id: "icicle.forwardPlus", features: [] }],
    }),
  );
  const client = createInspectionClient(serveInspection(app));
  /** Each View's id and mode, as `render.view_info` reports them. */
  const modes = async () =>
    (await client.call("render.view_info", {})).views.map((v) => [v.id, v.mode]);
  return { app, client, modes };
}

test("render.set_view_mode without a camera sets the lowest-order window View's mode at once, and lit clears it", async () => {
  const { app, client, modes } = await start();
  const second = app.world.spawn(...camera3d({ order: 1 }));
  const main = app.world.spawn(...camera3d({ order: -1 }));
  const image = app.world.spawn(...camera3d({ target: "image", image: 1, order: -5 }));
  app.step(0);

  await client.call("render.set_view_mode", { mode: "normals" });
  const set = [
    [`camera-${image}`, "lit"],
    [`camera-${main}`, "normals"],
    [`camera-${second}`, "lit"],
  ];
  expect(await modes()).toEqual(set);
  app.step(0);
  expect(await modes()).toEqual(set);

  await client.call("render.set_view_mode", { mode: "lit" });
  expect(await modes()).toEqual(set.map(([id]) => [id, "lit"]));
  await app.dispose();
});

test("a View Mode set for a named camera wins over the default one, and the default follows the lowest-order window View", async () => {
  const { app, client, modes } = await start();
  const main = app.world.spawn(...camera3d());
  const other = app.world.spawn(...camera3d({ order: 1 }));
  app.step(0);

  await client.call("render.set_view_mode", { mode: "depth" });
  await client.call("render.set_view_mode", { camera: main, mode: "unlit" });
  await client.call("render.set_view_mode", { camera: other, mode: "instances" });
  expect(await modes()).toEqual([
    [`camera-${main}`, "unlit"],
    [`camera-${other}`, "instances"],
  ]);

  await client.call("render.set_view_mode", { camera: main, mode: "lit" });
  expect(await modes()).toEqual([
    [`camera-${main}`, "depth"],
    [`camera-${other}`, "instances"],
  ]);

  // With the main Camera gone, the other is the lowest-order window View: its own mode still wins.
  app.world.despawn(main);
  app.step(0);
  expect(await modes()).toEqual([[`camera-${other}`, "instances"]]);
  await client.call("render.set_view_mode", { camera: other, mode: "lit" });
  expect(await modes()).toEqual([[`camera-${other}`, "depth"]]);
  await app.dispose();
});

test("the default View Mode reaches the View a View Override adds when no Camera renders to the window", async () => {
  const { app, client, modes } = await start();
  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", near: 0.1, far: 100 },
    },
  });
  await client.call("render.set_view_mode", { mode: "lighting" });
  expect(await modes()).toEqual([["view-override", "lighting"]]);
  app.step(0);
  expect(await modes()).toEqual([["view-override", "lighting"]]);
  await app.dispose();
});

test("setting View Mode before View Override on a camera-less Window reflects the mode immediately in view_info and views.modes", async () => {
  const { app, client, modes } = await start();
  await client.call("render.set_view_mode", { mode: "lighting" });
  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", near: 0.1, far: 100 },
    },
  });
  expect(app.world.resource(RenderViews)?.modes?.get("view-override")).toBe("lighting");
  expect(await modes()).toEqual([["view-override", "lighting"]]);
  await app.dispose();
});

test("render.set_view_mode rejects a camera that names no Camera and a mode it does not know", async () => {
  const { app, client } = await start();
  const plain = app.world.spawn();
  const set = (params: object) => client.call("render.set_view_mode", params as never);

  await expect(set({ camera: plain, mode: "unlit" })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    message: `Invalid params: "camera" is Entity ${plain}, which has no Camera.`,
    path: "camera",
  });
  await expect(set({ camera: 999, mode: "unlit" })).rejects.toMatchObject({
    kind: "icicle.no_entity",
    path: "camera",
  });
  const unknown = set({ mode: "xray" });
  await expect(unknown).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "mode" });
  await expect(unknown).rejects.toThrow(/litWireframe/);
  await app.dispose();
});

test("a Camera's View Mode goes with its Camera: an Entity given a Camera again renders lit", async () => {
  const { app, client, modes } = await start();
  const main = app.world.spawn(...camera3d());
  app.step(0);
  await client.call("render.set_view_mode", { camera: main, mode: "unlit" });
  expect(await modes()).toEqual([[`camera-${main}`, "unlit"]]);

  app.world.remove(main, Camera);
  app.step(0);
  app.world.insert(main, Camera, { path: "icicle.forwardPlus" });
  app.step(0);
  expect(await modes()).toEqual([[`camera-${main}`, "lit"]]);
  await app.dispose();
});
