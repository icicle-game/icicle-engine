import {
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  type World,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import { sphere } from "../test/forward-plus-scene.ts";
import { camera2d, camera3d, Projection } from "./camera.ts";
import { MeshRenderer } from "./mesh-renderer.ts";
import { RenderPlugins } from "./render-plugins.ts";

/** A `width` by `height` App of the default render Plugins whose screenshots land in `written`. */
async function start(width = 8, height = 8) {
  const written = new Map<string, Uint8Array>();
  const Scene = definePlugin({
    name: "acme",
    requires: [RenderPlugins],
    build(app) {
      const files = {
        "ball.mesh": encodeBakedMesh({
          ...sphere,
          sections: [
            { material: "icicle.material:grey.material.json", firstCluster: 0, clusterCount: 1 },
          ],
        }),
        "grey.material.json": JSON.stringify({
          shadingModel: "icicle.pbr@1",
          params: { emissiveFactor: [0.2, 0.2, 0.2] },
        }),
      };
      app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      async writeImage(path, image) {
        written.set(path, image.data);
      },
    },
    configure: { "icicle.render": { width, height } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  /** The main Window's RGBA pixels as the last Step rendered them, after every pipeline compiled. */
  const shot = async (): Promise<Uint8Array> => {
    await client.call("render.ready", {});
    const { path } = await client.call("render.screenshot", {});
    return written.get(path) as Uint8Array;
  };
  return { app, client, shot };
}

test("render.set_grid checks its params, view_info reports the grid with defaults, and removing the Window drops it", async () => {
  const { app, client } = await start();
  app.step(1 / 60);
  const grids = async () =>
    (await client.call("render.view_info", {})).windows.map((w) => [w.id, w.grid]);

  for (const [grid, path] of [
    [{ plane: "xz", cell: 0 }, "grid.cell"],
    [{ plane: "xz", subdivisions: 1.5 }, "grid.subdivisions"],
    [{ plane: "ab" }, "grid.plane"],
  ] as const) {
    await expect(
      client.call("render.set_grid", { grid } as unknown as { grid: null }),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params", path });
  }
  await expect(
    client.call("render.set_grid", { window: "nope", grid: { plane: "xz" } }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "window" });

  const hash = worldHash(app.world).hash;
  await client.call("render.set_grid", { grid: { plane: "xz" } });
  expect(await grids()).toEqual([["main", { plane: "xz", cell: 1, subdivisions: 10 }]]);
  await client.call("render.set_grid", { grid: { plane: "xy", cell: 0.5, subdivisions: 4 } });
  expect(await grids()).toEqual([["main", { plane: "xy", cell: 0.5, subdivisions: 4 }]]);
  expect(worldHash(app.world).hash).toBe(hash);
  await client.call("render.set_grid", { grid: null });
  expect(await grids()).toEqual([["main", null]]);

  const size = { width: 4, height: 4 };
  await client.call("render.add_window", { window: "b", ...size });
  await client.call("render.set_grid", { window: "b", grid: { plane: "yz" } });
  await client.call("render.remove_window", { window: "b" });
  await client.call("render.add_window", { window: "b", ...size });
  expect(await grids()).toEqual([
    ["main", null],
    ["b", null],
  ]);
  await app.dispose();
});

/** An orthographic Camera 10 m above the origin, 16 pixels a meter, looking straight down -Y: image right is +X, image down is +Z. */
const topDown = (world: World) =>
  world.spawn(
    ...camera3d(),
    [Projection, { kind: "orthographic", scaling: "pixelsPerUnit", pixelsPerUnit: 16 }],
    [Transform, { translation: [0, 10, 0], rotation: [-Math.SQRT1_2, 0, 0, Math.SQRT1_2] }],
  );

/** RGB of the 65-pixel-square `image` from `topDown` at x, z; pixel centers fall on 1/16 m. */
const at = (image: Uint8Array, x: number, z: number) => {
  const i = 4 * ((32 + 16 * z) * 65 + 32 + 16 * x);
  return [...image.slice(i, i + 3)];
};
const sum = (rgb: number[]) => rgb.reduce((a, b) => a + b, 0);

test("an xz grid seen from above: background between lines, grey lines, the X axis red and the Z axis blue", async () => {
  const { app, client, shot } = await start(65, 65);
  topDown(app.world);
  app.step(1 / 60);
  const off = await shot();
  await client.call("render.set_grid", { grid: { plane: "xz", cell: 1 } });
  const on = await shot();
  const strongest = (rgb: number[]) => rgb.indexOf(Math.max(...rgb));

  expect(at(on, 0.5, 0.5)).toEqual(at(off, 0.5, 0.5));
  expect(sum(at(on, 1, 0.5))).toBeGreaterThan(sum(at(off, 1, 0.5)));
  expect(strongest(at(on, 0.5, 0))).toBe(0);
  expect(strongest(at(on, 0, 0.5))).toBe(2);
  await app.dispose();
});

test("the grid hides behind the scene: where a ball covers it the pixels match the frame without the grid", async () => {
  const { app, client, shot } = await start(65, 65);
  app.world.spawn(
    [MeshRenderer, { mesh: app.assets.load("icicle.mesh:ball.mesh") }],
    [Transform, { scale: [0.5, 0.5, 0.5] }],
  );
  topDown(app.world);
  await app.assets.settled();
  app.step(1 / 60);
  const off = await shot();
  await client.call("render.set_grid", { grid: { plane: "xz" } });
  const on = await shot();

  // The ball is 1 m across and centered on both axis lines.
  for (const [x, z] of [
    [0, 0],
    [0.25, 0],
    [0, -0.25],
    [0.125, 0.125],
  ] as const) {
    expect(at(on, x, z)).toEqual(at(off, x, z));
  }
  expect(at(on, 0, 1)).not.toEqual(at(off, 0, 1));
  await app.dispose();
});

/** The grey level of each pixel, by row, of a `size`-pixel-square image. */
const rows = (image: Uint8Array, size: number) =>
  Array.from({ length: size }, (_, r) =>
    Array.from(
      { length: size },
      (_, c) => sum([...image.slice(4 * (r * size + c), 4 * (r * size + c) + 3)]) / 3,
    ),
  );
const deviation = (xs: number[]) => {
  const mean = xs.reduce((a, b) => a + b, 0) / xs.length;
  return Math.sqrt(xs.reduce((a, x) => a + (x - mean) ** 2, 0) / xs.length);
};

test("in perspective the grid stays smooth toward the horizon, and from 100 m up its finest level is gone", async () => {
  const size = 128;
  const { app, client, shot } = await start(size, size);
  const pitch = (-10 * Math.PI) / 360;
  const rotation: [number, number, number, number] = [Math.sin(pitch), 0, 0, Math.cos(pitch)];
  // Far from the axis lines, so only the grey lines show.
  const camera = app.world.spawn(...camera3d(), [
    Transform,
    { translation: [1000.5, 2, 1000.5], rotation },
  ]);
  app.step(1 / 60);
  await client.call("render.set_grid", { grid: { plane: "xz" } });
  // The horizon is 10° above the image's center; in the band 15% of the image tall below it the
  // lines are too dense to tell apart, so they must fade rather than alias into a pattern.
  const horizon = Math.ceil((size / 2) * (1 - Math.tan(Math.PI / 18) / Math.tan(Math.PI / 8)));
  const band = rows(await shot(), size).slice(horizon, horizon + Math.round(0.15 * size));
  expect(Math.max(...band.map(deviation))).toBeLessThan(5);

  // From 100 m up, a 1 m grid looks the same as a 10 m one.
  app.world.insert(camera, Transform, { translation: [0, 100, 0], rotation });
  app.step(1 / 60);
  const fine = await shot();
  await client.call("render.set_grid", { grid: { plane: "xz", cell: 10 } });
  expect(await shot()).toEqual(fine);
  await app.dispose();
});

test("a Window on the 2D Render Path draws an xy grid", async () => {
  const { app, client } = await start(65, 65);
  app.world.spawn(...camera2d());
  app.step(1 / 60);
  const off = await client.call("render.screenshot", {});
  await client.call("render.set_grid", { grid: { plane: "xy" } });
  await client.call("render.ready", {});
  const on = await client.call("render.screenshot", {});
  expect((await client.call("render.view_info", {})).views[0]?.path).toBe("icicle.2d");
  expect(on.failedPipelines).toBeUndefined();
  expect(on.pixelHash).not.toBe(off.pixelHash);
  await app.dispose();
});

test("a Window without a grid has no grid pass in the Graph Snapshot", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d());
  app.step(1 / 60);
  const features = async () =>
    (await client.call("render.graph_snapshot", {})).passes.map((p) => p.feature);
  expect(await features()).not.toContain("icicle.grid");
  await client.call("render.set_grid", { grid: { plane: "xz" } });
  app.step(1 / 60);
  expect(await features()).toContain("icicle.grid");
  await app.dispose();
});
