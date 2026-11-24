import {
  AnimationPlayer,
  AnimationPlugin,
  AnimationTarget,
  AssetSourceKind,
  animation,
  createApp,
  definePlugin,
  encodeAnimationClip,
  type JsonObject,
  jsonSchema,
  memoryAssetSource,
  targetId,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderAssetsPlugin } from "../extract/asset-kinds.ts";
import { ToonFace, ToonLight, ToonPlugin } from "../extract/toon-plugin.ts";
import { materialJsonSchema } from "../materials/material.ts";
import { toonShadingModel } from "./shading-models.ts";

/** An App with the toon Plugin and these files mounted, started. */
async function appWith(files: Record<string, string>) {
  const game = definePlugin({
    name: "game",
    requires: [RenderAssetsPlugin, ToonPlugin],
    build: (app) => app.add(AssetSourceKind, memoryAssetSource("game.files", files)),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

const params = () =>
  (materialJsonSchema(toonShadingModel).properties as Record<string, JsonObject>).params
    ?.properties as Record<string, JsonObject>;

const color = { minimum: 0, maximum: 1 };

const texCoord = { default: 0, minimum: 0, maximum: 1 };

// The VRMC_materials_mtoon 1.0 field tables, and the glTF fields MToon reuses, a texture's
// texCoord as `<texture>TexCoord`.
const mtoon: Record<string, JsonObject> = {
  baseColorFactor: { default: [1, 1, 1, 1] },
  baseColorTexture: { default: null },
  baseColorTextureTexCoord: texCoord,
  normalTexture: { default: null },
  normalTextureTexCoord: texCoord,
  normalTextureScale: { default: 1 },
  emissiveFactor: { default: [0, 0, 0] },
  emissiveTexture: { default: null },
  emissiveTextureTexCoord: texCoord,
  shadeColorFactor: { default: [0, 0, 0], items: color },
  shadeMultiplyTexture: { default: null },
  shadeMultiplyTextureTexCoord: texCoord,
  shadingShiftFactor: { default: 0 },
  shadingShiftTexture: { default: null },
  shadingShiftTextureScale: { default: 1 },
  shadingToonyFactor: { default: 0.9, minimum: 0, maximum: 1 },
  giEqualizationFactor: { default: 0.9, minimum: 0, maximum: 1 },
  matcapFactor: { default: [1, 1, 1], items: color },
  matcapTexture: { default: null },
  parametricRimColorFactor: { default: [0, 0, 0], items: color },
  parametricRimFresnelPowerFactor: { default: 5, minimum: 0 },
  parametricRimLiftFactor: { default: 0 },
  rimMultiplyTexture: { default: null },
  rimLightingMixFactor: { default: 1, minimum: 0, maximum: 1 },
  outlineWidthMode: {
    default: "none",
    enum: ["none", "worldCoordinates", "screenCoordinates"],
  },
  outlineWidthFactor: { default: 0, minimum: 0 },
  outlineWidthMultiplyTexture: { default: null },
  outlineColorFactor: { default: [0, 0, 0], items: color },
  outlineLightingMixFactor: { default: 1, minimum: 0, maximum: 1 },
  uvAnimationMaskTexture: { default: null },
  uvAnimationScrollXSpeedFactor: { default: 0 },
  uvAnimationScrollYSpeedFactor: { default: 0 },
  uvAnimationRotationSpeedFactor: { default: 0 },
};

const extensions: Record<string, JsonObject> = {
  rampTexture: { default: null },
  rampRow: { default: 0 },
  receiveShadowFactor: { default: 1, minimum: 0, maximum: 1 },
  vertexColorMode: { default: "ignore", enum: ["ignore", "multiplyBase", "toonControl"] },
  faceShadowTexture: { default: null },
  faceShadowSoftnessFactor: { default: 0, minimum: 0 },
  uvScale: { default: [1, 1] },
  uvOffset: { default: [0, 0] },
};

test("icicle.toon's Material Schema is MToon 1.0 field for field, plus the engine's extensions", () => {
  const schema = params();

  expect(Object.keys(schema).sort()).toEqual(
    [...Object.keys(mtoon), ...Object.keys(extensions)].sort(),
  );
  for (const [name, expected] of Object.entries({ ...mtoon, ...extensions })) {
    expect({ name, ...schema[name] }).toMatchObject({ name, ...expected });
  }
});

test("the JSON Schema marks every param icicle.toon does not evaluate yet", () => {
  const evaluated = [
    "baseColorFactor",
    "baseColorTexture",
    "baseColorTextureTexCoord",
    "emissiveFactor",
    "emissiveTexture",
    "emissiveTextureTexCoord",
    "shadeColorFactor",
    "shadeMultiplyTexture",
    "shadeMultiplyTextureTexCoord",
    "shadingShiftFactor",
    "shadingToonyFactor",
    "receiveShadowFactor",
    "giEqualizationFactor",
    "outlineWidthMode",
    "outlineWidthFactor",
    "outlineColorFactor",
    "outlineLightingMixFactor",
    "uvScale",
    "uvOffset",
  ];
  const schema = params();

  for (const [name, json] of Object.entries(schema)) {
    if (evaluated.includes(name)) {
      expect({ name, ...json }).not.toHaveProperty("x-icicle.evaluated");
    } else {
      expect({ name, ...json }).toMatchObject({
        name,
        description: expect.stringMatching(/Not evaluated yet/),
        "x-icicle": { evaluated: false },
      });
    }
  }
});

test("with the toon Plugin a toon Material loads, warning once about the params it sets that toon does not evaluate", async () => {
  const material = (params: JsonObject) =>
    JSON.stringify({ shadingModel: "icicle.toon@1", params });
  const app = await appWith({
    "skin.material.json": material({ shadeColorFactor: [0.6, 0.4, 0.4], shadingToonyFactor: 0.5 }),
    "hair.material.json": material({
      shadeColorFactor: [0.2, 0.2, 0.5],
      matcapFactor: [1, 1, 1],
      rimLightingMixFactor: 0.5,
      matcapTexture: "icicle.texture:hair-matcap.png",
    }),
  });
  const skin = app.assets.load("icicle.material:skin.material.json");
  const hair = app.assets.load("icicle.material:hair.material.json");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.info(skin)).toMatchObject({ state: "ready" });
  expect(app.assets.info(skin)).not.toHaveProperty("warnings");
  expect(app.assets.get(skin)).toMatchObject({
    shadingModel: "icicle.toon",
    params: {
      shadeColorFactor: [0.6, 0.4, 0.4],
      shadingToonyFactor: 0.5,
      giEqualizationFactor: 0.9,
    },
  });
  expect(app.assets.info(hair)).toMatchObject({
    state: "ready",
    warnings: [
      "icicle.toon@2 does not evaluate params.matcapTexture, params.rimLightingMixFactor yet; they are kept but change nothing.",
    ],
  });
});

test("ToonFace refers to its head Joint by Entity, and ToonLight's fields are animatable, its weight from 0 to 1", async () => {
  const app = await appWith({});
  const head = app.world.spawn();
  const face = app.world.spawn([ToonFace, { head }]);

  expect(app.world.get(face, ToonFace)).toEqual({ head, forward: [0, 0, 1], right: [-1, 0, 0] });
  expect(jsonSchema(ToonLight).properties).toMatchObject({
    direction: { default: [0, 1, 0], "x-icicle": { animatable: true } },
    weight: {
      default: 0,
      minimum: 0,
      maximum: 1,
      "x-icicle": { animatable: true, slider: { min: 0, max: 1 } },
    },
  });
});

test("an Animation Clip drives ToonLight's direction and weight by Property Path, e.g. per shot", async () => {
  const shot = encodeAnimationClip({
    channels: [
      {
        target: targetId("Hero"),
        path: "icicle.ToonLight.direction",
        times: [0, 1],
        values: [0, 1, 0, 1, 0, 0],
      },
      { target: targetId("Hero"), path: "icicle.ToonLight.weight", times: [0, 1], values: [0, 1] },
    ],
  });
  const game = definePlugin({
    name: "game",
    requires: [AnimationPlugin, ToonPlugin],
    build: (app) =>
      app.add(AssetSourceKind, memoryAssetSource("game.files", { "shot.clip": shot })),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const hero = app.world.spawn([ToonLight], [AnimationTarget, { id: targetId("Hero") }]);
  app.world.insert(hero, AnimationPlayer);
  animation.play(app.world, hero, "icicle.animationClip:shot.clip");
  await app.assets.settled();

  app.step(0.5);
  expect(app.world.get(hero, ToonLight)).toEqual({ direction: [0.5, 0.5, 0], weight: 0.5 });
});

test("a toon Material takes part in the outline pass only with an outline width mode and a width above 0", () => {
  const takesPart = (mode: string, width: number, pass = "icicle.outline") =>
    toonShadingModel.participates?.(pass, { outlineWidthMode: mode, outlineWidthFactor: width });

  expect(takesPart("screenCoordinates", 0.01)).toBe(true);
  expect(takesPart("worldCoordinates", 0.002)).toBe(true);
  expect(takesPart("none", 0.01)).toBe(false);
  expect(takesPart("screenCoordinates", 0)).toBe(false);
  expect(takesPart("none", 0, "icicle.opaque")).toBe(true);
});
