import { Document, WebIO } from "@gltf-transform/core";
import {
  AssetKindKind,
  AssetSourceKind,
  createApp,
  definePlugin,
  importAsset,
  type MaterialMapper,
  MaterialMapperKind,
  memoryAssetSource,
} from "@icicle-engine/core";
import { encode as encodePng } from "fast-png";
import { expect, test } from "vitest";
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
