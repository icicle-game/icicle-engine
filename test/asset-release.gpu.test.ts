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
  camera3d,
  encodeBakedMesh,
  type GeometryMesh,
  MeshRenderer,
  RenderPlugins,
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

/** The RGBA bytes of one pixel. */
const pixel = (image: RgbaImage, x: number, y: number) => [
  ...image.data.subarray(4 * (y * image.width + x), 4 * (y * image.width + x) + 4),
];

test("a Mesh loaded after another is released reuses its Geometry Pool ranges, and Entities still referring to the released one draw nothing", async () => {
  const { app, shot, settle } = await start();
  const { world, assets } = app;
  const left = {
    translation: [-1.2, 0, 0] as [number, number, number],
    scale: [0.5, 0.5, 0.5] as [number, number, number],
  };
  const right = {
    translation: [1.2, 0, 0] as [number, number, number],
    scale: [0.5, 0.5, 0.5] as [number, number, number],
  };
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
