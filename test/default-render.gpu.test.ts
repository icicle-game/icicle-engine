import { fileURLToPath } from "node:url";
import { Document, WebIO } from "@gltf-transform/core";
import {
  type App,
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
  Path2dPlugin,
  Renderer,
  RenderFeatureKind,
  RenderPlugins,
  Sorting,
  Sprite,
} from "@icicle-engine/render";
import { expect, test } from "vitest";

/** A 1 m cube with a red PBR material, turned so three faces show, as a glTF binary. */
async function cubeGlb(): Promise<Uint8Array> {
  const doc = new Document();
  const buffer = doc.createBuffer();
  const faces = [
    [1, 0, 0],
    [-1, 0, 0],
    [0, 1, 0],
    [0, -1, 0],
    [0, 0, 1],
    [0, 0, -1],
  ];
  const positions: number[] = [];
  const normals: number[] = [];
  const indices: number[] = [];
  for (const n of faces) {
    // Two axes spanning the face, ordered so its corners wind counter-clockwise seen from outside.
    const axis = n.findIndex((c) => c !== 0);
    const sign = n[axis] as number;
    const u = [0, 0, 0];
    const v = [0, 0, 0];
    u[(axis + 1) % 3] = 1;
    v[(axis + 2) % 3] = sign;
    const first = positions.length / 3;
    for (const [a, b] of [
      [-1, -1],
      [1, -1],
      [1, 1],
      [-1, 1],
    ] as const) {
      positions.push(...n.map((c, i) => 0.5 * (c + a * (u[i] as number) + b * (v[i] as number))));
      normals.push(...n);
    }
    indices.push(first, first + 1, first + 2, first, first + 2, first + 3);
  }
  const accessor = (
    type: "VEC3" | "SCALAR",
    array: Float32Array<ArrayBuffer> | Uint16Array<ArrayBuffer>,
  ) => doc.createAccessor().setType(type).setArray(array).setBuffer(buffer);
  const material = doc
    .createMaterial("Red")
    .setBaseColorFactor([0.8, 0.1, 0.08, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.5);
  const primitive = doc
    .createPrimitive()
    .setAttribute("POSITION", accessor("VEC3", new Float32Array(positions)))
    .setAttribute("NORMAL", accessor("VEC3", new Float32Array(normals)))
    .setIndices(accessor("SCALAR", new Uint16Array(indices)))
    .setMaterial(material);
  const half = (angle: number) => [Math.sin(angle / 2), Math.cos(angle / 2)] as const;
  const [sx, cx] = half(Math.PI / 6);
  const [sy, cy] = half(Math.PI / 4);
  // Turned 45° about Y, then tilted 30° about X toward the camera.
  const rotation: [number, number, number, number] = [sx * cy, cx * sy, sx * sy, cx * cy];
  doc
    .createScene()
    .addChild(
      doc
        .createNode("Cube")
        .setMesh(doc.createMesh("Cube").addPrimitive(primitive))
        .setRotation(rotation),
    );
  return new WebIO().writeBinary(doc);
}

interface Started {
  readonly app: App;
  readonly client: InspectionClient;
  readonly shot: () => Promise<RgbaImage>;
}

/** Starts an App of the default render Plugins and the Importers, reading `files`. */
async function start(
  files: Readonly<Record<string, Uint8Array>>,
  plugins: readonly PluginRef[] = [],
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
    plugins: [InspectionPlugin, RenderPlugins, ImportersPlugin, Files, ...plugins],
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
  const result = await expectGolden(image, golden(name), { threshold: 0.05, ratio: 0.005 });
  expect(result.status).toMatch(/match|updated/);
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
  const { textures } = world.resource(Renderer) as Renderer;
  sprite([0.25, -0.1], { texture: textures.handleOf(assets.info(texture).ref), size: [0.4, 0.2] });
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
  const { textures } = world.resource(Renderer) as Renderer;
  // At 100 pixels per meter on the 96x64 window, the origin is pixel (48, 32) and +y is up.
  const sprite = (name: string, order: number, at: [number, number], values: Partial<Sprite>) =>
    world.spawn(
      [SceneId, name],
      [Sprite, values],
      [Transform, { translation: [...at, 0] }],
      [Sorting, { order }],
    );
  sprite("back", 0, [-0.2, -0.05], { color: [0.9, 0.8, 0.1, 1], size: [0.3, 0.3] });
  sprite("front", 1, [0, 0.1], { color: [0.1, 0.3, 0.9, 1], size: [0.3, 0.3] });
  sprite("half", 2, [-0.15, -0.15], {
    texture: textures.handleOf(assets.info(texture).ref),
    size: [0.4, 0.1],
  });
  app.step(1 / 60);
  await client.call("render.ready");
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
