import { fileURLToPath } from "node:url";
import {
  AssetSourceKind,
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

test("a VRM's blink Expression closes its eyes on screen, through the Morph Target it binds", async () => {
  const blink = { morphTargetBinds: [{ node: 0, index: 0, weight: 1 }] };
  const files = { "face.vrm": await faceVrm({ blink }) };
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
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const { world, assets } = app;
  const face = world.spawn(
    [SceneInstance, { scene: assets.load("icicle.scene:face.vrm#scene") }],
    [VrmModel, { vrm: assets.load("icicle.vrm:face.vrm#vrm") }],
  );
  world.spawn(...camera3d({ clearColor: [0.42, 0.6, 0.85, 1] }), [
    Transform,
    { translation: [0, 0, 1.4] },
  ]);
  (world.resource(ForwardPlus) as ForwardPlus).lighting = {
    sunDirection: [0.3, 0.5, 1],
    sunColor: [1, 1, 1],
    sky: [0.35, 0.38, 0.45],
    ground: [0.12, 0.1, 0.08],
  };
  const client = createInspectionClient(serveInspection(app));
  const shot = async (blink: number) => {
    vrm.setExpression(world, face, "blink", blink);
    for (let i = 0; i < 3; i++) {
      await assets.settled();
      app.step(1 / 60);
    }
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  const golden = fileURLToPath(new URL("golden/vrm-blink.png", import.meta.url));

  const closed = await shot(1);
  expect((await expectGolden(closed, golden)).status).toMatch(/^(match|updated)$/);
  const open = await shot(0);
  expect(compareImages(open, closed).match).toBe(false);
  expect(compareImages(await shot(1), closed, { threshold: 0, ratio: 0 }).match).toBe(true);
  await app.dispose();
});
