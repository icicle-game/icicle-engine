import {
  AssetSourceKind,
  assetReferrers,
  createApp,
  definePlugin,
  memoryAssetSource,
  vec3f,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { param, texture } from "../materials/material-schema.ts";
import { defineShadingModel, ShadingModelKind } from "../materials/shading-model.ts";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";

const flat = defineShadingModel({
  id: "acme.flat",
  version: 1,
  shader: { library: { name: "acme", edition: "2026_pre", modules: {} }, module: "acme::flat" },
  schema: { color: param(vec3f, { max: 1 }), albedo: texture },
});

async function appWith(files: Record<string, string | Uint8Array>) {
  const acme = definePlugin({
    name: "acme",
    requires: [RenderAssetsPlugin],
    build(app) {
      app.add(ShadingModelKind, flat).add(AssetSourceKind, memoryAssetSource("acme.files", files));
    },
  });
  const app = createApp({ plugins: [acme] });
  await app.start();
  return app;
}

test("a Material asset is read by its Shading Model's Material Schema and loads its textures with it", async () => {
  const app = await appWith({
    "rusty.material.json": JSON.stringify({
      shadingModel: "acme.flat@1",
      params: { color: [1, 0.5, 0], albedo: "icicle.texture:./rust.png" },
    }),
  });
  const rusty = app.assets.load("icicle.material:rusty.material.json");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.get(rusty)).toEqual({
    shadingModel: "acme.flat",
    params: { color: [1, 0.5, 0], albedo: "icicle.texture:./rust.png" },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: false, additive: false },
    switches: {},
  });
  // The texture was requested as a dependency; its file is missing, which does not fail the Material.
  expect(app.assets.info(rusty + 1)).toMatchObject({
    ref: "icicle.texture:rust.png",
    state: "failed",
  });
});

test("a Material asset that breaks its Material Schema fails with the path of each bad field", async () => {
  const app = await appWith({
    "bad.material.json": JSON.stringify({
      shadingModel: "acme.flat@1",
      params: { color: [1, 0, 2], shine: 1 },
    }),
  });
  const bad = app.assets.load("icicle.material:bad.material.json");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.info(bad)).toMatchObject({ state: "failed" });
  expect(app.assets.info(bad).error).toBe(
    "params.color[2]: must be at most 1, got 2\nparams.shine: is not a field here; expected one of color, albedo",
  );
});

test("a Material refers to the textures it loads, and a Mesh to its Sections' default Materials", async () => {
  const app = await appWith({
    "rusty.material.json": JSON.stringify({
      shadingModel: "acme.flat@1",
      params: { color: [1, 0.5, 0], albedo: "icicle.texture:rust.png" },
    }),
    "crate.mesh": encodeBakedMesh({
      bounds: new Float32Array([0, 0, 0, 1, 1, 0]),
      sections: [
        { material: "icicle.material:rusty.material.json", firstCluster: 0, clusterCount: 1 },
      ],
      clusters: new Uint32Array([0, 0, 3, 1]),
      clusterBounds: new Float32Array([0.5, 0.5, 0, 0.8, 0, 0, 1, 0.5]),
      clusterVertices: new Uint32Array([0, 1, 2]),
      clusterTriangles: new Uint8Array([0, 1, 2]),
      positions: new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]),
      normals: new Float32Array(21).fill(0.5),
      attributes: new Uint32Array([0, 0, 0xffffffff, 0, 0, 0xffffffff, 0, 0, 0xffffffff]),
    }),
  });
  app.assets.load("icicle.mesh:crate.mesh");
  await app.assets.settled();
  app.step(0);

  expect(assetReferrers(app.world, app.assets.load("icicle.texture:rust.png"))).toEqual([
    { asset: "icicle.material:rusty.material.json" },
  ]);
  const rusty = app.assets.load("icicle.material:rusty.material.json");
  expect(assetReferrers(app.world, rusty)).toEqual([{ asset: "icicle.mesh:crate.mesh" }]);
});
