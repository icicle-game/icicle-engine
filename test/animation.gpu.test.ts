import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import {
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
} from "@icicle-engine/core";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import { ForwardPlus, Renderer, RenderPlugins, ToonPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { gpuAt } from "./tier-gpu.ts";

const dancer = new URL("../examples/showcase/assets/models/dancer.glb", import.meta.url);
const sway = "icicle.animationClip:dancer.glb#animation/Sway";

/**
 * The showcase's dancer, imported from glTF: a toon figure with outlines, skinned to two Joints
 * and with a Morph Target, posed by its Sway Clip at `times` in turn. Returns a screenshot at each
 * time and the tier the App ran at.
 */
async function dancerShots(gpu: GPU, times: readonly number[]) {
  const files = { "dancer.glb": new Uint8Array(await readFile(dancer)) };
  const Scene = definePlugin({
    name: "acme",
    requires: [RenderPlugins, ToonPlugin, ImportersPlugin],
    build: (app) => app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const images = new Map<string, RgbaImage>();
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width: 96, height: 128 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  (app.world.resource(ForwardPlus) as ForwardPlus).lighting = {
    sunDirection: [0.6, 1, 0.8],
    sunColor: [1.6, 1.55, 1.5],
    sky: [0.32, 0.36, 0.45],
    ground: [0.12, 0.1, 0.08],
  };
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "camera",
        components: {
          "icicle.Camera": { path: "icicle.forwardPlus", clearColor: [0.42, 0.6, 0.85, 1] },
          "icicle.Projection": { kind: "perspective" },
          "icicle.Transform": { translation: [0, 0.8, 3.2] },
        },
      },
      {
        op: "spawn",
        sceneId: "dancer",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:dancer.glb#scene" },
          "icicle.AnimationPlayer": {
            clip: [sway, null, null, null],
            time: [times[0] ?? 0, 0, 0, 0],
            weight: [1, 0, 0, 0],
          },
        },
      },
    ],
  });
  // The Scene Instance spawns its Entities in a Step, and they load their Meshes and Materials.
  for (let i = 0; i < 4; i++) {
    await app.assets.settled();
    app.step(0);
  }
  await client.call("render.ready", {});
  const shots: RgbaImage[] = [];
  for (const time of times) {
    await client.call("world.apply", {
      ops: [
        {
          op: "mutate",
          entity: "dancer",
          components: { "icicle.AnimationPlayer": { time: { 0: time } } },
        },
      ],
    });
    // A Step of no time samples the Clip where it was set.
    app.step(0);
    const { path } = await client.call("render.screenshot", {});
    shots.push(images.get(path) as RgbaImage);
  }
  const tier = app.world.resource(Renderer)?.session.tier;
  await app.dispose();
  return { shots, tier };
}

const golden = fileURLToPath(new URL("golden/animation-dancer.png", import.meta.url));
const exact = { threshold: 0, ratio: 0 };

test("a skinned, morphed, outlined dancer renders as its Golden Image, the same at T1 and forced T0", async () => {
  const t1 = await dancerShots(gpuAt("T1"), [0.5]);
  const t0 = await dancerShots(gpuAt("T0"), [0.5]);

  expect([t1.tier, t0.tier]).toEqual(["T1", "T0"]);
  const [t1Shot, t0Shot] = [t1.shots[0] as RgbaImage, t0.shots[0] as RgbaImage];
  expect(compareImages(t0Shot, t1Shot, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
  expect((await expectGolden(t1Shot, golden)).status).toMatch(/^(match|updated)$/);
});

test("moving the Clip's time changes the image, and moving it back restores it exactly", async () => {
  const { shots } = await dancerShots(gpuAt("T1"), [0.5, 1, 0.5]);
  const [posed, upright, again] = shots as [RgbaImage, RgbaImage, RgbaImage];

  expect(compareImages(upright, posed, exact).match).toBe(false);
  expect(compareImages(again, posed, exact).match).toBe(true);
  expect((await expectGolden(again, golden)).status).toBe("match");
});
