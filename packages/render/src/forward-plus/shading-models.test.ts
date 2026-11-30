import {
  type AnyPlugin,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderAssetsPlugin } from "../extract/asset-kinds.ts";
import { ForwardPlusPlugin } from "../extract/forward-plus-plugin.ts";
import { Path2dPlugin } from "../extract/path-2d-plugin.ts";
import { ToonPlugin } from "../extract/toon-plugin.ts";
import { materialJsonSchema, readMaterial } from "../materials/material.ts";
import { pbrShadingModel, toonShadingModel, unlitShadingModel } from "./shading-models.ts";

const models = [pbrShadingModel, unlitShadingModel];
const texture = (n: number) => `icicle.texture:props/panel.glb#texture/${n}`;
const renderState = { alphaMode: "mask", alphaCutoff: 0.25, doubleSided: true };

test("every param the glTF PBR Mapper writes validates against icicle.pbr", () => {
  const params = {
    baseColorFactor: [1, 0, 0, 1],
    baseColorTexture: texture(0),
    baseColorTextureTexCoord: 1,
    normalTexture: texture(1),
    normalTextureTexCoord: 1,
    normalTextureScale: 0.5,
    emissiveFactor: [4, 4, 0],
    emissiveTexture: texture(2),
    emissiveTextureTexCoord: 1,
    metallicFactor: 0.25,
    roughnessFactor: 0.75,
    metallicRoughnessTexture: texture(3),
    metallicRoughnessTextureTexCoord: 1,
    occlusionTexture: texture(4),
    occlusionTextureTexCoord: 1,
    occlusionStrength: 0.5,
  };

  const material = readMaterial({ shadingModel: "icicle.pbr@1", params, renderState }, models);

  expect(material.params).toEqual({ ...params, uvScale: [1, 1], uvOffset: [0, 0] });
  expect(material.renderState).toEqual({ ...renderState, additive: false });
});

test("a glTF unlit material validates against icicle.unlit, and left-out params take glTF's defaults", () => {
  const unlit = readMaterial(
    { shadingModel: "icicle.unlit@1", params: { baseColorTexture: texture(0) }, renderState },
    models,
  );
  const pbr = readMaterial({ shadingModel: "icicle.pbr@1" }, models);

  expect(unlit.params).toEqual({
    baseColorFactor: [1, 1, 1, 1],
    baseColorTexture: texture(0),
    baseColorTextureTexCoord: 0,
    uvScale: [1, 1],
    uvOffset: [0, 0],
  });
  expect(pbr.params).toMatchObject({
    baseColorFactor: [1, 1, 1, 1],
    metallicFactor: 1,
    roughnessFactor: 1,
    normalTextureScale: 1,
    occlusionStrength: 1,
    emissiveFactor: [0, 0, 0],
    baseColorTexture: null,
  });
});

test("with the forward+ Plugin, a Material asset of icicle.pbr loads", async () => {
  const files = memoryAssetSource("acme.files", {
    "red.material.toml": tomlText({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0, 0, 1], roughnessFactor: 0.5 },
      renderState,
    }),
  });
  const acme = definePlugin({
    name: "acme",
    requires: [RenderAssetsPlugin, ForwardPlusPlugin],
    register: [files],
  });
  const app = createApp({ plugins: [acme] });
  await app.start();
  const red = app.assets.load("icicle.material:red.material.toml");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.info(red).state).toBe("ready");
  expect(app.assets.get(red)).toMatchObject({ shadingModel: "icicle.pbr", renderState });
});

test("Material JSON of icicle.pbr, icicle.unlit and icicle.toon at version 1 loads at version 2 with a UV scale and offset that leave every texture as it was", () => {
  const all = [pbrShadingModel, unlitShadingModel, toonShadingModel];
  for (const model of all) {
    const json = { shadingModel: `${model.id}@1`, params: { baseColorFactor: [1, 0, 0, 1] } };
    const schema = materialJsonSchema(model) as {
      properties: { params: { properties: Record<string, unknown> } };
    };

    expect(readMaterial(json, all).params).toMatchObject({
      baseColorFactor: [1, 0, 0, 1],
      uvScale: [1, 1],
      uvOffset: [0, 0],
    });
    expect(schema).toMatchObject({
      title: `${model.id}@2`,
      "x-icicle": { version: 2, migratesFrom: [1] },
    });
    expect(schema.properties.params.properties).toMatchObject({
      uvScale: { type: "array", minItems: 2, default: [1, 1] },
      uvOffset: { type: "array", minItems: 2, default: [0, 0] },
    });
  }
});

const paramsOf = (model: typeof pbrShadingModel): Record<string, unknown> =>
  (materialJsonSchema(model) as { properties: { params: { properties: Record<string, unknown> } } })
    .properties.params.properties;
const linear = { color: { space: "linear", premultiplied: false } };

test("color params carry a linear, straight-alpha color hint beside their range, and unevaluated ones keep both hints", () => {
  expect(paramsOf(pbrShadingModel).baseColorFactor).toMatchObject({
    items: { type: "number", minimum: 0, maximum: 1 },
    "x-icicle": linear,
  });
  expect(paramsOf(pbrShadingModel).emissiveFactor).toMatchObject({
    items: { type: "number", minimum: 0 },
    "x-icicle": linear,
  });
  expect(paramsOf(unlitShadingModel).baseColorFactor).toMatchObject({ "x-icicle": linear });
  for (const name of [
    "baseColorFactor",
    "emissiveFactor",
    "shadeColorFactor",
    "outlineColorFactor",
  ]) {
    expect(paramsOf(toonShadingModel)[name], name).toMatchObject({ "x-icicle": linear });
  }
  for (const name of ["matcapFactor", "parametricRimColorFactor"]) {
    expect(paramsOf(toonShadingModel)[name], name).toMatchObject({
      "x-icicle": { ...linear, evaluated: false },
    });
  }
});

test("every param carries a short title, which an Inspector 320 px wide shows whole", () => {
  const titles = (model: typeof pbrShadingModel) =>
    Object.fromEntries(
      Object.entries(paramsOf(model)).map(([k, v]) => [k, (v as { title?: string }).title]),
    );
  expect(titles(pbrShadingModel)).toEqual({
    baseColorFactor: "Base Color",
    baseColorTexture: "Base Color Map",
    baseColorTextureTexCoord: "Base Color UV",
    metallicFactor: "Metallic",
    roughnessFactor: "Roughness",
    metallicRoughnessTexture: "Metal Rough",
    metallicRoughnessTextureTexCoord: "Metal Rough UV",
    normalTexture: "Normal Map",
    normalTextureTexCoord: "Normal UV",
    normalTextureScale: "Normal Scale",
    occlusionTexture: "Occlusion Map",
    occlusionTextureTexCoord: "Occlusion UV",
    occlusionStrength: "Occlusion",
    emissiveFactor: "Emissive",
    emissiveTexture: "Emissive Map",
    emissiveTextureTexCoord: "Emissive UV",
    uvScale: "UV Scale",
    uvOffset: "UV Offset",
  });
  for (const model of [unlitShadingModel, toonShadingModel]) {
    for (const [key, title] of Object.entries(titles(model))) {
      expect(title, `${model.id} ${key}`).toMatch(/^[A-Z][\w ]{2,15}$/);
    }
  }
  expect(titles(toonShadingModel)).toMatchObject({
    shadeColorFactor: "Shade Color",
    receiveShadowFactor: "Shadow Mix",
    parametricRimFresnelPowerFactor: "Rim Power",
    outlineLightingMixFactor: "Outline Lighting",
  });
});

/** The render.shading_models of a GPU-less App of these Plugins. */
async function shadingModelsOf(...plugins: AnyPlugin[]) {
  const app = createApp({ plugins: [InspectionPlugin, RenderAssetsPlugin, ...plugins] });
  await app.start();
  const result = await createInspectionClient(serveInspection(app)).call(
    "render.shading_models",
    {},
  );
  await app.dispose();
  return result;
}

test("render.shading_models lists each enabled Shading Model with its Material's JSON Schema; a new Material is pbr with forward+", async () => {
  const forwardPlus = await shadingModelsOf(ForwardPlusPlugin, ToonPlugin);
  const ids = forwardPlus.models.map((m) => m.id);
  expect(ids).toEqual(expect.arrayContaining(["icicle.pbr@2", "icicle.unlit@2", "icicle.toon@2"]));
  for (const model of [pbrShadingModel, unlitShadingModel, toonShadingModel]) {
    expect(forwardPlus.models.find((m) => m.id === `${model.id}@2`)?.schema).toEqual(
      materialJsonSchema(model),
    );
  }
  expect(forwardPlus.default).toBe("icicle.pbr@2");

  const path2d = await shadingModelsOf(Path2dPlugin);
  expect(path2d.models.map((m) => m.id)).not.toContain("icicle.toon@2");
  expect(path2d.default).toBe("icicle.unlit@2");
});

test("texture params name the icicle.texture Asset Kind, and unevaluated ones keep both hints", () => {
  expect(paramsOf(pbrShadingModel).baseColorTexture).toMatchObject({
    pattern: "^icicle\\.(texture|image):",
    "x-icicle": { asset: "icicle.texture" },
  });
  expect(paramsOf(toonShadingModel).matcapTexture).toMatchObject({
    "x-icicle": { asset: "icicle.texture", evaluated: false },
  });
});
