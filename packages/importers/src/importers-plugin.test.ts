import {
  AssetKindKind,
  AssetSourceKind,
  createApp,
  definePlugin,
  importAsset,
  memoryAssetSource,
} from "@icicle-engine/core";
import { encode as encodePng } from "fast-png";
import { expect, test } from "vitest";
import { imageImporter } from "./image-importer.ts";
import { ImportersPlugin } from "./importers-plugin.ts";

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
