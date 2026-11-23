import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  createApp,
  definePlugin,
  memoryAssetSource,
  VrmModel,
  vrm,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { Material } from "../materials/material.ts";
import { VrmMaterialsPlugin } from "./vrm-materials.ts";

const skin = "icicle.material:skin.material.json";
const happy = {
  materialColorBinds: [
    { material: 0, type: "color", targetValue: [0, 0, 0, 1] },
    { material: 0, type: "emissionColor", targetValue: [1, 0.5, 0, 9] },
    // icicle.pbr has no shade color, so this bind is unused.
    { material: 0, type: "shadeColor", targetValue: [1, 1, 1, 1] },
  ],
};
const angry = { materialColorBinds: [{ material: 0, type: "color", targetValue: [1, 1, 1, 1] }] };

async function started() {
  const files = {
    "face.vrm": JSON.stringify({
      VRMC_vrm: { specVersion: "1.0", expressions: { preset: { happy, angry } } },
      nodes: [],
      materials: [skin],
    }),
    "skin.material.json": JSON.stringify({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0.8, 0.6, 1] },
    }),
  };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const app = createApp({ plugins: [VrmMaterialsPlugin, Files] });
  await app.start();
  const root = app.world.spawn([VrmModel, { vrm: app.assets.load("icicle.vrm:face.vrm") }]);
  app.assets.load(skin);
  await app.assets.settled();
  app.step(0);
  return { app, root, assets: app.world.resource(AssetsResource) as AssetStore };
}

const rounded = (v: unknown) => (v as number[]).map((x) => Math.round(x * 1e6) / 1e6);

test("a VRM root's clone of a Material moves each bound color from the Material's by every Expression's weight, summed", async () => {
  const { app, root, assets } = await started();
  const clone = `icicle.material:#vrm/${root}/skin.material.json`;
  // No Expression moves the skin yet, so nothing is cloned.
  expect(assets.refs()).not.toContain(clone);

  vrm.setExpression(app.world, root, "happy", 0.5);
  vrm.setExpression(app.world, root, "angry", 1);
  app.step(0);
  app.step(0);
  const { params } = assets.get(assets.load(clone)) as Material;
  // (0 - 1, 0 - 0.8, 0 - 0.6) × 0.5 + (1 - 1, 1 - 0.8, 1 - 0.6) × 1 on base color; alpha stays.
  expect(rounded(params.baseColorFactor)).toEqual([0.5, 0.6, 0.7, 1]);
  // The emissive color has 3 components, so the target's 4th is ignored.
  expect(rounded(params.emissiveFactor)).toEqual([0.5, 0.25, 0]);
  expect(params).not.toHaveProperty("shadeColorFactor");

  vrm.setExpression(app.world, root, "angry", 0);
  app.step(0);
  expect(rounded((assets.get(assets.load(clone)) as Material).params.baseColorFactor)).toEqual([
    0.5, 0.4, 0.3, 1,
  ]);
  expect((assets.get(assets.load(skin)) as Material).params.baseColorFactor).toEqual([
    1, 0.8, 0.6, 1,
  ]);
});
