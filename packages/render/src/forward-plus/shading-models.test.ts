import { AssetSourceKind, createApp, definePlugin, memoryAssetSource } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { RenderAssetsPlugin } from "../extract/asset-kinds.ts";
import { ForwardPlusPlugin } from "../extract/forward-plus-plugin.ts";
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
    "red.material.json": JSON.stringify({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0, 0, 1], roughnessFactor: 0.5 },
      renderState,
    }),
  });
  const acme = definePlugin({
    name: "acme",
    requires: [RenderAssetsPlugin, ForwardPlusPlugin],
    build(app) {
      app.add(AssetSourceKind, files);
    },
  });
  const app = createApp({ plugins: [acme] });
  await app.start();
  const red = app.assets.load("icicle.material:red.material.json");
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
