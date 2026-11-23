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
  camera2d,
  camera3d,
  encodeBakedMesh,
  ForwardPlus,
  MeshRenderer,
  Renderer,
  RenderPlugins,
  Sprite,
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
  "ground.mesh": encodeBakedMesh(quad("icicle.material:ground.material.json")),
  "ground.material.json": json({
    shadingModel: "icicle.pbr@1",
    params: { metallicFactor: 0 },
  }),
  "caster.mesh": encodeBakedMesh(quad("icicle.material:caster.material.json")),
  "caster.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorTexture: "icicle.image:7" },
    renderState: { alphaMode: "mask" },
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

interface Booted {
  readonly app: App;
  readonly client: InspectionClient;
  /** The window, or with `view`, that View's viewport. */
  readonly shot: (view?: string) => Promise<RgbaImage>;
  readonly settle: () => Promise<void>;
}

/** An App with the default render Plugins and `files`, rendering a 96×64 window. */
async function boot(): Promise<Booted> {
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
  return {
    app,
    client,
    async shot(view) {
      const { path } = await client.call("render.screenshot", view === undefined ? {} : { view });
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

/**
 * A 48×32 image of an orange quad on blue, and a window seeing a quad whose Material samples that
 * image.
 */
async function start(): Promise<Scene> {
  const booted = await boot();
  const { world, assets } = booted.app;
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
  return { ...booted, imageCamera, windowCamera };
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

/** Each distinct RGBA pixel of `image`, as `r,g,b,a`. */
const colors = ({ data }: RgbaImage) =>
  new Set(
    Array.from({ length: data.length / 4 }, (_, i) => data.subarray(4 * i, 4 * i + 4).join()),
  );

test("an image View clears the image each frame, so a translucent clear color leaves nothing of the last frame", async () => {
  const { app, shot, settle } = await boot();
  const { world, assets } = app;
  const camera = world.spawn(
    ...camera3d({
      target: "image",
      image: 7,
      width: 48,
      height: 32,
      clearColor: [0.05, 0.1, 0.4, 0.5],
    }),
    [Transform, { translation: [0, 0, 3] }],
  );
  const orange = world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }],
    [Transform, { translation: [-1, 0.5, 0], scale: [0.4, 0.4, 0.4] }],
  );
  await settle();
  const before = await shot(`camera-${camera}`);
  expect(colors(before).size).toBeGreaterThan(1);

  world.insert(orange, Transform, { translation: [away, 0, 0] });
  app.step(1 / 60);
  // Every pixel is the clear color, as where the quad never was in the frame before.
  const corner = before.data.subarray(before.data.length - 4).join();
  expect([...colors(await shot(`camera-${camera}`))]).toEqual([corner]);
  await app.dispose();
});

test("a View onto an image an earlier View rendered this frame overlays it, and keeps nothing of its own last frame", async () => {
  const { app, shot, settle } = await boot();
  const { world, assets } = app;
  const image = { target: "image", image: 7, width: 48, height: 32 } as const;
  world.spawn(...camera3d({ ...image, clearColor: [0.05, 0.1, 0.4, 0.5] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }],
    [Transform, { translation: [-1, 0.5, 0], scale: [0.4, 0.4, 0.4] }],
  );
  await settle();
  const second = world.spawn(...camera3d({ ...image, order: 1, clearColor: [0, 0, 0, 0] }), [
    Transform,
    { translation: [away, 0, 3] },
  ]);
  app.step(1 / 60);
  // The second View sees nothing yet: the image is the first View's alone.
  const alone = await shot(`camera-${second}`);
  expect(colors(alone).size).toBeGreaterThan(1);

  const orange = world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }],
    [Transform, { translation: [away + 1, -0.5, 0], scale: [0.4, 0.4, 0.4] }],
  );
  await settle();
  expect((await shot(`camera-${second}`)).data).not.toEqual(alone.data);

  world.insert(orange, Transform, { translation: [2 * away, 0, 0] });
  app.step(1 / 60);
  expect((await shot(`camera-${second}`)).data).toEqual(alone.data);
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

test("a Sprite, and a Sprite whose 2D Material does, sample the image another View renders to in the same frame", async () => {
  const { app, client, shot, settle } = await boot();
  const { world, assets } = app;
  // 100 pixels per meter: the window sees 0.96×0.64 m, the image 0.48×0.32 m.
  const windowCamera = world.spawn(...camera2d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    {},
  ]);
  world.spawn(
    ...camera2d({
      target: "image",
      image: 7,
      width: 48,
      height: 32,
      clearColor: [0.1, 0.2, 0.8, 1],
    }),
    [Transform, { translation: [away, 0, 0] }],
  );
  world.spawn(
    [Sprite, { color: [1, 0.4, 0, 1], size: [0.16, 0.16] }],
    [Transform, { translation: [away - 0.12, 0.06, 0] }],
  );
  world.spawn(
    [Sprite, { source: "image", image: 7, size: [0.36, 0.24] }],
    [Transform, { translation: [-0.22, 0, 0] }],
  );
  world.spawn(
    [
      Sprite,
      { material: assets.load("icicle.material:monitor.material.json"), size: [0.36, 0.24] },
    ],
    [Transform, { translation: [0.22, 0, 0] }],
  );
  await settle();

  const golden2d = fileURLToPath(new URL("golden/render-to-texture-2d.png", import.meta.url));
  expect((await expectGolden(await shot(), golden2d)).status).toMatch(/^(match|updated)$/);
  const { passes } = await client.call("render.graph_snapshot");
  const copies = passes.findIndex((p) => p.id === "image-7/copy");
  const samples = passes.findIndex(
    (p) =>
      p.id === `camera-${windowCamera}/sprites` &&
      p.accesses.some((a) => a.resource === "image-7/pages" && a.usage === "sampled"),
  );
  expect(passes[copies]).toMatchObject({ culled: null });
  expect([copies >= 0, copies < samples]).toEqual([true, true]);
  await app.dispose();
});

/**
 * A window looking down at a ground lit from up and to the left, and an alpha-masked quad up and to
 * the left of what the window sees whose shadow falls in it: its Material samples image 7, where an
 * orange quad shows up on nothing in the last frame. With `hidden`, a quad under the ground samples
 * the image too.
 */
async function shadowScene(hidden: boolean) {
  const booted = await boot();
  const { world, assets } = booted.app;
  const far = 1000;
  const forwardPlus = world.resource(ForwardPlus) as ForwardPlus;
  forwardPlus.lighting = { ...forwardPlus.lighting, sunDirection: [-1, 0, 1] };
  world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  world.spawn(
    ...camera3d({ target: "image", image: 7, width: 48, height: 32, clearColor: [0, 0, 0, 0] }),
    [Transform, { translation: [far, 0, 3] }],
  );
  const orange = world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }],
    [Transform, { translation: [far + 100, 0, 0] }],
  );
  world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:ground.mesh") }],
    [Transform, { scale: [3, 3, 3] }],
  );
  world.spawn(
    [MeshRenderer, { mesh: assets.load("icicle.mesh:caster.mesh") }],
    [Transform, { translation: [-2, 0, 1.5], scale: [0.6, 0.6, 0.6] }],
  );
  if (hidden) {
    world.spawn(
      [MeshRenderer, { mesh: assets.load("icicle.mesh:monitor.mesh") }],
      [Transform, { translation: [0, 0, -1] }],
    );
  }
  await booted.settle();
  // The quad comes into the image, and the shadow must show it in the same frame.
  world.insert(orange, Transform, { translation: [far - 1, 0.5, 0], scale: [0.4, 0.4, 0.4] });
  booted.app.step(1 / 60);
  return booted;
}

test("an alpha-masked shadow caster outside the camera frustum casts the image of the same frame", async () => {
  const goldenShadow = fileURLToPath(
    new URL("golden/render-to-texture-shadow.png", import.meta.url),
  );
  const alone = await shadowScene(false);
  expect((await expectGolden(await alone.shot(), goldenShadow)).status).toMatch(
    /^(match|updated)$/,
  );
  await alone.app.dispose();
  // A quad that samples the image from inside the frustum, under the ground, changes nothing.
  const seen = await shadowScene(true);
  expect((await expectGolden(await seen.shot(), goldenShadow)).status).toBe("match");
  await seen.app.dispose();
});
