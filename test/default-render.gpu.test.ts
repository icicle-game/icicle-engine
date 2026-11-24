import { fileURLToPath } from "node:url";
import {
  type App,
  AssetKindKind,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  type Host,
  type InspectionClient,
  InspectionPlugin,
  memoryAssetSource,
  type PluginRef,
  SceneId,
  SceneInstance,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import type { RenderFeature } from "@icicle-engine/gpu";
import { encodePng, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  Camera,
  camera2d,
  camera3d,
  ForwardPlusPlugin,
  MaterialAssetKind,
  MeshAssetKind,
  Path2dPlugin,
  RenderFeatureKind,
  RenderPlugin,
  RenderPlugins,
  Sorting,
  Sprite,
  Visibility,
} from "@icicle-engine/render";
import { decode } from "fast-png";
import { expect, test } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

interface Started {
  readonly app: App;
  readonly client: InspectionClient;
  readonly shot: () => Promise<RgbaImage>;
}

/** Starts an App of the render `plugins`, the default ones unless given, and the Importers, reading `files`. */
async function start(
  files: Readonly<Record<string, Uint8Array>>,
  plugins: readonly PluginRef[] = [RenderPlugins],
): Promise<Started> {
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
  };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const app = createApp({
    plugins: [InspectionPlugin, ...plugins, ImportersPlugin, Files],
    host,
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  return {
    app,
    client,
    async shot() {
      const { path } = await client.call("render.screenshot", {});
      return images.get(path) as RgbaImage;
    },
  };
}

/** Steps until every requested Asset has loaded and taken effect, including a Scene's subtree. */
async function settle(app: App): Promise<void> {
  for (let i = 0; i < 3; i++) {
    await app.assets.settled();
    app.step(1 / 60);
  }
}

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

const background: [number, number, number, number] = [0.02, 0.02, 0.05, 1];

/** Spawns the cube's Scene Instance and a 3D Camera 3 m in front of it, and returns the Camera. */
function cubeScene({ world, assets }: App): Entity {
  world.spawn([SceneInstance, { scene: assets.load("icicle.scene:cube.glb#scene") }]);
  return world.spawn(...camera3d({ clearColor: background }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
}

async function expectMatch(image: RgbaImage, name: string): Promise<void> {
  const result = await expectGolden(image, golden(name));
  expect(result.status).toMatch(/^(match|updated)$/);
}

test("an App of only the default Plugins renders a glTF #scene seen by a 3D Camera", async () => {
  const { app, shot } = await start({ "cube.glb": await cubeGlb() });
  cubeScene(app);
  await settle(app);

  const image = await shot();
  expect(new Set(image.data).size).toBeGreaterThan(2);
  await expectMatch(image, "default-render-3d");
  await app.dispose();
});

test("render.thumbnail reports the pending Material of a ready glTF Mesh and draws it after the Material takes effect", async () => {
  const ref = "icicle.mesh:cube.glb#mesh/Cube";
  const material = "icicle.material:cube.glb#material/Red";
  const loaded = Promise.withResolvers<void>();
  const DelayMaterial = definePlugin({
    name: "acme.delayMaterial",
    build: (app) =>
      void app.replace(AssetKindKind, MaterialAssetKind.id, {
        ...MaterialAssetKind,
        async decode(bytes, ctx) {
          await loaded.promise;
          return MaterialAssetKind.decode(bytes, ctx);
        },
      }),
  });
  const { app, client } = await start({ "cube.glb": await cubeGlb() }, [
    RenderPlugins,
    DelayMaterial,
  ]);
  try {
    await client.call("asset.load", { ref });
    await expect
      .poll(async () => {
        app.step(0);
        return client.call("asset.info", { ref });
      })
      .toMatchObject({ state: "ready", pending: false });
    const { generation } = await client.call("asset.info", { ref: material });
    await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
      kind: "icicle.thumbnail_pending",
      details: { waitingFor: [{ ref: material, generation }] },
    });

    loaded.resolve();
    await app.assets.settled();
    app.step(0);
    const thumbnail = await client.call("render.thumbnail", { ref, size: 32, inline: "preview" });
    expect(thumbnail).toMatchObject({ width: 32, height: 32 });
    const image = decode(Buffer.from(thumbnail.preview?.base64 as string, "base64"));
    expect(image.data.some((value, i) => i % 4 === 3 && value === 255)).toBe(true);
  } finally {
    loaded.resolve();
    await app.dispose();
  }
});

test("render.thumbnail reports the pending Mesh of a ready glTF #scene, which loaded it, and draws the Scene after it takes effect", async () => {
  const ref = "icicle.scene:cube.glb#scene";
  const mesh = "icicle.mesh:cube.glb#mesh/Cube";
  const loaded = Promise.withResolvers<void>();
  const DelayMesh = definePlugin({
    name: "acme.delayMesh",
    build: (app) =>
      void app.replace(AssetKindKind, MeshAssetKind.id, {
        ...MeshAssetKind,
        async decode(bytes, ctx) {
          await loaded.promise;
          return MeshAssetKind.decode(bytes, ctx);
        },
      }),
  });
  const { app, client } = await start({ "cube.glb": await cubeGlb() }, [RenderPlugins, DelayMesh]);
  try {
    await client.call("asset.load", { ref });
    await expect
      .poll(async () => {
        app.step(0);
        return client.call("asset.info", { ref });
      })
      .toMatchObject({ state: "ready", pending: false });
    const { generation } = await client.call("asset.info", { ref: mesh });
    await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
      kind: "icicle.thumbnail_pending",
      details: { waitingFor: [{ ref: mesh, generation }] },
    });

    loaded.resolve();
    // The Mesh, then the Material it loads.
    for (let i = 0; i < 2; i++) {
      await app.assets.settled();
      app.step(0);
    }
    const thumbnail = await client.call("render.thumbnail", { ref, size: 32, inline: "preview" });
    const image = decode(Buffer.from(thumbnail.preview?.base64 as string, "base64"));
    expect(image.data.some((value, i) => i % 4 === 3 && value === 255)).toBe(true);
  } finally {
    loaded.resolve();
    await app.dispose();
  }
});

test("perf.read counts the 3D instances and the Sprites that Extract hands the GPU", async () => {
  const { app, client } = await start({ "cube.glb": await cubeGlb() });
  cubeScene(app);
  const { world } = app;
  const sprite = () => world.spawn([Sprite, { size: [0.3, 0.3] }], [Transform, {}], [Sorting, {}]);
  const [first] = [sprite(), sprite()];
  await settle(app);
  const counts = async () =>
    (
      await client.call("perf.read", {
        names: ["icicle.render.instances", "icicle.render.sprites"],
      })
    ).counters;
  expect(await counts()).toEqual({ "icicle.render.instances": 1, "icicle.render.sprites": 2 });

  world.despawn(first);
  app.step(1 / 60);
  expect(await counts()).toEqual({ "icicle.render.instances": 1, "icicle.render.sprites": 1 });
  await app.dispose();
});

test("a 2D Camera's textured Sprites draw over the 3D View beneath it, and under it once their orders swap", async () => {
  const [w, k] = [
    [255, 255, 255, 255],
    [40, 40, 200, 255],
  ];
  // A 4x2 checker, which the image Importer packs into an atlas.
  const checker = encodePng({
    width: 4,
    height: 2,
    data: new Uint8Array([w, k, w, k, k, w, k, w].flat()),
  });
  const { app, client, shot } = await start({
    "cube.glb": await cubeGlb(),
    "checker.png": checker,
  });
  const camera3 = cubeScene(app);
  const { world, assets } = app;
  const texture = assets.load("icicle.texture:checker.png");
  const camera2 = world.spawn(...camera2d({ order: 1, clear: "none" }));
  const sprite = (at: [number, number], values: Partial<Sprite>) =>
    world.spawn([Sprite, values], [Transform, { translation: [...at, 0] }], [Sorting, {}]);
  const green = sprite([-0.25, 0.1], { color: [0.2, 0.9, 0.3, 0.6], size: [0.3, 0.3] });
  await settle(app);
  sprite([0.25, -0.1], { texture, size: [0.4, 0.2] });
  // The Graph Snapshot counts the Step's own draws, so that Step runs once its pipelines are ready.
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);

  await expectMatch(await shot(), "default-render-2d-over-3d");
  const { passes } = await client.call("render.graph_snapshot");
  const sprites = passes.find((p) => p.feature === "icicle.transparent2d");
  expect(sprites?.drawBuckets).toEqual({ "icicle.transparent2d/icicle.unlit/opaque": 1 });

  // The green Sprite covers the cube's top left corner at (33, 25); only the cube shows at (40, 45).
  const pickAt = async (x: number, y: number) =>
    (await client.call("render.pick", { x, y }))?.entity ?? null;
  const cube = await pickAt(40, 45);
  expect([cube === null, cube === green]).toEqual([false, false]);
  expect(await pickAt(33, 25)).toBe(green);
  expect(await pickAt(5, 60)).toBeNull();

  world.insert(camera3, Camera, { path: "icicle.forwardPlus", clearColor: background, order: 1 });
  world.insert(camera2, Camera, { path: "icicle.2d", clear: "none", order: 0 });
  app.step(1 / 60);
  // The 3D View clears to an opaque color, so on top it hides the 2D View entirely.
  await expectMatch(await shot(), "default-render-3d");
  expect(await pickAt(33, 25)).toBe(cube);
  await app.dispose();
});

test("an App of only RenderPlugin and Path2dPlugin draws a Scene's Sprites whose texture and Material are Asset Paths", async () => {
  const [w, k] = [
    [255, 255, 255, 255],
    [40, 40, 200, 255],
  ];
  const checker = encodePng({
    width: 2,
    height: 2,
    data: new Uint8Array([w, k, k, w].flat()),
  });
  const json = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
  const sprite = (x: number, material?: string) => ({
    components: {
      "icicle.Sprite": {
        texture: "icicle.texture:checker.png",
        size: [0.4, 0.4],
        ...(material && { material }),
      },
      "icicle.Transform": { translation: [x, 0, 0] },
    },
  });
  const scene = {
    format: "icicle.scene@1",
    components: {
      "icicle.Camera": 1,
      "icicle.Projection": 1,
      "icicle.Sprite": 1,
      "icicle.Transform": 1,
    },
    entities: [
      {
        id: "camera",
        components: {
          "icicle.Camera": { path: "icicle.2d", clearColor: background },
          "icicle.Projection": { kind: "orthographic", near: -1000, far: 1000 },
        },
      },
      { id: "plain", ...sprite(-0.22) },
      { id: "tinted", ...sprite(0.22, "icicle.material:tint.material.json") },
    ],
  };
  const { app, client, shot } = await start(
    {
      "checker.png": checker,
      "tint.material.json": json({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 0.3, 0.1, 1] },
      }),
      "sprites.scene.json": json(scene),
    },
    [RenderPlugin, Path2dPlugin],
  );
  app.world.spawn([SceneInstance, { scene: app.assets.load("icicle.scene:sprites.scene.json") }]);
  await settle(app);

  const plugins = app.registryReport().plugins.map((p) => p.name);
  expect(plugins).toContain("icicle.assetResidency");
  expect(plugins).not.toContain("icicle.forwardPlus");
  await expectMatch(await shot(), "render-2d-scene-assets");

  // A Sprite of size zero takes its texture's: 2 pixels at 100 per meter.
  const texture = app.assets.load("icicle.texture:checker.png");
  const sized = app.world.spawn([Sprite, { texture }], [Transform, {}]);
  app.step(1 / 60);
  expect(await client.call("render.bounds", { entities: [sized] })).toEqual({
    min: [-0.01, -0.01, 0],
    max: [0.01, 0.01, 0],
  });
  await app.dispose();
});

test("render.pick returns the topmost Sprite drawn at a pixel, and none where its texels are transparent", async () => {
  const [clear, solid] = [
    [0, 0, 0, 0],
    [230, 120, 30, 255],
  ];
  // Transparent on the left half, opaque on the right.
  const half = encodePng({
    width: 4,
    height: 1,
    data: new Uint8Array([clear, clear, solid, solid].flat()),
  });
  const { app, client } = await start({ "half.png": half });
  const { world, assets } = app;
  const texture = assets.load("icicle.texture:half.png");
  world.spawn(...camera2d({ clearColor: [0.02, 0.02, 0.05, 1] }));
  await settle(app);
  // At 100 pixels per meter on the 96x64 window, the origin is pixel (48, 32) and +y is up.
  const sprite = (name: string, order: number, at: [number, number], values: Partial<Sprite>) =>
    world.spawn(
      [SceneId, name],
      [Sprite, values],
      [Transform, { translation: [...at, 0] }],
      [Sorting, { order }],
    );
  sprite("back", 0, [-0.2, -0.05], { color: [0.9, 0.8, 0.1, 1], size: [0.3, 0.3] });
  const front = sprite("front", 1, [0, 0.1], { color: [0.1, 0.3, 0.9, 1], size: [0.3, 0.3] });
  sprite("half", 2, [-0.15, -0.15], {
    texture,
    size: [0.4, 0.1],
  });
  app.step(1 / 60);

  const pickAt = async (x: number, y: number) =>
    (await client.call("render.pick", { x, y }))?.sceneId ?? null;
  expect(await pickAt(20, 30)).toBe("back");
  expect(await pickAt(38, 30)).toBe("front");
  expect(await pickAt(50, 20)).toBe("front");
  expect(await pickAt(23, 47)).toBe("back");
  expect(await pickAt(40, 47)).toBe("half");
  expect(await pickAt(48, 47)).toBe("half");
  expect(await pickAt(80, 10)).toBeNull();

  // Hidden, the front Sprite lets the one under it be picked.
  world.insert(front, Visibility, { mode: "hidden" });
  app.step(1 / 60);
  expect(await pickAt(38, 30)).toBe("back");
  expect(await pickAt(50, 20)).toBeNull();
  await app.dispose();
});

/** Publishes a View's `icicle.sceneColor` cleared to `color`, premultiplied, drawing nothing. */
const flat = (id: string, color: readonly number[]): RenderFeature => ({
  id,
  publishes: ["icicle.sceneColor"],
  setup(graph) {
    const scene = graph.createTexture("flat", { format: "rgba16float", clear: [...color] });
    graph.rasterPass("flat", { color: [scene] }, () => {});
    graph.publish("icicle.sceneColor", scene);
  },
});

test("a third-party Plugin replaces and disables forward+ and 2D Render Features through the Registry", async () => {
  const Game = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin, Path2dPlugin],
    build(app) {
      app
        .replace(RenderFeatureKind, "icicle.opaque", flat("acme.opaque", [0.5, 0, 0, 1]))
        // The outline reads the shadow map too.
        .disable(RenderFeatureKind, "icicle.shadow")
        .disable(RenderFeatureKind, "icicle.outline")
        .replace(RenderFeatureKind, "icicle.transparent2d", flat("acme.sprites", [0, 0, 0.25, 0.5]))
        .disable(RenderFeatureKind, "icicle.sprite.cull");
    },
  });
  const { app, client, shot } = await start({ "cube.glb": await cubeGlb() }, [Game]);
  cubeScene(app);
  app.world.spawn(...camera2d({ order: 1, clear: "none", viewport: [0.5, 0, 0.5, 1] }));
  await settle(app);

  const { width, data } = await shot();
  const pixel = (x: number, y: number) => [
    ...data.subarray(4 * (y * width + x), 4 * (y * width + x) + 4),
  ];
  // 0.5 linear is 188 in sRGB; the 2D View's half-transparent 0.25 blue is 137 over half of it.
  expect(pixel(10, 10)).toEqual([188, 0, 0, 255]);
  const [r, g, b, a] = pixel(80, 10) as [number, number, number, number];
  expect([Math.abs(r - 94) <= 1, g, Math.abs(b - 137) <= 1, a]).toEqual([true, 0, true, 255]);
  const { passes } = await client.call("render.graph_snapshot");
  expect(
    passes.some((p) => p.feature === "icicle.shadow" || p.feature === "icicle.sprite.cull"),
  ).toBe(false);
  await app.dispose();
});
