import {
  type AppMode,
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  tomlText,
  VrmModel,
  vrm,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { Material } from "../materials/material.ts";
import { VrmMaterialsPlugin } from "./vrm-materials.ts";

const skin = "icicle.material:skin.material.toml";
const happy = {
  materialColorBinds: [
    { material: 0, type: "color", targetValue: [0, 0, 0, 1] },
    { material: 0, type: "emissionColor", targetValue: [1, 0.5, 0, 9] },
    // icicle.pbr has no shade color, so this bind is unused.
    { material: 0, type: "shadeColor", targetValue: [1, 1, 1, 1] },
  ],
};
// Binary, so any weight over 0.5 counts as 1.
const angry = {
  isBinary: true,
  materialColorBinds: [{ material: 0, type: "color", targetValue: [1, 1, 1, 1] }],
};
const eyes = "icicle.material:eyes.material.toml";
const surprised = {
  textureTransformBinds: [
    { material: 0, scale: [2, 1], offset: [0.5, 0] },
    { material: 1, scale: [2, 1], offset: [0.5, 0] },
  ],
};
const sad = { textureTransformBinds: [{ material: 0, scale: [1, 3], offset: [0, -0.25] }] };

async function started(mode: AppMode = "play", more: Record<string, string> = {}) {
  const files = {
    "face.vrm": JSON.stringify({
      VRMC_vrm: {
        specVersion: "1.0",
        expressions: { preset: { happy, angry, surprised, sad } },
      },
      nodes: [],
      materials: [skin, eyes],
    }),
    "skin.material.toml": tomlText({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0.8, 0.6, 1] },
    }),
    "eyes.material.toml": tomlText({
      shadingModel: "icicle.pbr@2",
      params: { uvScale: [4, 4], uvOffset: [0.5, 0.5] },
    }),
    ...more,
  };
  const Files = definePlugin({
    name: "acme.files",
    register: [memoryAssetSource("acme.files", files)],
  });
  const app = createApp({ plugins: [VrmMaterialsPlugin, InspectionPlugin, Files], mode });
  await app.start();
  const root = app.world.spawn([VrmModel, { vrm: app.assets.load("icicle.vrm:face.vrm") }]);
  app.assets.load(skin);
  app.assets.load(eyes);
  await app.assets.settled();
  app.step(0);
  return { app, root, assets: app.world.resource(AssetsResource) as AssetStore };
}

const rounded = (v: unknown) => (v as number[]).map((x) => Math.round(x * 1e6) / 1e6);

test("a VRM root's clone of a Material moves each bound color from the Material's by every Expression's weight, summed", async () => {
  const { app, root, assets } = await started();
  const clone = `icicle.material:#vrm/${root}/skin.material.toml`;
  // No Expression moves the skin yet, so nothing is cloned.
  expect(assets.lookup(clone)).toBeUndefined();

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

test("a VRM root's clone of a Material moves its UV scale and offset from the Material's by every Expression's weight, summed", async () => {
  const { app, root, assets } = await started();
  const clone = (of: string) => `icicle.material:#vrm/${root}/${of}.material.toml`;
  const params = (of: string) => (assets.get(assets.load(clone(of))) as Material).params;
  const uv = (of: string) => [rounded(params(of).uvScale), rounded(params(of).uvOffset)];

  vrm.setExpression(app.world, root, "surprised", 0);
  app.step(0);
  app.step(0);
  // At weight 0 nothing moves, so nothing is cloned.
  expect(assets.lookup(clone("skin"))).toBeUndefined();

  vrm.setExpression(app.world, root, "surprised", 0.5);
  app.step(0);
  app.step(0);
  // The skin starts from the neutral transform its version 1 JSON migrated to.
  expect(uv("skin")).toEqual([
    [1.5, 1],
    [0.25, 0],
  ]);
  // (2 - 4, 1 - 4) × 0.5 + 4 and (0.5 - 0.5, 0 - 0.5) × 0.5 + 0.5: from the eyes' own transform.
  expect(uv("eyes")).toEqual([
    [3, 2.5],
    [0.5, 0.25],
  ]);

  vrm.setExpression(app.world, root, "sad", 1);
  app.step(0);
  expect(uv("skin")).toEqual([
    [1.5, 3],
    [0.25, -0.25],
  ]);

  vrm.setExpression(app.world, root, "surprised", 1);
  vrm.setExpression(app.world, root, "sad", 0);
  vrm.setExpression(app.world, root, "happy", 1);
  app.step(0);
  // A Material both color and texture transform binds move has one clone with both.
  expect(uv("skin")).toEqual([
    [2, 1],
    [0.5, 0],
  ]);
  expect(rounded(params("skin").baseColorFactor)).toEqual([0, 0, 0, 1]);
  expect(uv("eyes")).toEqual([
    [2, 1],
    [0.5, 0],
  ]);
  expect((assets.get(assets.load(skin)) as Material).params).toMatchObject({
    baseColorFactor: [1, 0.8, 0.6, 1],
    uvScale: [1, 1],
    uvOffset: [0, 0],
  });
  expect((assets.get(assets.load(eyes)) as Material).params).toMatchObject({
    uvScale: [4, 4],
    uvOffset: [0.5, 0.5],
  });
});

test("blending leaves a released Material released, and requests none nothing else loaded", async () => {
  const { app, root, assets } = await started();
  vrm.setExpression(app.world, root, "happy", 0.5);
  app.step(0);
  app.step(0);
  assets.release(skin);
  app.step(0);
  app.step(0);
  expect(assets.info(assets.lookup(skin) as number)).toMatchObject({
    state: "released",
    pending: false,
  });

  const model = JSON.stringify({
    VRMC_vrm: { specVersion: "1.0", expressions: { preset: { happy } } },
    nodes: [],
    materials: ["icicle.material:other.material.toml"],
  });
  const other = await started("play", { "other.vrm": model, "other.material.toml": "" });
  other.app.world.insert(other.root, VrmModel, {
    vrm: other.app.assets.load("icicle.vrm:other.vrm"),
  });
  await other.assets.settled();
  other.app.step(0);
  other.app.step(0);
  expect(other.assets.lookup("icicle.material:other.material.toml")).toBeUndefined();
});

/** A Scene whose one Entity, Body, draws with the skin. */
const bodyScene = {
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1, "icicle.MeshRenderer": 1 },
  entities: [
    {
      id: "Body",
      components: {
        "icicle.Transform": { translation: [0, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
        "icicle.MeshRenderer": { mesh: null, material: skin },
      },
    },
  ],
};

test("in Edit Mode, an Expression preview has the VRM root's MeshRenderers draw with clones blended by the effective weights, which go back to the Material's params once it ends, and the World Hash never changes", async () => {
  const { app, assets } = await started("edit", { "body.scene.toml": tomlText(bodyScene) });
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "a",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:body.scene.toml" },
          "icicle.vrm.Model": { vrm: "icicle.vrm:face.vrm" },
          // The root is authored, so the preview leaves its own MeshRenderer alone.
          "icicle.MeshRenderer": { mesh: null, material: skin },
        },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const unchanged = async () => ({
    hash: (await client.call("world.hash", {})).hash,
    scene: await client.call("scene.save", {}),
  });
  const before = await unchanged();
  const { entity: root } = await client.call("world.get_components", { entity: "a" });
  const clone = `icicle.material:#vrm/${root}/skin.material.toml`;
  const params = (ref: string) => (assets.get(assets.load(ref)) as Material).params;

  await client.call("vrm.preview_expressions", {
    entity: "a",
    weights: [
      { name: "happy", weight: 0.5 },
      { name: "angry", weight: 0.6 },
      { name: "surprised", weight: 0.5 },
    ],
  });
  app.step(0);
  app.step(0);
  const { components } = await client.call("world.get_components", {
    entity: "a/Body",
    components: ["icicle.MaterialOverrides"],
  });
  const none = Array.from({ length: 7 }, () => null);
  expect(components["icicle.MaterialOverrides"]).toEqual({
    from: [skin, ...none],
    to: [clone, ...none],
  });
  const blended = params(clone);
  // happy at 0.5 and angry, binary, at 1 on base color; surprised at 0.5 on the UV transform.
  expect(rounded(blended.baseColorFactor)).toEqual([0.5, 0.6, 0.7, 1]);
  expect(rounded(blended.emissiveFactor)).toEqual([0.5, 0.25, 0]);
  expect([rounded(blended.uvScale), rounded(blended.uvOffset)]).toEqual([
    [1.5, 1],
    [0.25, 0],
  ]);
  expect(await unchanged()).toEqual(before);

  await client.call("vrm.preview_expressions", { entity: "a", weights: [] });
  app.step(0);
  expect(params(clone)).toEqual(params(skin));
  app.step(0);
  expect(await unchanged()).toEqual(before);
});
