import { importAsset, memoryAssetSource, tomlText } from "@icicle-engine/core";
import { type BakedTexture, decodeBakedTexture } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import jpeg from "jpeg-js";
import { expect, test } from "vitest";
import { png as rawPng } from "./corpus.fixture.ts";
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
    "a.png.import": "pixelsPerUnit = 32\nanchor = [0, 1]\n",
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
  [1, [0b10110000], [255, 0, 255, 255, 0]],
  [2, [0b00011011, 0b01000000], [0, 85, 170, 255, 85]],
  [4, [0x01, 0x8f, 0x70], [0, 17, 136, 255, 119]],
])("a PNG of %i-bit gray imports its full range of grays", async (depth, row, grays) => {
  const rows = Uint8Array.from([0, ...row]);
  const bytes = await rawPng({ width: 5, height: 1, type: 0, depth, rows });
  const { "": t } = await importImage({ "a.png": bytes });
  expect([...(t?.levels[0] ?? [])]).toEqual(grays.flatMap((g) => [g, g, g, 255]));
});

test("an interlaced PNG of packed palette colors imports each pixel's color", async () => {
  // Adam7 of 3x2 pixels: pass 1 has (0,0), pass 4 (2,0), pass 6 (1,0) and pass 7 the second row.
  const rows = Uint8Array.of(0, 0b00_000000, 0, 0b01_000000, 0, 0b10_000000, 0, 0b11_10_01_00);
  const palette = [1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4];
  const png = { width: 3, height: 2, type: 3, depth: 2, interlace: 1, palette, rows };
  const { "": t } = await importImage({ "a.png": await rawPng(png) });
  const reds = [...(t?.levels[0] ?? [])].filter((_, i) => i % 4 === 0);
  expect(reds).toEqual([1, 3, 2, 4, 3, 2]);
});

test("an RGB PNG that suggests a palette keeps its own colors", async () => {
  const palette = Array.from({ length: 768 }, () => 9);
  const rows = Uint8Array.of(0, 10, 20, 30, 40, 50, 60);
  const bytes = await rawPng({ width: 2, height: 1, type: 2, palette, rows });
  const { "": t } = await importImage({ "a.png": bytes });
  expect([...(t?.levels[0] ?? [])]).toEqual([10, 20, 30, 255, 40, 50, 60, 255]);
});

test("a PNG with more pixel data than its size, or in many chunks, imports its first pixels", async () => {
  const rows = new Uint8Array(100_000).fill(7);
  rows[0] = 0;
  const bytes = await rawPng({ width: 2, height: 1, rows, chunks: 9 });
  const { "": t } = await importImage({ "a.png": bytes });
  expect([...(t?.levels[0] ?? [])]).toEqual([7, 7, 7, 7, 7, 7, 7, 7]);
});

test("images imported at once each get their own pixels", async () => {
  const images = [1, 2, 3, 4, 5].map((v) => png(8, 8, new Uint8Array(8 * 8 * 4).fill(v)));
  const imported = await Promise.all(images.map((bytes) => importImage({ "a.png": bytes })));
  expect(imported.map((t) => t[""]?.levels[0]?.[77])).toEqual([1, 2, 3, 4, 5]);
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
    "a.png.import": 'usage = "wrap"\n',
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
    "a.png.import": 'sampler = "nearest-repeat"\n',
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
    "a.png.import": `colorSpace = "${colorSpace}"\n`,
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
  const t = await importImage({ "a.png": sheet, "a.png.import": tomlText(settings) });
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
  await expect(importImage({ "a.png": sheet, "a.png.import": tomlText(settings) })).rejects.toThrow(
    message,
  );
});

test("importing the same files twice gives the same bytes and key", async () => {
  const src = Uint8Array.from({ length: 300 * 200 * 4 }, (_, i) => (i * 7919) % 256);
  const files = {
    "a.png": png(300, 200, src),
    "a.png.import": 'usage = "wrap"\nslices = [{ name = "a", rect = [10, 10, 50, 40] }]\n',
  };
  const run = () => importAsset(imageImporter, "a.png", memoryAssetSource("t", files).read);
  const [first, second] = [await run(), await run()];
  expect(second.key).toBe(first.key);
  expect(Object.keys(second.assets)).toEqual(["", "frame/a"]);
  for (const name of ["", "frame/a"]) expect(second.assets[name]).toEqual(first.assets[name]);
});
