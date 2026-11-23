import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  asset,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  ResourceKind,
  resource,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { Material } from "../materials/material.ts";
import { MeshRendererPlugin } from "./mesh-renderer.ts";

const Look = resource("acme.Look", 1, { material: asset("icicle.material") });
const skin = "icicle.material:skin.material.json";

async function started() {
  const files = {
    "skin.material.json": JSON.stringify({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0.8, 0.6, 1], baseColorTexture: "icicle.texture:skin.png" },
      renderState: { doubleSided: true },
    }),
  };
  const acme = definePlugin({
    name: "acme",
    requires: [MeshRendererPlugin],
    build: (app) =>
      void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)).add(ResourceKind, Look),
  });
  const app = createApp({ plugins: [InspectionPlugin, acme] });
  await app.start();
  const assets = app.world.resource(AssetsResource) as AssetStore;
  return { app, assets, client: createInspectionClient(serveInspection(app)) };
}

test("scene.save holds an anonymous Material inline as Material JSON, and scene.load gives back its params, Textures and World Hash", async () => {
  const a = await started();
  a.assets.load(skin);
  await a.assets.settled();
  a.app.step(0);
  const base = a.assets.get(a.assets.load(skin)) as Material;
  const blush = { ...base, params: { ...base.params, baseColorFactor: [1, 0.5, 0.5, 1] } };
  a.assets.create("icicle.material:#vrm/7/skin", blush);
  a.app.world.insertResource(Look, { material: a.assets.create("icicle.material:#look", blush) });
  await a.client.call("world.spawn_entity", {
    components: { "icicle.MeshRenderer": { material: "icicle.material:#vrm/7/skin" } },
  });
  const hash = await a.client.call("world.hash");
  const { scene } = await a.client.call("scene.save");
  // Written at the Shading Model's current version, though the source file is at version 1.
  const inline = {
    shadingModel: "icicle.pbr@2",
    params: { baseColorFactor: [1, 0.5, 0.5, 1], baseColorTexture: "icicle.texture:skin.png" },
    renderState: { doubleSided: true },
  };
  expect(scene?.entities.map((e) => e.components["icicle.MeshRenderer"])).toEqual([
    { material: inline },
  ]);
  expect(scene?.resources?.["acme.Look"]).toEqual({ material: inline });

  const b = await started();
  await b.client.call("scene.load", { scene, mode: "replace" });
  expect(await b.client.call("world.hash")).toEqual(hash);
  await b.assets.settled();
  b.app.step(0);
  const loaded = b.app.world.resource(Look).material;
  expect(b.assets.get(loaded)).toEqual(blush);
  const { components } = await b.client.call("world.get_components", {
    entity: (await b.client.call("world.query", { with: ["icicle.MeshRenderer"] })).entities[0]
      ?.entity as number,
  });
  // Equal content loads as one Material.
  expect(components["icicle.MeshRenderer"]).toMatchObject({
    material: b.assets.info(loaded).ref,
  });
  const { referrers } = await b.client.call("asset.referrers", {
    ref: "icicle.texture:skin.png",
  });
  expect(referrers).toContainEqual({ asset: b.assets.info(loaded).ref });

  a.assets.replace(a.assets.load("icicle.material:#vrm/7/skin"), base);
  expect(await a.client.call("world.hash")).not.toEqual(hash);
});
