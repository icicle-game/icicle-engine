import { Document, WebIO } from "@gltf-transform/core";
import {
  createApp,
  createInspectionClient,
  defineAssetKind,
  definePlugin,
  type Entity,
  InspectionPlugin,
  importAsset,
  type MaterialMapper,
  memoryAssetSource,
  parseToml,
  replace,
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
    "a.png.import.toml": 'slices = [{ name = "a", rect = [1, 1, 2, 2] }]\n',
  };
  const textures = definePlugin({
    name: "icicle.testTextures",
    register: [
      memoryAssetSource("icicle.testFiles", files),
      defineAssetKind({ id: "icicle.texture", decode: (bytes) => bytes }),
    ],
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
    register: [
      memoryAssetSource("icicle.testFiles", files),
      defineAssetKind({ id: "icicle.material", decode: (bytes) => JSON.parse(utf8(bytes)) }),
      replace(gltfPbrMapper, flat),
    ],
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
    register: [memoryAssetSource("icicle.testFiles", files)],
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
    register: [memoryAssetSource("icicle.testFiles", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.assets.load("icicle.mesh:tri.glb#mesh/Tri");
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.file", { path: "tri.glb" })).assets).toEqual([
    // The whole file first, so the asset browser shows it; the Mesh requested its Material.
    { ref: "icicle.scene:tri.glb#scene", path: "tri.glb#scene", kind: "icicle.scene" },
    {
      ref: "icicle.material:tri.glb#material/default",
      path: "tri.glb#material/default",
      kind: "icicle.material",
      state: "ready",
    },
    {
      ref: "icicle.mesh:tri.glb#mesh/Tri",
      path: "tri.glb#mesh/Tri",
      kind: "icicle.mesh",
      state: "ready",
    },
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
    register: [memoryAssetSource("icicle.testFiles", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.file", { path: "paint.glb" })).assets).toEqual([
    {
      ref: "icicle.material:paint.glb#material/Paint",
      path: "paint.glb#material/Paint",
      kind: "icicle.material",
    },
    { ref: "icicle.scene:paint.glb#scene", path: "paint.glb#scene", kind: "icicle.scene" },
  ]);
});

/** A triangle, its Body node drawing the Tri Mesh with the Red Material. */
async function redTriangle(): Promise<Uint8Array> {
  const doc = new Document();
  const positions = doc
    .createAccessor()
    .setType("VEC3")
    .setArray(new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]))
    .setBuffer(doc.createBuffer());
  const red = doc.createMaterial("Red").setBaseColorFactor([1, 0, 0, 1]);
  const mesh = doc
    .createMesh("Tri")
    .addPrimitive(doc.createPrimitive().setAttribute("POSITION", positions).setMaterial(red));
  doc.createScene().addChild(doc.createNode("Body").setMesh(mesh).setTranslation([1, 0, 0]));
  return new WebIO().writeBinary(doc);
}

/** An App over files in memory, which are its Asset Source and its Host's files alike. */
async function extractApp(files: Record<string, Uint8Array | string>) {
  const source = memoryAssetSource("icicle.testFiles", files);
  const game = definePlugin({
    name: "icicle.testExtract",
    requires: [InspectionPlugin, ImportersPlugin, MeshRendererPlugin],
    register: [source],
  });
  const hostFiles = {
    read: source.read,
    write: source.write as NonNullable<typeof source.write>,
    list: async () => [],
  };
  const app = createApp({
    plugins: [game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files: hostFiles },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  return { app, client, text: async (path: string) => utf8(await source.read(path)) };
}

test("extracting a glTF's Material writes canonical TOML that loads to the imported data, and the model imported again draws with it", async () => {
  const { app, client, text } = await extractApp({ "tri.glb": await redTriangle() });
  const result = await client.call("asset.extract", {
    ref: "icicle.material:tri.glb#material/Red",
    to: "materials/red.material.toml",
  });
  const red = (
    await client.call("asset.resolve", { ref: "icicle.material:materials/red.material.toml" })
  ).ref as string;
  expect(result).toEqual({
    path: "materials/red.material.toml",
    rewritten: [],
    settings: { materials: { Red: red } },
  });
  expect(await text("materials/red.material.toml")).toMatch(
    /^id = "[0-9a-z]{10}"\nshadingModel = "icicle\.pbr@1"\n/,
  );
  expect(parseToml(await text("tri.glb.import.toml"))).toMatchObject({ materials: { Red: red } });

  const imported = app.assets.load("icicle.material:tri.glb#material/Red");
  const extracted = app.assets.load("icicle.material:materials/red.material.toml");
  const mesh = app.assets.load("icicle.mesh:tri.glb#mesh/Tri");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.info(extracted).state).toBe("ready");
  expect(app.assets.get(extracted)).toEqual(app.assets.get(imported));
  // The Mesh's Section draws with the extracted file now.
  expect(app.assets.dependsOn(mesh)).toEqual([extracted]);
});

test("a glTF's #scene extracted to a .scene.toml loads to the World the imported Scene makes", async () => {
  const model = await redTriangle();
  const { client, text } = await extractApp({ "tri.glb": model });
  expect(
    await client.call("asset.extract", { ref: "icicle.scene:tri.glb#scene", to: "tri.scene.toml" }),
  ).toEqual({ path: "tri.scene.toml", rewritten: [] });
  expect((await text("tri.scene.toml")).startsWith("{")).toBe(false);
  const loaded = await client.call("scene.load", { path: "tri.scene.toml", mode: "replace" });
  expect(loaded.entities).toHaveLength(1);
  const fromFile = await client.call("world.hash", {});

  const { client: other } = await extractApp({ "tri.glb": model });
  const { read } = memoryAssetSource("t", { "tri.glb": model });
  const imported = await importAsset(gltfImporter, "tri.glb", read, [gltfPbrMapper]);
  const scene = JSON.parse(utf8(imported.assets.scene as Uint8Array));
  await other.call("scene.load", { scene, mode: "replace" });
  expect(fromFile.hash).toBe((await other.call("world.hash", {})).hash);
});
