import { Document, WebIO } from "@gltf-transform/core";
import {
  AssetKindKind,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  InspectionPlugin,
  importAsset,
  type MaterialMapper,
  MaterialMapperKind,
  memoryAssetSource,
  SceneInstance,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { MeshRenderer, MeshRendererPlugin, RenderAssetsPlugin } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import { expect, test } from "vitest";
import { gltfImporter } from "./gltf-importer.ts";
import { imageImporter } from "./image-importer.ts";
import { ImportersPlugin } from "./importers-plugin.ts";
import { gltfPbrMapper } from "./material-mappers.ts";

const utf8 = (bytes: Uint8Array) => new TextDecoder().decode(bytes);

test("loading an image imports the same bytes as importing it offline", async () => {
  const files = {
    "a.png": encodePng({ width: 6, height: 3, data: new Uint8Array(6 * 3 * 4).fill(90) }),
    "a.png.import.json": '{ "slices": [{ "name": "a", "rect": [1, 1, 2, 2] }] }',
  };
  const textures = definePlugin({
    name: "icicle.testTextures",
    build: (app) =>
      app
        .add(AssetSourceKind, memoryAssetSource("icicle.testFiles", files))
        .add(AssetKindKind, { id: "icicle.texture", decode: (bytes) => bytes }),
  });
  const app = createApp({ plugins: [ImportersPlugin, textures] });
  await app.start();
  const whole = app.assets.load("icicle.texture:a.png");
  const frame = app.assets.load("icicle.texture:a.png#frame/a");
  await app.assets.settled();
  app.step(0);

  const baked = await importAsset(imageImporter, "a.png", memoryAssetSource("t", files).read);
  expect(app.assets.get(whole)).toEqual(baked.assets[""]);
  expect(app.assets.get(frame)).toEqual(baked.assets["frame/a"]);
});

test("a Plugin that replaces a Material Mapper changes the Materials a glTF imports to", async () => {
  const doc = new Document();
  doc.createMaterial("Red").setBaseColorFactor([1, 0, 0, 1]);
  const files = { "a.gltf": JSON.stringify((await new WebIO().writeJSON(doc)).json) };
  const flat: MaterialMapper = {
    ...gltfPbrMapper,
    map: (m) => ({
      shadingModel: "game.flat@1",
      params: { color: m.pbrMetallicRoughness ?? null },
    }),
  };
  const game = definePlugin({
    name: "icicle.testMaterials",
    requires: [ImportersPlugin],
    build: (app) =>
      app
        .add(AssetSourceKind, memoryAssetSource("icicle.testFiles", files))
        .add(AssetKindKind, { id: "icicle.material", decode: (bytes) => JSON.parse(utf8(bytes)) })
        .replace(MaterialMapperKind, "icicle.gltf.pbr", flat),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const red = app.assets.load("icicle.material:a.gltf#material/Red");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(red)).toEqual({
    shadingModel: "game.flat@1",
    params: { color: { baseColorFactor: [1, 0, 0, 1] } },
  });
});

test("a glTF's #scene spawns under a Scene Instance, its MeshRenderers referring to its Meshes", async () => {
  const doc = new Document();
  const buffer = doc.createBuffer();
  const positions = doc
    .createAccessor()
    .setType("VEC3")
    .setArray(new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]))
    .setBuffer(buffer);
  const mesh = doc
    .createMesh("Tri")
    .addPrimitive(doc.createPrimitive().setAttribute("POSITION", positions));
  doc.createScene().addChild(doc.createNode("Body").setMesh(mesh).setTranslation([1, 0, 0]));
  const files = { "tri.glb": await new WebIO().writeBinary(doc) };
  const game = definePlugin({
    name: "icicle.testScene",
    requires: [ImportersPlugin, MeshRendererPlugin],
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("icicle.testFiles", files)),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const tri = app.world.spawn([
    SceneInstance,
    { scene: app.assets.load("icicle.scene:tri.glb#scene") },
  ]);
  await app.assets.settled();
  app.step(0);
  // The subtree's Meshes start loading once it spawns.
  await app.assets.settled();
  app.step(0);

  const [body] = app.world.children(tri);
  expect(app.world.get(body as Entity, Transform)?.translation).toEqual([1, 0, 0]);
  const renderer = app.world.get(body as Entity, MeshRenderer);
  expect(app.assets.info(renderer?.mesh as number)).toMatchObject({
    ref: "icicle.mesh:tri.glb#mesh/Tri",
    state: "ready",
  });
});

test("asset.file lists a glTF's Assets, #scene first, each of the kind its name begins with", async () => {
  const doc = new Document();
  const positions = doc
    .createAccessor()
    .setType("VEC3")
    .setArray(new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]))
    .setBuffer(doc.createBuffer());
  const mesh = doc
    .createMesh("Tri")
    .addPrimitive(doc.createPrimitive().setAttribute("POSITION", positions));
  doc.createScene().addChild(doc.createNode("Body").setMesh(mesh));
  const files = { "tri.glb": await new WebIO().writeBinary(doc) };
  const game = definePlugin({
    name: "icicle.testScene",
    requires: [InspectionPlugin, ImportersPlugin, RenderAssetsPlugin],
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("icicle.testFiles", files)),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.assets.load("icicle.mesh:tri.glb#mesh/Tri");
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.file", { path: "tri.glb" })).assets).toEqual([
    // The whole file first, so the asset browser shows it; the Mesh requested its Material.
    { path: "tri.glb#scene", kind: "icicle.scene" },
    { path: "tri.glb#material/default", kind: "icicle.material", state: "ready" },
    { path: "tri.glb#mesh/Tri", kind: "icicle.mesh", state: "ready" },
  ]);
  expect(gltfImporter.kindOf?.("vrm")).toBe("icicle.vrm");
  expect(gltfImporter.kindOf?.("texture/0/linear")).toBe("icicle.texture");
});

test("asset.file lists a glTF whose Scene draws no Mesh with its Materials first", async () => {
  const doc = new Document();
  doc.createMaterial("Paint");
  doc.createScene().addChild(doc.createNode("Empty"));
  const files = { "paint.glb": await new WebIO().writeBinary(doc) };
  const game = definePlugin({
    name: "icicle.testScene",
    requires: [InspectionPlugin, ImportersPlugin, RenderAssetsPlugin],
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("icicle.testFiles", files)),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.file", { path: "paint.glb" })).assets).toEqual([
    { path: "paint.glb#material/Paint", kind: "icicle.material" },
    { path: "paint.glb#scene", kind: "icicle.scene" },
  ]);
});
