import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { type BakedTexture, decodeBakedTexture } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import jpeg from "jpeg-js";
import { expect, test } from "vitest";
import { imageImporter } from "./image-importer.ts";

const png = (width: number, height: number, data: Uint8Array, channels = 4) =>
  encodePng({ width, height, data, channels });

async function importImage(
  files: Record<string, Uint8Array | string>,
  path = "a.png",
): Promise<Record<string, BakedTexture>> {
  const { assets } = await importAsset(imageImporter, path, memoryAssetSource("t", files).read);
  return Object.fromEntries(Object.entries(assets).map(([k, v]) => [k, decodeBakedTexture(v)]));
}

test("a PNG imports as RGBA8 with its Pixels Per Unit and anchor", async () => {
  const rgb = new Uint8Array([10, 20, 30, 40, 50, 60, 70, 80, 90, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
  const { "": t } = await importImage({
    "a.png": png(3, 2, rgb, 3),
    "a.png.import.json": '{ "pixelsPerUnit": 32, "anchor": [0, 1] }',
  });
  expect(t).toMatchObject({
    width: 3,
    height: 2,
    sourceSize: [3, 2],
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "linear-clamp",
    pixelsPerUnit: 32,
    anchor: [0, 1],
  });
  expect([...(t?.levels[0] ?? [])]).toEqual([
    ...[10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255],
    ...[1, 2, 3, 255, 4, 5, 6, 255, 7, 8, 9, 255],
  ]);
});

test("a JPEG and a gray-and-alpha PNG import as RGBA8", async () => {
  const solid = new Uint8Array(8 * 4 * 4).fill(200);
  const jpg = jpeg.encode({ width: 8, height: 4, data: solid }, 100).data;
  const { "": fromJpeg } = await importImage({ "a.jpg": jpg }, "a.jpg");
  expect(fromJpeg?.levels[0]?.slice(0, 4)).toEqual(new Uint8Array([200, 200, 200, 255]));

  const gray = png(2, 1, new Uint8Array([7, 9, 7, 9]), 2);
  const { "": fromGray } = await importImage({ "a.png": gray });
  expect(fromGray?.levels[0]).toEqual(new Uint8Array([7, 7, 7, 9, 7, 7, 7, 9]));
});

test.each([
  [256, 256, "wrap", "linear-repeat"],
  [16, 16, "wrap", "linear-repeat"],
  [24, 24, "atlas", "linear-clamp"],
  [32, 16, "atlas", "linear-clamp"],
])("a %i×%i image is placed as %s by default", async (width, height, usage, sampler) => {
  const pixels = new Uint8Array(width * height * 4);
  const { "": t } = await importImage({ "a.png": png(width, height, pixels) });
  expect(t).toMatchObject({ usage, sampler, sourceSize: [width, height] });
});

test.each([
  [16, 16, 256],
  [300, 300, 256],
  [1025, 4, 1024],
  [1600, 4, 2048],
  [4096, 1, 2048],
])("a %i×%i wrap image fills a %i Size Tier with a full mip chain", async (width, height, tier) => {
  const { "": t } = await importImage({
    "a.png": png(width, height, new Uint8Array(width * height * 4)),
    "a.png.import.json": '{ "usage": "wrap" }',
  });
  expect([t?.width, t?.height, t?.sourceSize]).toEqual([tier, tier, [width, height]]);
  expect(t?.levels.map((l) => l.length)).toEqual(
    Array.from({ length: Math.log2(tier) + 1 }, (_, i) => (tier >> i) ** 2 * 4),
  );
});

test("a power-of-two image sampled nearest scales up by whole pixels", async () => {
  const src = Uint8Array.from({ length: 64 * 64 * 4 }, (_, i) => (i * 37) % 251);
  const { "": t } = await importImage({
    "a.png": png(64, 64, src),
    "a.png.import.json": '{ "sampler": "nearest-repeat" }',
  });
  const level = t?.levels[0] as Uint8Array;
  const at = (x: number, y: number, size: number) => (y * size + x) * 4;
  for (const [x, y] of [
    [0, 0],
    [3, 3],
    [4, 0],
    [255, 128],
    [131, 77],
  ] as const) {
    const scaled = level.subarray(at(x, y, 256), at(x, y, 256) + 4);
    const source = src.subarray(at(x >> 2, y >> 2, 64), at(x >> 2, y >> 2, 64) + 4);
    expect(scaled).toEqual(source);
  }
});

test.each([
  ["srgb", 188],
  ["linear", 128],
])("mips of a %s black-and-white checkerboard average to %i", async (colorSpace, mid) => {
  const board = Uint8Array.from({ length: 256 * 256 * 4 }, (_, i) => {
    const p = i >> 2;
    return i % 4 === 3 || ((p % 256) + (p >> 8)) % 2 ? 255 : 0;
  });
  const { "": t } = await importImage({
    "a.png": png(256, 256, board),
    "a.png.import.json": `{ "colorSpace": "${colorSpace}" }`,
  });
  expect(t?.levels[0]).toEqual(board);
  expect(t?.levels).toHaveLength(9);
  for (const level of t?.levels.slice(1) ?? []) {
    expect(new Set(level)).toEqual(new Set([mid, 255]));
    expect(level.subarray(0, 4)).toEqual(new Uint8Array([mid, mid, mid, 255]));
  }
});

// A 4×2 sheet whose pixel at (x, y) has red x and green y.
const sheet = png(
  4,
  2,
  Uint8Array.from({ length: 32 }, (_, i) => [(i >> 2) % 4, i >> 4, 0, 255][i % 4] as number),
);

test("slices become #frame/<name> Textures with their own pixels, anchor and nine-slice margins", async () => {
  const settings = {
    pixelsPerUnit: 16,
    nineSlice: [1, 0, 1, 0],
    slices: [
      { name: "left", rect: [0, 0, 2, 2] },
      { name: "run/1", rect: [2, 1, 2, 1], anchor: [0.5, 0], nineSlice: [1, 0, 0, 0] },
    ],
  };
  const t = await importImage({ "a.png": sheet, "a.png.import.json": JSON.stringify(settings) });
  expect(Object.keys(t)).toEqual(["", "frame/left", "frame/run/1"]);
  expect(t[""]).toMatchObject({ sourceSize: [4, 2], nineSlice: [1, 0, 1, 0] });
  expect(t["frame/left"]).toMatchObject({
    usage: "atlas",
    sourceSize: [2, 2],
    pixelsPerUnit: 16,
    anchor: [0.5, 0.5],
  });
  expect(t["frame/left"]).not.toHaveProperty("nineSlice");
  expect(t["frame/left"]?.levels[0]).toEqual(
    new Uint8Array([0, 0, 0, 255, 1, 0, 0, 255, 0, 1, 0, 255, 1, 1, 0, 255]),
  );
  expect(t["frame/run/1"]).toMatchObject({
    sourceSize: [2, 1],
    anchor: [0.5, 0],
    nineSlice: [1, 0, 0, 0],
  });
  expect(t["frame/run/1"]?.levels[0]).toEqual(new Uint8Array([2, 1, 0, 255, 3, 1, 0, 255]));
});

test.each([
  [{ slices: [{ name: "a", rect: [3, 0, 2, 1] }] }, "slices[0].rect must lie within the 4×2 image"],
  [
    { slices: [{ name: "a", rect: [0, 0, 1.5, 1] }] },
    "slices[0].rect must lie within the 4×2 image",
  ],
  [
    {
      slices: [
        { name: "a", rect: [0, 0, 1, 1] },
        { name: "a", rect: [1, 0, 1, 1] },
      ],
    },
    'slices[1].name "a" is taken',
  ],
  [
    { slices: [{ name: "a#b", rect: [0, 0, 1, 1] }] },
    'slices[0].name "a#b" cannot hold "#", ":" or',
  ],
  [{ slices: [{ rect: [0, 0, 1, 1] }] }, "slices[0].name is required"],
  [{ pixelsPerUnit: 0 }, "pixelsPerUnit must be positive"],
])("Import Settings %j fail with %j", async (settings, message) => {
  await expect(
    importImage({ "a.png": sheet, "a.png.import.json": JSON.stringify(settings) }),
  ).rejects.toThrow(message);
});

test("importing the same files twice gives the same bytes and key", async () => {
  const src = Uint8Array.from({ length: 300 * 200 * 4 }, (_, i) => (i * 7919) % 256);
  const files = {
    "a.png": png(300, 200, src),
    "a.png.import.json":
      '{ "usage": "wrap", "slices": [{ "name": "a", "rect": [10, 10, 50, 40] }] }',
  };
  const run = () => importAsset(imageImporter, "a.png", memoryAssetSource("t", files).read);
  const [first, second] = [await run(), await run()];
  expect(second.key).toBe(first.key);
  expect(Object.keys(second.assets)).toEqual(["", "frame/a"]);
  for (const name of ["", "frame/a"]) expect(second.assets[name]).toEqual(first.assets[name]);
});
