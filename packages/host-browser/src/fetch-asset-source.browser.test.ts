import {
  AssetKindKind,
  AssetSourceKind,
  createApp,
  definePlugin,
  NotFoundError,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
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

test("a server that answers a missing file with its HTML page fails the read, as for a 404", async () => {
  const page = new Response("<!doctype html>", { headers: { "content-type": "text/html" } });
  const fetching = vi.spyOn(globalThis, "fetch").mockResolvedValue(page);
  try {
    await expect(
      fetchAssetSource("game.files", fixtures).read("hero.glb.import.json"),
    ).rejects.toThrow('"hero.glb.import.json" could not be fetched: the server sent an HTML page');
  } finally {
    fetching.mockRestore();
  }
});

test("a file the server does not have fails to read, with its status", async () => {
  const source = fetchAssetSource("game.files", fixtures);
  expect(source.write).toBeUndefined();
  await expect(source.read("missing.png")).rejects.toThrow(
    '"missing.png" could not be fetched: 404',
  );
});

test("a missing file, or an HTML page in its place, fails to read with a NotFoundError; a server error does not", async () => {
  const source = fetchAssetSource("game.files", fixtures);
  expect(await source.read("missing.png").catch((e) => e)).toBeInstanceOf(NotFoundError);
  const answer = (response: Response) => vi.spyOn(globalThis, "fetch").mockResolvedValue(response);
  const page = answer(
    new Response("<!doctype html>", { headers: { "content-type": "text/html" } }),
  );
  try {
    expect(await source.read("a.png.import.json").catch((e) => e)).toBeInstanceOf(NotFoundError);
  } finally {
    page.mockRestore();
  }
  const broken = answer(new Response("", { status: 500, statusText: "Internal Server Error" }));
  try {
    const failed = await source.read("a.png.import.json").catch((e) => e);
    expect(failed).toMatchObject({
      message: '"a.png.import.json" could not be fetched: 500 Internal Server Error',
    });
    expect(failed).not.toBeInstanceOf(NotFoundError);
  } finally {
    broken.mockRestore();
  }
});
