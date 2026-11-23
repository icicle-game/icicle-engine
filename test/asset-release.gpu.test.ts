import { fileURLToPath } from "node:url";
import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera2d,
  camera3d,
  encodeBakedMesh,
  encodeBakedTexture,
  type GeometryMesh,
  MeshRenderer,
  RenderPlugins,
  Sorting,
  Sprite,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { square } from "../packages/render/src/test/forward-plus-scene.ts";

const orange = "icicle.material:orange.material.json";
const section = { material: orange, firstCluster: 0, clusterCount: 1 };
/** A 2 m square, and the triangle of its first three corners: small enough for the square's ranges. */
const quad: BakedMesh = { ...square, sections: [section] };
const triangle: BakedMesh = {
  ...square,
  sections: [section],
  clusters: new Uint32Array([0, 0, 3, 1]),
  clusterVertices: new Uint32Array([0, 1, 2]),
  clusterTriangles: new Uint8Array([0, 1, 2]),
  positions: square.positions.slice(0, 9),
  normals: square.normals.slice(0, 21),
  attributes: square.attributes.slice(0, 9),
};

const json = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const files: Record<string, Uint8Array> = {
  "quad.mesh": encodeBakedMesh(quad),
  "triangle.mesh": encodeBakedMesh(triangle),
  "red.tex": encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [1, 1],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 1,
    height: 1,
    levels: [new Uint8Array([255, 0, 0, 255])],
  }),
  "red.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorTexture: "icicle.texture:red.tex" },
  }),
  "white.material.json": json({ shadingModel: "icicle.unlit@1" }),
  "orange.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorFactor: [1, 0.4, 0, 1] },
  }),
};

interface Started {
  readonly app: App;
  readonly shot: () => Promise<RgbaImage>;
  /** Steps until every requested Asset has taken effect. */
  readonly settle: () => Promise<void>;
}

/** An App of the default render Plugins reading `files`, with a 3D Camera 3 m in front of the origin. */
async function start(): Promise<Started> {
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
    plugins: [InspectionPlugin, RenderPlugins, Files],
    host,
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  app.world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  return {
    app,
    async shot() {
      const { path } = await client.call("render.screenshot", {});
      return images.get(path) as RgbaImage;
    },
    async settle() {
      for (let i = 0; i < 2; i++) {
        await app.assets.settled();
        app.step(1 / 60);
      }
      await client.call("render.ready");
      app.step(1 / 60);
    },
  };
}

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

type Vec3 = [number, number, number];
/** Half-size, left and right of the 3D Camera's view; the left one covers pixel (24, 32). */
const left = { translation: [-1.2, 0, 0] as Vec3, scale: [0.5, 0.5, 0.5] as Vec3 };
const right = { translation: [1.2, 0, 0] as Vec3, scale: [0.5, 0.5, 0.5] as Vec3 };

/** The RGBA bytes of one pixel. */
const pixel = (image: RgbaImage, x: number, y: number) => [
  ...image.data.subarray(4 * (y * image.width + x), 4 * (y * image.width + x) + 4),
];

test("a Mesh loaded after another is released reuses its Geometry Pool ranges, and Entities still referring to the released one draw nothing", async () => {
  const { app, shot, settle } = await start();
  const { world, assets } = app;
  const quadHandle = assets.load("icicle.mesh:quad.mesh");
  world.spawn([MeshRenderer, { mesh: quadHandle }], [Transform, left]);
  await settle();
  const before = await shot();
  const background = pixel(before, 2, 2);
  // The quad shows on the left.
  expect(pixel(before, 24, 32)).not.toEqual(background);
  const was = assets.get(quadHandle) as GeometryMesh;

  assets.release("icicle.mesh:quad.mesh");
  const triangleHandle = assets.load("icicle.mesh:triangle.mesh");
  world.spawn([MeshRenderer, { mesh: triangleHandle }], [Transform, right]);
  await settle();

  const now = assets.get(triangleHandle) as GeometryMesh;
  expect([now.vertexBase, now.sections[0]?.firstCluster]).toEqual([
    was.vertexBase,
    was.sections[0]?.firstCluster,
  ]);
  // The triangle shows on the right only: the Entity still referring to the quad draws nothing.
  const after = await shot();
  expect(pixel(after, 24, 32)).toEqual(background);
  expect((await expectGolden(after, golden("asset-release-mesh"))).status).toMatch(
    /^(match|updated)$/,
  );
  await app.dispose();
});

test("a Texture released while a Material and a Sprite still sample it samples as white, with a warn log counting the Entities that refer to it", async () => {
  const { app, shot, settle } = await start();
  const { world, assets } = app;
  const red = assets.load("icicle.texture:red.tex");
  // Nothing refers to it, so releasing it logs nothing.
  assets.load("icicle.mesh:triangle.mesh");
  const mesh = assets.load("icicle.mesh:quad.mesh");
  // The quad on the left samples the red texture; the one on the right, its white twin, none.
  const quad = (material: string, transform: typeof left) =>
    world.spawn([MeshRenderer, { mesh, material: assets.load(material) }], [Transform, transform]);
  quad("icicle.material:red.material.json", left);
  quad("icicle.material:white.material.json", right);
  world.spawn(...camera2d({ order: 1, clear: "none" }));
  // At the 2D Camera's 100 pixels per meter, the textured Sprite covers pixel (48, 10), the white one (48, 54).
  const sprite = (texture: number, y: number) =>
    world.spawn(
      [Sprite, { texture, size: [0.1, 0.1] }],
      [Transform, { translation: [0, y, 0] }],
      [Sorting, {}],
    );
  sprite(red, 0.22);
  sprite(0, -0.22);
  await settle();
  // Each textured one, then its white twin.
  const samples = (image: RgbaImage) =>
    [
      [24, 32],
      [72, 32],
      [48, 10],
      [48, 54],
    ].map(([x, y]) => pixel(image, x as number, y as number));
  const [quadRed, quadWhite, spriteRed, spriteWhite] = samples(await shot());
  for (const [r = 0, g = 0] of [quadRed, spriteRed] as number[][]) {
    expect([r > 200, g < 60]).toEqual([true, true]);
  }
  const { cursor } = app.log.read();

  assets.release("icicle.mesh:triangle.mesh");
  assets.release("icicle.texture:red.tex");
  await settle();
  const after = samples(await shot());
  expect(after).toEqual([quadWhite, quadWhite, spriteWhite, spriteWhite]);
  const warnings = app.log.read({ since: cursor, level: "warn" }).records;
  expect(warnings.map((r) => [r.source, r.msg, r.data])).toEqual([
    [
      "icicle.assetResidency",
      "icicle.texture:red.tex was released while 1 Entity refers to it.",
      { ref: "icicle.texture:red.tex", referrers: 1 },
    ],
  ]);
  await app.dispose();
});
