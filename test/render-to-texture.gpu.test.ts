import { fileURLToPath } from "node:url";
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
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  Renderer,
  RenderPlugins,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { square } from "../packages/render/src/test/forward-plus-scene.ts";

const json = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const quad = (material: string): BakedMesh => ({
  ...square,
  sections: [{ material, firstCluster: 0, clusterCount: 1 }],
});
const files: Record<string, Uint8Array> = {
  "orange.mesh": encodeBakedMesh(quad("icicle.material:orange.material.json")),
  "monitor.mesh": encodeBakedMesh(quad("icicle.material:monitor.material.json")),
  "orange.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorFactor: [1, 0.4, 0, 1] },
  }),
  "monitor.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorTexture: "icicle.image:7" },
  }),
};

/** Far enough apart that neither Camera sees what the other looks at. */
const away = 10;

interface Scene {
  readonly app: App;
  readonly client: InspectionClient;
  /** The Camera rendering image 7, the orange quad up and to its left. */
  readonly imageCamera: Entity;
  readonly windowCamera: Entity;
  readonly shot: () => Promise<RgbaImage>;
  readonly settle: () => Promise<void>;
}

/**
 * A 48×32 image of an orange quad on blue, and a window seeing a quad whose Material samples that
 * image.
 */
async function start(): Promise<Scene> {
  const written = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      written.set(path, image);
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
  const { world, assets } = app;
  const windowCamera = world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  const imageCamera = world.spawn(
    ...camera3d({
      target: "image",
      image: 7,
      width: 48,
      height: 32,
      clearColor: [0.1, 0.2, 0.8, 1],
    }),
    [Transform, { translation: [away, 0, 3] }],
  );
  world.spawn([MeshRenderer, { mesh: assets.load("icicle.mesh:monitor.mesh") }], [Transform, {}]);
  world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }],
    [Transform, { translation: [away - 1, 0.5, 0], scale: [0.4, 0.4, 0.4] }],
  );
  return {
    app,
    client,
    imageCamera,
    windowCamera,
    async shot() {
      const { path } = await client.call("render.screenshot", {});
      return written.get(path) as RgbaImage;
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

const golden = fileURLToPath(new URL("golden/render-to-texture.png", import.meta.url));

test("a Material samples the image another View renders to in the same frame", async () => {
  const { app, client, imageCamera, windowCamera, shot, settle } = await start();
  await settle();

  expect((await expectGolden(await shot(), golden)).status).toMatch(/^(match|updated)$/);
  // The copy of the image into its Texture Page runs after the image View renders and before the
  // window View samples it.
  const { passes } = await client.call("render.graph_snapshot");
  const at = (found: (p: (typeof passes)[number]) => boolean) => passes.findIndex(found);
  const renders = passes.findLastIndex((p) =>
    p.accesses.some((a) => a.resource === `camera-${imageCamera}/target` && a.access === "write"),
  );
  const copies = at((p) => p.id === "image-7/copy");
  const samples = at(
    (p) =>
      p.view === `camera-${windowCamera}` &&
      p.accesses.some((a) => a.resource === "image-7/pages" && a.usage === "sampled"),
  );
  expect(passes[copies]).toMatchObject({ culled: null });
  expect(renders).toBeGreaterThanOrEqual(0);
  expect([renders < copies, copies < samples]).toEqual([true, true]);

  // With no Camera rendering it, the image samples as white, like a Texture not loaded.
  app.world.despawn(imageCamera);
  app.step(1 / 60);
  const { data, width } = await shot();
  const center = 4 * (32 * width + 48);
  expect([...data.subarray(center, center + 4)]).toEqual([240, 240, 240, 255]);
  await app.dispose();
});

test("after a device loss the image and the Material sampling it are made again on the new device", async () => {
  const { app, client, shot, settle } = await start();
  await settle();
  const lost = app.world.resource(Renderer) as Renderer;
  lost.session.device.destroy();
  await lost.session.device.lost;
  const generation = () =>
    client.call("render.graph_snapshot").then(
      (s) => s.generation,
      () => 0,
    );
  for (let i = 0; i < 200 && (await generation()) !== 2; i++) {
    app.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  await settle();
  expect(await generation()).toBe(2);
  expect((await expectGolden(await shot(), golden)).status).toBe("match");
  await app.dispose();
});

test("a View sampling the image it renders to, or one a later View renders to, fails the frame naming both", async () => {
  const { app, imageCamera, settle } = await start();
  await settle();
  const handle = (app.world.resource(Renderer) as Renderer).textures.handleOf("icicle.image:7");
  // Image 8 sees the monitor too, but its Camera comes before image 7's.
  const before = app.world.spawn(...camera3d({ target: "image", image: 8, order: -1 }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  expect(() => app.step(1 / 60)).toThrow(
    `View "camera-${before}" samples image 7 (Texture Handle ${handle}) before View "camera-${imageCamera}" renders it; give Camera ${imageCamera} a lower order than Camera ${before}.`,
  );
  app.world.despawn(before);
  app.world.insert(imageCamera, Transform, { translation: [0, 0, 3] });
  expect(() => app.step(1 / 60)).toThrow(
    `View "camera-${imageCamera}" samples image 7 (Texture Handle ${handle}), which it renders to.`,
  );
  await app.dispose();
});
