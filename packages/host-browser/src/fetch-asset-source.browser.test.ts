import { AssetKindKind, AssetSourceKind, createApp, definePlugin } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { fetchAssetSource } from "./fetch-asset-source.ts";

// The dev server rewrites a file's `new URL(…, import.meta.url)` to where it serves the file, not a directory's.
const fixtures = new URL(".", new URL("./fixtures/pixel.png", import.meta.url));

test("an App loads a PNG the dev server serves", async () => {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(AssetSourceKind, fetchAssetSource("game.files", fixtures));
      app.add(AssetKindKind, { id: "game.bytes", decode: (bytes: Uint8Array) => bytes });
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const png = app.assets.load("game.bytes:pixel.png");
  await app.assets.settled();
  app.step(0);
  const bytes = app.assets.get(png) as Uint8Array;
  expect([...bytes.subarray(1, 4)].map((c) => String.fromCharCode(c)).join("")).toBe("PNG");
  expect(bytes.length).toBe(70);
});

test("a file the server does not have fails to read, with its status", async () => {
  const source = fetchAssetSource("game.files", fixtures);
  expect(source.write).toBeUndefined();
  await expect(source.read("missing.png")).rejects.toThrow(
    '"missing.png" could not be fetched: 404',
  );
});
