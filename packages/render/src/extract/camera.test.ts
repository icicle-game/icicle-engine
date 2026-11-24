import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  jsonSchema,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import type { RenderPath } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import {
  Camera,
  CameraPlugin,
  camera2d,
  camera3d,
  clipFromWorld,
  extractViews,
  type Projection,
  projectionMatrix,
} from "./camera.ts";

test("a Camera's clear color is a linear, premultiplied RGBA color", () => {
  expect(jsonSchema(Camera).properties).toMatchObject({
    clearColor: { "x-icicle": { color: { space: "linear", premultiplied: true } } },
  });
});

/** Normalized device coordinates of a view-space point under a column-major 4x4 matrix. */
function ndc(m: readonly number[], [x, y, z]: readonly number[]): number[] {
  const at = (row: number) =>
    (m[row] as number) * (x as number) +
    (m[4 + row] as number) * (y as number) +
    (m[8 + row] as number) * (z as number) +
    (m[12 + row] as number);
  const w = at(3);
  return [at(0) / w, at(1) / w, at(2) / w];
}

const expectNdc = (actual: number[], expected: number[]) =>
  expected.forEach((v, i) => {
    expect(actual[i]).toBeCloseTo(v, 6);
  });

const base: Projection = {
  kind: "perspective",
  fovY: Math.PI / 4,
  near: 0.1,
  far: 1000,
  scaling: "pixelsPerUnit",
  pixelsPerUnit: 100,
  height: 10,
  matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
};

test("a perspective projection looks down -Z with near at depth 1 and far at depth 0", () => {
  const m = projectionMatrix({ ...base, fovY: Math.PI / 2, near: 1, far: 3 }, 200, 100);
  expectNdc(ndc(m, [0, 0, -1]), [0, 0, 1]);
  expectNdc(ndc(m, [0, 0, -3]), [0, 0, 0]);
  // A 90 degree vertical field of view on a 2:1 target: the frustum edges at distance 2.
  expectNdc(ndc(m, [4, 2, -2]), [1, 1, 0.25]);
  expectNdc(ndc(m, [-4, -2, -2]), [-1, -1, 0.25]);
});

test("an orthographic projection scaled by pixels per unit shows one texel per pixel at 100", () => {
  const m = projectionMatrix(
    { ...base, kind: "orthographic", near: -10, far: 10, pixelsPerUnit: 100 },
    200,
    100,
  );
  // 200x100 pixels at 100 pixels per meter: 2 m by 1 m around the camera.
  expectNdc(ndc(m, [1, 0.5, 10]), [1, 1, 1]);
  expectNdc(ndc(m, [-1, -0.5, -10]), [-1, -1, 0]);
  expectNdc(ndc(m, [0, 0, 0]), [0, 0, 0.5]);
});

test("an orthographic projection with a fixed height shows that many meters vertically", () => {
  const m = projectionMatrix(
    { ...base, kind: "orthographic", scaling: "fixedHeight", height: 4, near: 0, far: 2 },
    300,
    100,
  );
  expectNdc(ndc(m, [6, 2, -2]), [1, 1, 0]);
  expectNdc(ndc(m, [-6, -2, 0]), [-1, -1, 1]);
});

test("a custom projection is its matrix as given", () => {
  const matrix: Projection["matrix"] = [2, 0, 0, 0, 0, 3, 0, 0, 0, 0, 4, 0, 1, 1, 1, 1];
  expect(projectionMatrix({ ...base, kind: "custom", matrix }, 10, 10)).toEqual(matrix);
});

const path2d: RenderPath = { id: "icicle.2d", features: [] };
const path3d: RenderPath = { id: "icicle.forwardPlus", features: [] };
const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

async function started() {
  const app = createApp({ plugins: [CameraPlugin] });
  await app.start();
  return app;
}

test("Views run image targets first, then by order, then by Entity rank, and report ties", async () => {
  const app = await started();
  const { world } = app;
  const window = texture(200, 100);
  const images = new Map([
    [3, texture(64, 64)],
    [7, texture(32, 32)],
  ]);
  // Spawned bare, then made a Camera: it is stored after `a` but ranks before it.
  const d = world.spawn();
  const a = world.spawn(...camera3d());
  world.insert(d, Camera, { path: "icicle.2d" });
  const b = world.spawn(...camera3d({ order: -1 }));
  const c = world.spawn(...camera3d({ order: 5, target: "image", image: 7 }));
  const e = world.spawn(...camera3d({ order: 9, target: "image", image: 3 }));
  app.step(0);

  const views = extractViews(world, {
    windows: new Map([["main", window]]),
    images,
    paths: [path2d, path3d],
  });
  expect(views.map((v) => v.camera)).toEqual([c, e, b, d, a]);
  expect(views.map((v) => v.target)).toEqual([
    images.get(7),
    images.get(3),
    window,
    window,
    window,
  ]);
  expect(views.map((v) => v.path)).toEqual([path3d, path3d, path3d, path2d, path3d]);
  expect(views.map((v) => v.ties ?? [])).toEqual([[], [], [], [`camera-${a}`], [`camera-${d}`]]);
  expect(views.map((v) => v.id)).toEqual([c, e, b, d, a].map((x) => `camera-${x}`));
});

test("window Cameras render to the main Window, image Views name no Window, and a disabled main leaves window Cameras without a View", async () => {
  const app = await started();
  const { world } = app;
  const [main, b, image] = [texture(200, 100), texture(50, 50), texture(8, 8)];
  const onWindow = world.spawn(...camera3d());
  const onImage = world.spawn(...camera3d({ target: "image", image: 1 }));
  app.step(0);

  const images = new Map([[1, image]]);
  const windows = new Map([
    ["main", main],
    ["b", b],
  ]);
  const both = extractViews(world, { windows, images, paths: [path3d] });
  expect(both.map((v) => [v.camera, v.window, v.target])).toEqual([
    [onImage, undefined, image],
    [onWindow, "main", main],
  ]);

  const withoutMain = extractViews(world, {
    windows: new Map([["b", b]]),
    images,
    paths: [path3d],
  });
  expect(withoutMain.map((v) => v.camera)).toEqual([onImage]);
});

test("a View carries its Camera's viewport in pixels, clear, layers and matrices", async () => {
  const app = await started();
  const { world } = app;
  const overlay = world.spawn(
    ...camera2d({ order: 1, viewport: [0.5, 0, 0.5, 0.5], clear: "none", layers: 6 }),
    [Transform, { translation: [1, 2, 3] }],
  );
  const main = world.spawn(...camera2d({ clearColor: [0.1, 0.2, 0.3, 1] }));
  app.step(0);

  const [first, second] = extractViews(world, {
    windows: new Map([["main", texture(200, 100)]]),
    paths: [path2d],
  });
  expect(first).toMatchObject({
    camera: main,
    order: 0,
    viewport: [0, 0, 200, 100],
    clearColor: [0.1, 0.2, 0.3, 1].map(Math.fround),
    layers: 1,
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
  });
  expect(second).toMatchObject({
    camera: overlay,
    order: 1,
    viewport: [100, 0, 100, 50],
    clearColor: undefined,
    layers: 6,
    transform: [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3],
  });
  // Orthographic at 100 pixels per meter over its own 100x50 viewport: 1 m by 0.5 m, z in ±1000.
  expect(second?.projection).toEqual([2, 0, 0, 0, 0, 4, 0, 0, 0, 0, 1 / 2000, 0, 0, 0, 0.5, 1]);
});

test("a Camera naming an unknown Render Path fails extraction with both names", async () => {
  const app = await started();
  const e = app.world.spawn(...camera3d({ path: "acme.missing" }));
  expect(() =>
    extractViews(app.world, { windows: new Map([["main", texture(4, 4)]]), paths: [path2d] }),
  ).toThrow(`Camera ${e} runs Render Path "acme.missing", which is not registered`);
});

test("clip from world undoes a moved, turned and scaled Camera before projecting", () => {
  // Turned 90 degrees about z, at (5, 0, 0), twice as large: view +x points along world +y.
  const transform = [0, -2, 0, 5, 2, 0, 0, 0, 0, 0, 2, 0];
  const projection = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  const m = clipFromWorld({ projection, transform });
  expectNdc(ndc([...m], [5, 4, 0]), [2, 0, 0]);
  expectNdc(ndc([...m], [3, 0, 6]), [0, 1, 3]);
});

test("a Scene holding a Camera with every field set saves and loads back to the same World Hash", async () => {
  const connect = () =>
    createInspectionClient(
      serveInspection(createApp({ plugins: [InspectionPlugin, CameraPlugin] })),
    );
  const client = connect();
  const camera = {
    order: 2,
    target: "image",
    image: 5,
    viewport: [0.25, 0, 0.5, 1],
    clear: "none",
    clearColor: [0.1, 0.2, 0.3, 0.5],
    layers: 6,
    path: "icicle.forwardPlus",
  };
  const projection = {
    kind: "orthographic",
    fovY: 0.7,
    near: -5,
    far: 50,
    scaling: "fixedHeight",
    pixelsPerUnit: 32,
    height: 4.2,
    matrix: [2, 0, 0, 0, 0, 2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
  };
  await client.call("world.spawn_entity", {
    sceneId: "camera",
    components: { "icicle.Camera": camera, "icicle.Projection": projection },
  });
  const saved = await client.call("world.hash");
  const { scene } = await client.call("scene.save");
  expect(scene?.entities[0]?.components).toMatchObject({
    "icicle.Camera": camera,
    "icicle.Projection": projection,
  });

  const other = connect();
  await other.call("scene.load", { scene, mode: "replace" });
  expect(await other.call("world.hash")).toEqual(saved);
  expect((await other.call("world.get_components", { entity: "camera" })).components).toMatchObject(
    { "icicle.Camera": camera, "icicle.Projection": projection },
  );
});
