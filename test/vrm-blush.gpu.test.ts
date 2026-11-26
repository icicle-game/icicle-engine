import { fileURLToPath } from "node:url";
import {
  type AppMode,
  AssetSourceKind,
  ChildOf,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneInstance,
  serveInspection,
  Transform,
  VrmModel,
  vrm,
} from "@icicle-engine/core";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import { camera3d, ForwardPlus, RenderPlugins, ToonPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { faceVrm } from "./vrm-face.ts";

/** The left or right half of an image. */
const half = (image: RgbaImage, right: boolean): RgbaImage => {
  const width = image.width / 2;
  const data = new Uint8Array(width * image.height * 4);
  for (let y = 0; y < image.height; y++) {
    const from = (y * image.width + (right ? width : 0)) * 4;
    data.set(image.data.subarray(from, from + width * 4), y * width * 4);
  }
  return { width, height: image.height, data };
};

const golden = fileURLToPath(new URL("golden/vrm-blush.png", import.meta.url));

/** Two instances of a VRM face whose happy Expression blushes its skin, side by side, in a `mode` App. */
async function faces(mode: AppMode) {
  const happy = {
    materialColorBinds: [{ material: 0, type: "color", targetValue: [1, 0.3, 0.35, 1] }],
  };
  const files = { "face.vrm": await faceVrm({ happy }) };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const images = new Map<string, RgbaImage>();
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ToonPlugin, ImportersPlugin, Files],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width: 128, height: 64 } },
    mode,
  });
  await app.start();
  const { world, assets } = app;
  const face = (x: number) =>
    world.spawn(
      [SceneInstance, { scene: assets.load("icicle.scene:face.vrm#scene") }],
      [VrmModel, { vrm: assets.load("icicle.vrm:face.vrm#vrm") }],
      [Transform, { translation: [x, 0, 0] }],
    );
  const [left, right] = [face(-0.55), face(0.55)];
  world.spawn(...camera3d({ clearColor: [0.42, 0.6, 0.85, 1] }), [
    Transform,
    { translation: [0, 0, 1.6] },
  ]);
  (world.resource(ForwardPlus) as ForwardPlus).lighting = {
    sunDirection: [0.3, 0.5, 1],
    sunColor: [1, 1, 1],
    sky: [0.35, 0.38, 0.45],
    ground: [0.12, 0.1, 0.08],
  };
  const client = createInspectionClient(serveInspection(app));
  const steps = async (n: number) => {
    for (let i = 0; i < n; i++) {
      await assets.settled();
      app.step(1 / 60);
    }
  };
  const shot = async () => {
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  return { app, world, assets, client, steps, shot, left, right };
}

test("of two instances of one VRM, the one whose happy Expression blushes its skin turns red on its own clone of the skin Material, released with it", async () => {
  const { app, world, assets, client, steps, shot, left, right } = await faces("play");
  const skin = "icicle.material:face.vrm#material/Skin";
  const clone = `icicle.material:#vrm/${left}/face.vrm/material/Skin`;

  await steps(3);
  const calm = await shot();
  expect(await client.call("world.query", { with: ["icicle.MaterialOverrides"] })).toMatchObject({
    total: 0,
  });

  vrm.setExpression(world, left, "happy", 1);
  // The clone takes effect at the start of the next Step, as a load does; until then the face draws with the shared Material.
  await steps(1);
  expect(compareImages(await shot(), calm, { threshold: 0, ratio: 0 }).match).toBe(true);
  await steps(2);
  const blushing = await shot();
  expect((await expectGolden(blushing, golden)).status).toMatch(/^(match|updated)$/);
  expect(compareImages(half(blushing, false), half(calm, false)).match).toBe(false);
  const still = compareImages(half(blushing, true), half(calm, true), { threshold: 0, ratio: 0 });
  expect(still.match).toBe(true);

  // The clone is an Asset of its own, resident, and what the left face's Entity draws its skin with.
  expect(await client.call("asset.info", { ref: clone })).toMatchObject({
    ref: clone,
    state: "ready",
  });
  expect((await client.call("render.residency", { ref: clone })).assets).toEqual([
    { ref: clone, placement: "resident" },
  ]);
  const { entities } = await client.call("world.query", { with: ["icicle.MaterialOverrides"] });
  expect(entities).toHaveLength(1);
  expect(world.get(entities[0]?.entity as number, ChildOf)?.parent).toBe(left);
  const none = new Array(7).fill(null);
  expect(entities[0]?.components["icicle.MaterialOverrides"]).toEqual({
    from: [skin, ...none],
    to: [clone, ...none],
  });
  // The shared Material is as it was.
  expect(
    (assets.get(assets.load(skin)) as { params: { baseColorFactor: number[] } }).params
      .baseColorFactor,
  ).toEqual([1, 0.82, 0.72, 1]);

  vrm.setExpression(world, left, "happy", 0);
  await steps(3);
  expect(compareImages(await shot(), calm, { threshold: 0, ratio: 0 }).match).toBe(true);

  const { cursor } = await client.call("log.read", {});
  world.despawn(left);
  await steps(2);
  expect(await client.call("asset.info", { ref: clone })).toMatchObject({ state: "released" });
  expect((await client.call("render.residency", { ref: clone })).assets).toEqual([
    { ref: clone, placement: "placeholder" },
  ]);
  expect((await client.call("log.read", { since: cursor })).records).toEqual([]);
  expect(world.alive(right)).toBe(true);
  await app.dispose();
});

test("in Edit Mode, previewing the happy Expression blushes the face as Play Mode draws it, and ending the preview draws it calm again", async () => {
  const { app, client, steps, shot, left } = await faces("edit");
  await steps(3);
  const calm = await shot();

  await client.call("vrm.preview_expressions", {
    entity: left,
    weights: [{ name: "happy", weight: 1 }],
  });
  await steps(3);
  const blushing = await shot();
  expect((await expectGolden(blushing, golden)).status).toBe("match");

  await client.call("vrm.preview_expressions", { entity: left, weights: [] });
  await steps(3);
  expect(compareImages(await shot(), calm, { threshold: 0, ratio: 0 }).match).toBe(true);
  await app.dispose();
});
