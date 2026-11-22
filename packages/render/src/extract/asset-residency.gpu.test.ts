import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  createApp,
  definePlugin,
  memoryAssetSource,
  Transform,
  vec3f,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { param, texture } from "../materials/material-schema.ts";
import { MaterialTable } from "../materials/material-table.ts";
import { defineShadingModel, ShadingModelKind } from "../materials/shading-model.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { GeometryPool } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { readInstances } from "../test/decode.ts";
import { encodeBakedTexture } from "../textures/baked-texture.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { AssetResidency } from "./asset-residency.ts";
import { MeshExtract, MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";

const flat = defineShadingModel({
  id: "acme.flat",
  version: 1,
  shader: { library: { name: "acme", edition: "2026_pre", modules: {} }, module: "acme::flat" },
  schema: { color: param(vec3f, { max: 1 }), albedo: texture },
});

/** Three Sections, each one triangle, whose default Materials are red, blue and red. */
const crate: BakedMesh = {
  bounds: new Float32Array([0, 0, 0, 2, 4, 4]),
  sections: ["red", "blue", "red"].map((name, i) => ({
    material: `icicle.material:${name}.material.json`,
    firstCluster: i,
    clusterCount: 1,
  })),
  clusters: new Uint32Array([0, 0, 3, 1, 0, 0, 3, 1, 0, 0, 3, 1]),
  clusterBounds: new Float32Array(24),
  clusterVertices: new Uint32Array([0, 1, 2]),
  clusterTriangles: new Uint8Array([0, 1, 2]),
  positions: new Float32Array(9),
  normals: new Float32Array(21),
  attributes: new Uint32Array(9),
};

const files = {
  "crate.mesh": encodeBakedMesh(crate),
  "rust.tex": encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [1, 1],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 1,
    height: 1,
    levels: [new Uint8Array([200, 90, 40, 255])],
  }),
  "red.material.json": JSON.stringify({
    shadingModel: "acme.flat@1",
    params: { color: [1, 0, 0], albedo: "icicle.texture:rust.tex" },
  }),
  "blue.material.json": JSON.stringify({
    shadingModel: "acme.flat@1",
    params: { color: [0, 0, 1], albedo: "icicle.texture:gone.png" },
  }),
};

test("a Mesh's Entities are drawn once it is resident, a Section to a slot, in consecutive slots", async () => {
  const acme = definePlugin({
    name: "acme",
    build(app) {
      app.add(ShadingModelKind, flat).add(AssetSourceKind, memoryAssetSource("acme.files", files));
    },
  });
  const app = createApp({ plugins: [MeshRendererPlugin, acme] });
  await app.start();
  const { world } = app;
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 4, layers: 1 },
    bindGroup: 0,
  });
  const textures = new TextureTable(pages.white);
  const instances = new InstancePool();
  const residency = new AssetResidency({
    session,
    assets: world.resource(AssetsResource) as AssetStore,
    pages,
    textures,
    geometry: new GeometryPool(session),
    materials: new MaterialTable({ models: [flat], passes: [], textures }),
    instances,
  });
  world.insertResource(MeshExtract, residency);

  const mesh = app.assets.load("icicle.mesh:crate.mesh");
  const blue = app.assets.load("icicle.material:blue.material.json");
  const a = world.spawn([MeshRenderer, { mesh }], [Transform, {}]);
  const b = world.spawn([MeshRenderer, { mesh, material: blue }], [Transform, {}]);
  app.step(0);
  expect(instances.slotsOf(a)).toBeUndefined();

  await app.assets.settled();
  app.step(0);
  expect(instances.slotsOf(a)).toEqual({ first: 0, count: 3 });
  expect(instances.slotsOf(b)).toEqual({ first: 3, count: 3 });
  const records = await readInstances(session, instances.upload(session), 6);
  session.device.destroy();

  // Materials take Material Table slots in load order: blue 0, red 1. Material 0 means each Section's own.
  expect(records.map((r) => r.material)).toEqual([1, 0, 1, 0, 0, 0]);
  expect(records.map((r) => r.firstCluster)).toEqual([0, 1, 2, 0, 1, 2]);
  // A texture that fails leaves its Material in effect.
  expect(app.assets.info(app.assets.load("icicle.texture:gone.png")).state).toBe("failed");
  // Uploading drops the CPU copy: the Asset's data is now where it lives on the GPU.
  expect(app.assets.get(mesh)).toMatchObject({ vertexBase: 0 });
  expect(app.assets.get(mesh)).not.toHaveProperty("positions");
  expect(app.assets.get(app.assets.load("icicle.texture:rust.tex"))).toMatchObject({
    group: 8,
    sampler: "nearest-clamp",
  });
});
