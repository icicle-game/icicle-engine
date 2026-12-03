import { fileURLToPath } from "node:url";
import {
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
import { compareImages, encodePng, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import { camera3d, RenderPlugins, SceneLighting, ToonPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { faceVrm, type SkinTexture } from "./vrm-face.ts";

/** A 256×256 PNG whose texel (x, y) has the color `at` gives it. */
const png = (at: (x: number, y: number) => readonly number[]) => {
  const data = new Uint8Array(256 * 256 * 4);
  for (let y = 0; y < 256; y++) {
    for (let x = 0; x < 256; x++) data.set([...at(x, y), 255], (y * 256 + x) * 4);
  }
  return encodePng({ width: 256, height: 256, data });
};

/** Four quadrants: red, green on top, blue, yellow below, so every shift and stretch shows. */
const quadrants = png((x, y) =>
  y < 128 ? (x < 128 ? [230, 40, 40] : [40, 200, 60]) : x < 128 ? [50, 70, 230] : [240, 220, 40],
);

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

/** `image` mirrored left to right. */
const mirrored = (image: RgbaImage): RgbaImage => {
  const data = new Uint8Array(image.data.length);
  for (let y = 0; y < image.height; y++) {
    for (let x = 0; x < image.width; x++) {
      const from = (y * image.width + x) * 4;
      data.set(image.data.subarray(from, from + 4), (y * image.width + image.width - 1 - x) * 4);
    }
  }
  return { ...image, data };
};

/** Two textured faces, left at x = -0.55 and right at 0.55, lit straight on so they mirror each other. */
async function twoFaces(preset: object, left: SkinTexture, right: SkinTexture) {
  const files = {
    "left.vrm": await faceVrm(preset, left),
    "right.vrm": await faceVrm(preset, right),
  };
  const Files = definePlugin({
    name: "acme.files",
    register: [memoryAssetSource("acme.files", files)],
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
  });
  await app.start();
  const { world, assets } = app;
  const face = (file: string, x: number) =>
    world.spawn(
      [SceneInstance, { scene: assets.load(`icicle.scene:${file}#scene`) }],
      [VrmModel, { vrm: assets.load(`icicle.vrm:${file}#vrm`) }],
      [Transform, { translation: [x, 0, 0] }],
    );
  const roots = [face("left.vrm", -0.55), face("right.vrm", 0.55)] as const;
  world.spawn(...camera3d({ clearColor: [0.42, 0.6, 0.85, 1] }), [
    Transform,
    { translation: [0, 0, 1.6] },
  ]);
  world.insertResource(SceneLighting, {
    sunDirection: [0, 0.5, 1],
    sunColor: [1, 1, 1],
    sky: [0.35, 0.38, 0.45],
    ground: [0.12, 0.1, 0.08],
  });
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
  return { app, roots, client, steps, shot };
}

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

test("of two instances of one VRM, only the one whose Expressions move its skin's texture transform samples the texture elsewhere, by the summed weights", async () => {
  const surprised = {
    textureTransformBinds: [{ material: 0, scale: [2, 1], offset: [0.5, 0] }],
  };
  const sad = { textureTransformBinds: [{ material: 0, scale: [1, 2], offset: [0, 0.5] }] };
  const uv0 = { png: quadrants, texCoord: 0 } as const;
  const { app, roots, client, steps, shot } = await twoFaces({ surprised, sad }, uv0, uv0);
  const [left, right] = roots;
  const skin = "icicle.material:left.vrm#material/Skin";
  await steps(3);
  const shared = app.assets.get(app.assets.load(skin)) as { params: Record<string, unknown> };
  const texture = shared.params.baseColorTexture as string;
  expect(texture).toMatch(/^icicle\.texture:/);
  const textureBefore = await client.call("asset.info", { ref: texture });
  const calm = await shot();

  vrm.setExpression(app.world, left, "surprised", 0);
  await steps(3);
  expect(compareImages(await shot(), calm, { threshold: 0, ratio: 0 }).match).toBe(true);
  expect(await client.call("world.query", { with: ["icicle.MaterialOverrides"] })).toMatchObject({
    total: 0,
  });

  for (const [surprisedWeight, sadWeight, name] of [
    [0.5, 0, "vrm-texture-transform-half"],
    [1, 0, "vrm-texture-transform"],
    [1, 1, "vrm-texture-transform-both"],
  ] as const) {
    vrm.setExpression(app.world, left, "surprised", surprisedWeight);
    vrm.setExpression(app.world, left, "sad", sadWeight);
    await steps(3);
    const moved = await shot();
    // Allow ±4/255 per channel for cross-driver sRGB/filtering rounding while keeping 0.5% ratio.
    expect((await expectGolden(moved, golden(name), { threshold: 4 / 255 })).status).toMatch(
      /^(match|updated)$/,
    );
    expect(compareImages(half(moved, false), half(calm, false)).match).toBe(false);
    const still = compareImages(half(moved, true), half(calm, true), { threshold: 0, ratio: 0 });
    expect(still.match).toBe(true);
  }

  // The shared Material and its texture are as they were.
  expect(app.assets.get(app.assets.load(skin))).toBe(shared);
  expect(shared.params).toMatchObject({ uvScale: [1, 1], uvOffset: [0, 0] });
  expect(await client.call("asset.info", { ref: texture })).toEqual(textureBefore);

  const clone = `icicle.material:#vrm/${left}/left.vrm/material/Skin`;
  app.world.despawn(left);
  await steps(2);
  expect(await client.call("asset.info", { ref: clone })).toMatchObject({ state: "released" });
  expect(app.world.alive(right)).toBe(true);
  await app.dispose();
});

test("a texture transform moves the UV set each texture reads: UV1 here, which mirrors UV0", async () => {
  const surprised = {
    textureTransformBinds: [{ material: 0, scale: [2, 1], offset: [0.5, 0] }],
  };
  const { app, roots, steps, shot } = await twoFaces(
    { surprised },
    { png: quadrants, texCoord: 0 },
    { png: quadrants, texCoord: 1 },
  );
  await steps(3);
  // The right face reads its texture by the mirrored UV1, so the picture mirrors itself.
  const calm = await shot();
  expect(compareImages(mirrored(calm), calm).match).toBe(true);

  for (const root of roots) vrm.setExpression(app.world, root, "surprised", 1);
  await steps(3);
  const moved = await shot();
  expect(compareImages(moved, calm).match).toBe(false);
  expect(compareImages(mirrored(moved), moved).match).toBe(true);
  await app.dispose();
});

test("a texture transform scales the UV gradients with the UV, so a stretched texture reads a coarser mip", async () => {
  // 16-texel squares: averaged to flat gray from mip 5 on, still squares at the mip of an unscaled read.
  const checker = png((x, y) => (((x >> 4) + (y >> 4)) % 2 === 0 ? [255, 255, 255] : [0, 0, 0]));
  const surprised = { textureTransformBinds: [{ material: 0, scale: [8, 8] }] };
  const uv0 = { png: checker, texCoord: 0 } as const;
  const { app, roots, steps, shot } = await twoFaces({ surprised }, uv0, uv0);
  vrm.setExpression(app.world, roots[0], "surprised", 1);
  await steps(3);
  const image = await shot();

  /** The spread of green over a patch of a face below its eyes, around pixel column `cx`. */
  const spread = (cx: number) => {
    const values: number[] = [];
    for (let y = 40; y < 48; y++) {
      for (let x = cx - 8; x < cx + 8; x++)
        values.push(image.data[(y * 128 + x) * 4 + 1] as number);
    }
    const mean = values.reduce((a, b) => a + b, 0) / values.length;
    return Math.sqrt(values.reduce((a, v) => a + (v - mean) ** 2, 0) / values.length);
  };
  // The unmoved right face shows its squares; the stretched left one is nearly flat.
  expect(spread(90)).toBeGreaterThan(40);
  expect(spread(37)).toBeLessThan(8);
  await app.dispose();
});
