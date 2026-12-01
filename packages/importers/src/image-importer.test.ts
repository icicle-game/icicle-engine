import { importAsset, memoryAssetSource, tomlText } from "@icicle-engine/core";
import { type BakedTexture, decodeBakedTexture } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import jpeg from "jpeg-js";
import { describe, expect, test } from "vitest";
import { ascii, png as rawPng, readJpeg, segment } from "./corpus.fixture.ts";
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

const pixelsOf = async (bytes: Uint8Array, path = "a.png") => {
  const { "": t } = await importImage(
    { [path]: bytes, [`${path}.import`]: 'usage = "atlas"\n' },
    path,
  );
  return t?.levels[0] as Uint8Array;
};
const be16 = (v: number) => [v >> 8, v & 255];

test.each([0, 1].flatMap((interlace) => [1, 2, 4, 8].map((depth) => [depth, interlace] as const)))(
  "the key gray of a PNG of %i-bit gray is transparent (interlace %i)",
  async (depth, interlace) => {
    const image = { width: 40, height: 23, type: 0, depth, interlace };
    const opaque = await pixelsOf(await rawPng(image));
    const key = opaque[4 * 45] as number;
    const sample = key / (255 / (2 ** depth - 1));
    // Bits above the samples' are not part of the key.
    const transparency = be16(sample + (depth === 8 ? 0x300 : 0x100));
    const keyed = await pixelsOf(await rawPng({ ...image, transparency }));
    const expected = opaque.map((v, i) => (i % 4 === 3 && opaque[i - 1] === key ? 0 : v));
    expect(keyed).toEqual(expected);
    expect(keyed).not.toEqual(opaque);
  },
);

test.each([0, 1])(
  "the key color of an RGB PNG is transparent (interlace %i)",
  async (interlace) => {
    const image = { width: 40, height: 23, type: 2, interlace };
    // Runs of one value make grays, of which some repeat.
    const opaque = await pixelsOf(await rawPng(image));
    const key = opaque.subarray(4 * 45, 4 * 45 + 3);
    const keyed = await pixelsOf(await rawPng({ ...image, transparency: [...key].flatMap(be16) }));
    const isKey = (at: number) => key.every((v, c) => opaque[at + c] === v);
    expect(keyed).toEqual(opaque.map((v, i) => (i % 4 === 3 && isKey(i - 3) ? 0 : v)));
    expect(keyed).not.toEqual(opaque);
  },
);

test("a key of 16 bits matches whole samples, not their high bytes", async () => {
  const of = (samples: number[], type: number, key: number[]) =>
    rawPng({
      ...{ width: samples.length / (type ? 3 : 1), height: 1, type, depth: 16 },
      rows: Uint8Array.from([0, ...samples.flatMap(be16)]),
      transparency: key.flatMap(be16),
    });
  expect(await pixelsOf(await of([0x1234, 0x1235, 0x1134], 0, [0x1234]))).toEqual(
    Uint8Array.of(0x12, 0x12, 0x12, 0, 0x12, 0x12, 0x12, 255, 0x11, 0x11, 0x11, 255),
  );
  const colors = [0x1020, 0x3040, 0x5060, 0x1021, 0x3040, 0x5060, 0x1020, 0x3040, 0x5061];
  const rgb = [0x10, 0x30, 0x50];
  expect(await pixelsOf(await of(colors, 2, [0x1020, 0x3040, 0x5060]))).toEqual(
    Uint8Array.of(...rgb, 0, ...rgb, 255, ...rgb, 255),
  );
  const zeros = { width: 9, height: 9, depth: 16, interlace: 1 };
  for (const [type, rowsLength] of [
    [0, 200],
    [2, 530],
  ] as const) {
    const image = { ...zeros, type, rows: new Uint8Array(rowsLength) };
    const alphas = async (key: number) => {
      const transparency = Array.from({ length: type ? 3 : 1 }, () => be16(key)).flat();
      const pixels = await pixelsOf(await rawPng({ ...image, transparency }));
      return new Set(pixels.filter((_, i) => i % 4 === 3));
    };
    expect([await alphas(0), await alphas(1)]).toEqual([new Set([0]), new Set([255])]);
  }
});

test("a key of the wrong length, or of a PNG with alpha, is ignored", async () => {
  for (const [type, transparency] of [
    [0, [0, 0, 0]],
    [2, [0, 0]],
    [4, [0, 0]],
    [6, [0, 0, 0, 0, 0, 0]],
  ] as const) {
    const image = { width: 8, height: 8, type, rows: new Uint8Array(8 * 33) };
    expect(await pixelsOf(await rawPng({ ...image, transparency }))).toEqual(
      await pixelsOf(await rawPng(image)),
    );
  }
});

test("transparency after the pixels, or after other transparency, is ignored", async () => {
  for (const [type, transparency] of [
    [0, [0, 0]],
    [2, [0, 0, 0, 0, 0, 0]],
    [3, [0, 9]],
  ] as const) {
    const palette = type === 3 ? [1, 2, 3, 4, 5, 6] : undefined;
    const image = { width: 8, height: 8, type, palette, rows: new Uint8Array(8 * 33) };
    const opaque = await rawPng(image);
    const keyed = await rawPng({ ...image, transparency });
    const find = (bytes: Uint8Array, name: string) =>
      new TextDecoder("latin1").decode(bytes).indexOf(name) - 4;
    const keyAt = find(keyed, "tRNS");
    const chunk = keyed.subarray(keyAt, keyAt + 12 + transparency.length);
    const insert = (bytes: Uint8Array, at: number, more: Uint8Array) =>
      Uint8Array.of(...bytes.subarray(0, at), ...more, ...bytes.subarray(at));
    const late = insert(opaque, find(opaque, "IEND"), chunk);
    expect(await pixelsOf(late)).toEqual(await pixelsOf(opaque));
    const other = await rawPng({ ...image, transparency: transparency.map(() => 1) });
    const twice = insert(keyed, find(keyed, "IDAT"), other.subarray(keyAt, keyAt + chunk.length));
    expect(await pixelsOf(twice)).toEqual(await pixelsOf(keyed));
    expect(await pixelsOf(keyed)).not.toEqual(await pixelsOf(opaque));
  }
});

describe("a JPEG of three components", () => {
  /** Without the JFIF marker, which says that its colors are YCbCr. */
  const bare = (bytes: Uint8Array, ...more: number[]) => {
    const [start, end] = segment(bytes, 0xe0);
    return Uint8Array.of(...bytes.subarray(0, start), ...more, ...bytes.subarray(end));
  };
  const adobe = (transform: number, version = 0) => [
    ...[0xff, 0xee, 0, 14, ...ascii("Adobe"), version, 100, 0, 0, 0, 0, transform],
  ];
  /** With other ids of its components in its frame header and all its scan headers. */
  const named = (bytes: Uint8Array, ids: readonly number[]) => {
    const out = Uint8Array.from(bytes);
    for (let at = 2; at + 4 < out.length; at++) {
      if (out[at] !== 0xff) continue;
      const marker = out[at + 1] as number;
      const [list, step] = marker === 0xda ? [at + 5, 2] : [at + 10, 3];
      if (marker !== 0xda && marker !== 0xc0 && marker !== 0xc2) continue;
      for (let c = 0; c < (out[list - 1] as number); c++)
        out[list + c * step] = ids[(out[list + c * step] as number) - 1] as number;
    }
    return out;
  };
  const decode = (bytes: Uint8Array, colorTransform: boolean) =>
    Uint8Array.from(jpeg.decode(bytes, { colorTransform, useTArray: true }).data);
  const rgb = [..."RGB"].map((c) => c.charCodeAt(0));

  describe.each(["444", "444-progressive", "420", "420-progressive-restarts"])("of %s", (name) => {
    test.each<[string, boolean, (bytes: Uint8Array) => Uint8Array]>([
      ["RGB when Adobe's marker says so", true, (b) => bare(b, ...adobe(0))],
      ["RGB when Adobe's marker of any version says so", true, (b) => bare(b, ...adobe(0, 1))],
      ["YCbCr when Adobe's marker says so", false, (b) => bare(b, ...adobe(1))],
      ["RGB when its components are named R, G and B", true, (b) => named(bare(b), rgb)],
      [
        "YCbCr when Adobe's marker says so and they are",
        false,
        (b) => named(bare(b, ...adobe(1)), rgb),
      ],
      ["YCbCr when they are named anything else", false, (b) => named(bare(b), [0, 1, 2])],
      [
        "YCbCr when it is a JFIF, whatever else it says",
        false,
        (b) => named(Uint8Array.of(...b.subarray(0, 2), ...adobe(0), ...b.subarray(2)), rgb),
      ],
    ])("is %s", async (_, isRgb, change) => {
      const bytes = await readJpeg(name);
      expect(await pixelsOf(change(bytes), "a.jpg")).toEqual(decode(bytes, !isRgb));
    });
  });
});
