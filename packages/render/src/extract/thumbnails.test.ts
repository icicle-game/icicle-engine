import {
  type AnyPlugin,
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  replace,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { decodeBakedTexture, encodeBakedTexture } from "../textures/baked-texture.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import type { Rgba } from "./preview.ts";
import { RenderPlugin } from "./render-plugin.ts";
import { ThumbnailerKind } from "./thumbnails.ts";

const red = [255, 0, 0, 255];
const blue = [0, 0, 255, 255];

/** A 4×2 Baked Texture, its left half `left` and its right half `right`. */
const halvesOf = (left: number[], right: number[]) =>
  encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [4, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 4,
    height: 2,
    levels: [new Uint8Array([left, left, right, right, left, left, right, right].flat())],
  });
const halves = halvesOf(red, blue);

/** A GPU-less App of the render Plugins over `halves.texture`, writing images to `written`. */
async function start(...plugins: AnyPlugin[]) {
  const written = new Map<Optional<string>, Rgba>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    async writeImage(path, image) {
      written.set(path, image);
    },
  };
  const files = memoryAssetSource("acme.files", { "halves.texture": halves });
  const Files = definePlugin({
    name: "acme.files",
    register: [files],
  });
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugin, RenderAssetsPlugin, Files, ...plugins],
    host,
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  return { app, client, written };
}

test("render.thumbnail scales a Texture down to fit the size, writes it as a PNG and returns its path and pixel hash", async () => {
  const { app, client, written } = await start();
  app.assets.load("icicle.texture:halves.texture");
  await app.assets.settled();
  app.step(1 / 60);

  const thumbnail = await client.call("render.thumbnail", {
    ref: "icicle.texture:halves.texture",
    size: 2,
    path: "thumb.png",
  });
  expect(thumbnail).toMatchObject({ path: "thumb.png", width: 2, height: 1 });
  expect(thumbnail.pixelHash).toMatch(/^[0-9a-f]{8}$/);
  expect(written.get("thumb.png")).toEqual({
    width: 2,
    height: 1,
    data: new Uint8Array([...red, ...blue]),
  });
  await app.dispose();
});

const ref = "icicle.texture:halves.texture";

test('render.thumbnail with file false writes no file and returns the image inline only; it needs inline "preview"', async () => {
  const { app, client, written } = await start();
  app.assets.load(ref);
  await app.assets.settled();
  app.step(1 / 60);

  const thumbnail = await client.call("render.thumbnail", {
    ref,
    size: 2,
    file: false,
    inline: "preview",
  });
  expect(written.size).toBe(0);
  expect(thumbnail).not.toHaveProperty("path");
  expect(thumbnail.preview).toMatchObject({ width: 2, height: 1 });
  await expect(
    client.call("render.thumbnail", { ref, size: 2, file: false }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params", path: "inline" });
  expect(written.size).toBe(0);
  await app.dispose();
});

test("a Thumbnail is drawn once per generation of the Asset; after a reload it shows the new data", async () => {
  const { app, client } = await start();
  app.assets.load(ref);
  await app.assets.settled();
  app.step(1 / 60);
  const first = await client.call("render.thumbnail", { ref, size: 2 });
  expect(first).not.toHaveProperty("cached");
  const again = await client.call("render.thumbnail", { ref, size: 2 });
  expect(again).toMatchObject({ cached: true, pixelHash: first.pixelHash });
  expect(again.generation).toBe(first.generation);

  const store = app.world.resource(AssetsResource) as AssetStore;
  await store.write("halves.texture", halvesOf(blue, red));
  await app.assets.settled();
  // The old data until the reload takes effect at the start of a Step.
  await expect(client.call("render.thumbnail", { ref, size: 2 })).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: `Asset "${ref}" has a request yet to take effect.`,
  });
  app.step(1 / 60);
  const reloaded = await client.call("render.thumbnail", { ref, size: 2, inline: "preview" });
  expect(reloaded).not.toHaveProperty("cached");
  expect(reloaded.generation).toBe(first.generation + 1);
  expect(reloaded.pixelHash).not.toBe(first.pixelHash);
  expect(reloaded.preview).toMatchObject({ width: 2, height: 1 });
  await app.dispose();
});

test("an Asset not requested, still loading, or of an Asset Kind no Thumbnailer draws has no Thumbnail", async () => {
  const { app, client } = await start();
  await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "ref",
    message: `There is no requested Asset "${ref}".`,
  });
  app.assets.load(ref);
  await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: `Asset "${ref}" is still loading.`,
  });
  await expect(
    client.call("render.thumbnail", { ref: "icicle.mesh:halves.texture" }),
  ).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "ref",
    message: 'There is no Thumbnailer for Asset Kind "icicle.mesh".',
  });
  await expect(client.call("render.thumbnail", { ref, size: 257 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
  });
  await app.dispose();
});

test("a read-only connection draws Thumbnails into the engine's own folder and nowhere else", async () => {
  const { app, written } = await start();
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  const outside = "icicle.texture:#../../../assets/halves";
  app.assets.create(outside, decodeBakedTexture(halves));
  app.assets.load(ref);
  await app.assets.settled();
  app.step(1 / 60);
  await client.call("render.thumbnail", { ref });
  await expect(client.call("render.thumbnail", { ref, path: "a.png" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
  await expect(client.call("render.thumbnail", { ref: outside })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "ref",
  });
  expect([...written.keys()]).toEqual([".icicle/thumbnails/icicle.texture/halves.texture.128.png"]);
  await app.dispose();
});

test("a Plugin replaces the Thumbnailer of an Asset Kind through the Registry", async () => {
  const green = [0, 255, 0, 255];
  const Flat = definePlugin({
    name: "acme.flat",
    register: [
      replace(ThumbnailerKind, "icicle.texture", {
        id: "icicle.texture",
        draw: async () => ({ width: 1, height: 1, data: new Uint8Array(green) }),
      }),
    ],
  });
  const { app, client, written } = await start(Flat);
  app.assets.load(ref);
  await app.assets.settled();
  app.step(1 / 60);
  const { path } = await client.call("render.thumbnail", { ref });
  expect(path).toBe(".icicle/thumbnails/icicle.texture/halves.texture.128.png");
  expect(written.get(path)?.data).toEqual(new Uint8Array(green));
  await app.dispose();
});
