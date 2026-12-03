import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera3d } from "./camera.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin, type ViewOverride } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

const pose: ViewOverride = {
  transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective", near: 0.1, far: 100 },
};

/** An App with RenderViewsPlugin over stand-in targets: Windows `main` and `b`. */
async function start() {
  const app = createApp({ plugins: [InspectionPlugin, RenderViewsPlugin] });
  await app.start();
  app.world.insertResource(
    RenderViews,
    createRenderViews({
      windows: new Map([
        ["main", texture(4, 2)],
        ["b", texture(2, 2)],
      ]),
      paths: [{ id: "icicle.forwardPlus", features: [] }],
    }),
  );
  const client = createInspectionClient(serveInspection(app));
  const main = app.world.spawn(...camera3d());
  app.step(0);
  /** Each View's id, Window, whether a View Override set it, and View Mode. */
  const views = async () =>
    (await client.call("render.view_info", {})).views.map((v) => [
      v.id,
      v.window,
      v.override,
      v.mode,
    ]);
  return { app, client, main, views };
}

test("a View Override on another Window adds that Window's own View, leaving the main Window's", async () => {
  const { app, client, main, views } = await start();

  await client.call("render.set_view_override", { window: "b", override: pose });
  expect(await views()).toEqual([
    [`camera-${main}`, "main", false, "lit"],
    ["view-override:b", "b", true, "lit"],
  ]);
  const info = await client.call("render.view_info", {});
  expect(info.views[1]).toMatchObject({ camera: null, target: "window", size: [2, 2] });
  expect(info.windows).toMatchObject([
    { id: "main", size: [4, 2], enabled: true, presented: false, grid: null },
    { id: "b", size: [2, 2], enabled: true, presented: false, grid: null },
  ]);

  await client.call("render.set_view_override", { override: pose });
  app.step(0);
  expect(await views()).toEqual([
    [`camera-${main}`, "main", true, "lit"],
    ["view-override:b", "b", true, "lit"],
  ]);
  await client.call("render.set_view_override", { window: "b", override: null });
  expect(await views()).toEqual([[`camera-${main}`, "main", true, "lit"]]);
  await app.dispose();
});

test("View Modes are kept by Window: one set on another Window reaches only its View", async () => {
  const { app, client, main, views } = await start();
  await client.call("render.set_view_override", { window: "b", override: pose });

  await client.call("render.set_view_mode", { window: "b", mode: "depth" });
  await client.call("render.set_view_mode", { mode: "normals" });
  app.step(0);
  expect(await views()).toEqual([
    [`camera-${main}`, "main", false, "normals"],
    ["view-override:b", "b", true, "depth"],
  ]);
  await client.call("render.set_view_mode", { window: "b", mode: "lit" });
  expect(await views()).toEqual([
    [`camera-${main}`, "main", false, "normals"],
    ["view-override:b", "b", true, "lit"],
  ]);
  await app.dispose();
});

test("setting View Mode before View Override on another Window reflects the mode immediately", async () => {
  const { app, client, main, views } = await start();
  await client.call("render.set_view_mode", { window: "b", mode: "depth" });
  await client.call("render.set_view_override", { window: "b", override: pose });
  expect(app.world.resource(RenderViews)?.modes?.get("view-override:b")).toBe("depth");
  expect(await views()).toEqual([
    [`camera-${main}`, "main", false, "lit"],
    ["view-override:b", "b", true, "depth"],
  ]);
  await app.dispose();
});

test("a camera with a Window other than main, or a Window that does not exist, is rejected", async () => {
  const { app, client, main } = await start();
  const override = { window: "b", override: { ...pose, camera: main } };
  await expect(client.call("render.set_view_override", override)).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "override.camera",
  });
  const mode = { window: "b", camera: main, mode: "depth" } as const;
  await expect(client.call("render.set_view_mode", mode)).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "camera",
  });
  for (const call of [
    () => client.call("render.set_view_override", { window: "c", override: pose }),
    () => client.call("render.set_view_mode", { window: "c", mode: "depth" }),
  ]) {
    await expect(call()).rejects.toMatchObject({
      kind: "icicle.unknown_name",
      path: "window",
      candidates: ["b"],
    });
  }
  await app.dispose();
});

test("render.view_info gives each Window the upscaling render.set_upscaling requested", async () => {
  const { app, client } = await start();
  const upscaling = async () =>
    (await client.call("render.view_info", {})).windows.map((w) => [w.id, w.upscaling]);
  const off = { enabled: false, backend: "auto", quality: "quality", sharpness: 0 };

  expect(await upscaling()).toEqual([
    ["main", off],
    ["b", off],
  ]);
  await client.call("render.set_upscaling", {
    window: "b",
    enabled: true,
    backend: "wgsl-fsr",
    renderScale: 0.5,
  });
  expect(await upscaling()).toEqual([
    ["main", off],
    [
      "b",
      { enabled: true, backend: "wgsl-fsr", quality: "quality", renderScale: 0.5, sharpness: 0 },
    ],
  ]);
  await expect(
    client.call("render.set_upscaling", { enabled: true, renderScale: 2 }),
  ).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    message: 'Invalid params: "renderScale" must be in (0, 1].',
    path: "renderScale",
  });
  await client.call("render.set_upscaling", { window: "b", enabled: false });
  expect((await upscaling())[1]).toEqual(["b", off]);
  await app.dispose();
});
