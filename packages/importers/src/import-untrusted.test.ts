import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { type BakedTexture, decodeBakedTexture } from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
import {
  bakeMeshSdf,
  deflate,
  imageCorpus,
  type PngParts,
  patch,
  png,
  pngChunk,
  pngHeader,
  pngRows,
  pngSignature,
  random,
  sdfDigest,
  segment,
  sha256,
  soup,
  sphere,
} from "./corpus.fixture.ts";
import { imageGoldens, sdfGoldens } from "./goldens.fixture.ts";
import { imageImporter } from "./image-importer.ts";

async function decode(bytes: Uint8Array): Promise<BakedTexture> {
  const source = memoryAssetSource("t", { "a.png": bytes, "a.png.import": 'usage = "atlas"\n' });
  const { assets } = await importAsset(imageImporter, "a.png", source.read);
  return decodeBakedTexture(assets[""] as Uint8Array);
}

const corpus = await imageCorpus();
const of = (name: string) => corpus[name] as Uint8Array;

/** The same instance, or a fresh one, decodes and bakes what it did before. */
async function expectWorking(): Promise<void> {
  const { width, height, levels } = await decode(of("jpeg-420-progressive"));
  const digest = await sha256(levels[0] as Uint8Array);
  expect([width, height, digest]).toEqual(imageGoldens["jpeg-420-progressive"]);
  const ball = sphere(10, 16);
  const sdf = await bakeMeshSdf(ball.positions, ball.indices, ball.uvs, { resolution: 24 });
  expect(await sdfDigest(sdf)).toBe(sdfGoldens.ball);
}

const size = { width: 37, height: 29 };
const header = (p: PngParts, ...rest: Uint8Array[]) =>
  Uint8Array.from([pngSignature, pngHeader(p), ...rest].flatMap((b) => [...b]));
const iend = pngChunk("IEND", []);

/** A JPEG with `values` at `offset` of its first segment of a marker. */
function jpegWith(name: string, marker: number, offset: number, ...values: number[]): Uint8Array {
  const bytes = Uint8Array.from(of(name));
  bytes.set(values, segment(bytes, marker)[0] + offset);
  return bytes;
}

/** A progressive JPEG of `side` by `side` gray pixels, of scans that each skip all of the coefficients. */
function skippingScans(side: number, scans: number): Uint8Array {
  const blocks = Math.ceil(side / 8) ** 2;
  const size = [side >> 8, side & 255];
  const bytes: number[] = [0xff, 0xd8];
  const marker = (type: number, ...data: number[]) =>
    bytes.push(0xff, type, (data.length + 2) >> 8, (data.length + 2) & 255, ...data);
  marker(0xdb, 0, ...Array.from({ length: 64 }, () => 1));
  marker(0xc2, 8, ...size, ...size, 1, 1, 0x11, 0);
  // One code, of one bit: a difference of 0, and a run of blocks whose length is 14 bits.
  const oneCode = [1, ...Array.from({ length: 15 }, () => 0)];
  marker(0xc4, 0, ...oneCode, 0);
  marker(0xc4, 0x10, ...oneCode, 0xe0);
  marker(0xda, 1, 1, 0, 0, 0, 0);
  for (let i = 0; i < blocks / 8; i++) bytes.push(0);
  let bits = "";
  for (let left = blocks; left > 0; left -= 0x7ffe) bits += `0${"1".repeat(13)}0`;
  const run = (bits.padEnd(Math.ceil(bits.length / 8) * 8, "0").match(/.{8}/g) ?? []).flatMap(
    (byte) => (byte === "11111111" ? [255, 0] : [Number.parseInt(byte, 2)]),
  );
  for (let i = 0; i < scans; i++) {
    marker(0xda, 1, 1, 0, 1, 63, 0);
    for (const byte of run) bytes.push(byte);
  }
  marker(0xd9);
  return Uint8Array.from(bytes.slice(0, -2));
}

describe("an image that is not a valid one fails to import and says why", () => {
  test.each<[string, string, () => Uint8Array | Promise<Uint8Array>]>([
    ["an empty file", "it is neither a PNG nor a JPEG", () => new Uint8Array(0)],
    ["text", "it is neither a PNG nor a JPEG", () => new TextEncoder().encode("not an image")],
    [
      "a PNG of only a signature",
      "it does not start with a PNG header",
      () => of("png-6-8").slice(0, 8),
    ],
    ["a PNG cut off in a chunk", "it ends inside a chunk", () => of("png-6-8").slice(0, 400)],
    ["a PNG without its end", "it ends before its IEND chunk", () => of("png-6-8").slice(0, -12)],
    [
      "a PNG with a chunk of 4 GB",
      "it ends inside a chunk",
      () => patch(of("png-6-8"), [73, 68, 65, 84], -4, [255, 255, 255, 255]),
    ],
    [
      "a PNG without pixels",
      "its compressed pixels are fewer than its size",
      () => header(size, iend),
    ],
    [
      "a PNG of 2 billion by 2 billion pixels",
      "it has more pixels than can be decoded",
      () => patch(of("png-6-8"), [73, 72, 68, 82], 4, [127, 255, 255, 255, 127, 255, 255, 255]),
    ],
    [
      "a PNG of 65536 by 65536 pixels, which overflow 32 bits",
      "its compressed pixels are fewer than its size",
      () => patch(of("png-6-8"), [73, 72, 68, 82], 4, [0, 1, 0, 0, 0, 1, 0, 0]),
    ],
    [
      "a PNG of 0 pixels",
      "its PNG header has no valid size",
      () => patch(of("png-6-8"), [73, 72, 68, 82], 4, [0, 0, 0, 0]),
    ],
    [
      "a PNG of 3 bits",
      "3 bits per sample",
      () => png({ ...size, depth: 3, data: new Uint8Array(9) }),
    ],
    [
      "a PNG of color type 5",
      "color type 5",
      () => png({ ...size, type: 5, data: new Uint8Array(9) }),
    ],
    [
      "a PNG of interlace method 2",
      "interlace method 2",
      () => png({ ...size, interlace: 2, data: new Uint8Array(9) }),
    ],
    [
      "a PNG of no zlib stream",
      "its compressed pixels do not start as a zlib stream",
      () => png({ ...size, data: new Uint8Array(900) }),
    ],
    [
      "a PNG of a damaged zlib stream",
      "its compressed pixels are damaged or cut off",
      async () =>
        png({
          ...size,
          data: (await deflate(pngRows(size, 1))).map((v, i) => (i % 50 === 49 ? ~v : v)),
        }),
    ],
    [
      "a PNG of a zlib stream that ends too early",
      "its compressed pixels are damaged or cut off",
      async () => png({ ...size, data: (await deflate(pngRows(size, 1))).slice(0, -200) }),
    ],
    [
      "a PNG of a row too few",
      "its compressed pixels are fewer than its size",
      () => png({ ...size, rows: pngRows({ ...size, height: 28 }, 1) }),
    ],
    [
      "a PNG of an unknown filter",
      "the unknown filter 5",
      () => png({ ...size, rows: new Uint8Array(29 * (37 * 4 + 1)).fill(5) }),
    ],
    [
      "a PNG of a palette color it lacks",
      "a pixel has the palette color 1, which its palette lacks",
      () =>
        png({
          ...{ width: 2, height: 1, type: 3, palette: [1, 2, 3] },
          rows: Uint8Array.of(0, 0, 1),
        }),
    ],
    ["a PNG without its palette", "which its palette lacks", () => png({ ...size, type: 3 })],
    [
      "a PNG of half a palette color",
      "its palette is 4 bytes long",
      () => png({ ...size, type: 3, palette: [1, 2, 3, 4] }),
    ],
    [
      "a PNG of more alpha than palette",
      "alpha for 2 colors",
      () => png({ ...size, type: 3, palette: [1, 2, 3], transparency: [1, 2] }),
    ],
    [
      "a JPEG of only its start",
      "it ends before its end-of-image marker",
      () => of("jpeg-420").slice(0, 4),
    ],
    [
      "a JPEG cut off in its header",
      "it ends inside a marker segment",
      () => of("jpeg-420").slice(0, 100),
    ],
    [
      "a JPEG cut off in its data",
      "the data of one of its scans ends too early",
      () => of("jpeg-420").slice(0, 1200),
    ],
    [
      "a JPEG without its end",
      "it ends before its end-of-image marker",
      () => of("jpeg-420").slice(0, -2),
    ],
    [
      "a progressive JPEG cut off between its scans",
      "it ends before its end-of-image marker",
      () => of("jpeg-420-progressive").slice(0, segment(of("jpeg-420-progressive"), 0xda)[0]),
    ],
    [
      "a JPEG of 65535 by 65535 pixels",
      "it has more than 100 million pixels",
      () => jpegWith("jpeg-420", 0xc0, 5, 255, 255, 255, 255),
    ],
    [
      "a JPEG of 9999 by 9999 pixels",
      "its data is shorter than its size needs",
      () => jpegWith("jpeg-420", 0xc0, 5, 39, 15, 39, 15),
    ],
    [
      "a JPEG of 0 pixels",
      "its frame header has no size",
      () => jpegWith("jpeg-420", 0xc0, 5, 0, 0),
    ],
    ["a JPEG of 12 bits", "it has 12 bits per sample", () => jpegWith("jpeg-420", 0xc0, 4, 12)],
    ["a JPEG of 2 components", "it has 2 color components", () => jpegWith("jpeg-420", 0xc0, 9, 2)],
    [
      "a JPEG of sampling factor 0",
      "sampling factors that are not 1 to 4",
      () => jpegWith("jpeg-420", 0xc0, 11, 0x20),
    ],
    [
      "a JPEG of sampling factor 15",
      "sampling factors that are not 1 to 4",
      () => jpegWith("jpeg-420", 0xc0, 11, 0xf1),
    ],
    [
      "a JPEG of a quantization table it lacks",
      "it lacks the quantization table 7",
      () => jpegWith("jpeg-420", 0xc0, 12, 7),
    ],
    [
      "a JPEG of a Huffman table it lacks",
      "its data has a code no Huffman table has",
      () => jpegWith("jpeg-420", 0xda, 6, 0x33),
    ],
    [
      "a JPEG of too many Huffman codes",
      "more codes than fit",
      () => jpegWith("jpeg-420", 0xc4, 5, 3, 1, 2),
    ],
    [
      "a JPEG of more Huffman codes than bytes",
      "it ends inside a Huffman table",
      () => jpegWith("jpeg-420", 0xc4, 5, ...Array.from({ length: 16 }, () => 255)),
    ],
    [
      "a JPEG of a scan of a component it lacks",
      "a scan of the color component 9",
      () => jpegWith("jpeg-420", 0xda, 5, 9),
    ],
    [
      "a JPEG of a scan of 4 components too many",
      "a scan of 7 color components",
      () => jpegWith("jpeg-420", 0xda, 4, 7),
    ],
    [
      "a JPEG that is arithmetic coded",
      "the unknown JPEG marker 65481",
      () => jpegWith("jpeg-420", 0xc0, 1, 0xc9),
    ],
    [
      "a JPEG of 4 components without Adobe's marker",
      "whose colors are unknown",
      () => jpegWith("jpeg-cmyk", 0xee, 4, 0x61),
    ],
    [
      "a JPEG that visits its blocks over and over",
      "it has more than 100 scans",
      () => {
        const bytes = of("jpeg-gray-progressive");
        const [start] = segment(bytes, 0xda);
        // A scan of AC coefficients 1 to 0 is of no coefficient and no bits.
        const scan = [0xff, 0xda, 0, 8, 1, 1, 0, 1, 0, 0];
        const scans = Array.from({ length: 101 }, () => scan).flat();
        return Uint8Array.from([...bytes.subarray(0, start), ...scans, 0xff, 0xd9]);
      },
    ],
    [
      "a JPEG of 100 million pixels that visits its coefficients over and over",
      "its scans visit too many coefficients",
      () => skippingScans(10_000, 30),
    ],
  ])("%s: %s", async (_, message, bytes) => {
    const data = await bytes();
    await expect(decode(data)).rejects.toThrow(`"a.png" cannot be decoded: `);
    await expect(decode(data)).rejects.toThrow(message);
    await expectWorking();
  });
});

test("a small JPEG may visit its coefficients a hundred times", async () => {
  const { width, levels } = await decode(skippingScans(256, 99));
  expect([width, levels[0]?.[0]]).toEqual([256, 128]);
});

test("an image with bytes changed imports as an image of its size or fails with a reason", async () => {
  const next = random(792);
  let imported = 0;
  let failed = 0;
  for (const [name, bytes] of Object.entries(corpus)) {
    for (let round = 0; round < 60; round++) {
      const changed = Uint8Array.from(round % 8 ? bytes : bytes.subarray(0, next() % bytes.length));
      for (let k = next() % 6; k >= 0 && changed.length; k--)
        changed[next() % changed.length] = next();
      try {
        const { width, height, levels } = await decode(changed);
        expect([name, levels[0]?.length]).toEqual([name, width * height * 4]);
        imported++;
      } catch (error) {
        expect(`${error}`).toMatch(/^Error: "a.png" cannot be decoded: .+\.$/);
        failed++;
      }
    }
  }
  expect(imported).toBeGreaterThan(300);
  expect(failed).toBeGreaterThan(1000);
  await expectWorking();
});

test("every cut of a PNG and of a JPEG fails with a reason", async () => {
  for (const name of ["png-3-8", "png-6-16-interlaced", "jpeg-420", "jpeg-gray-progressive"]) {
    const bytes = of(name);
    for (let length = 0; length < bytes.length; length += 1 + (length >> 5)) {
      await expect(decode(bytes.subarray(0, length))).rejects.toThrow("cannot be decoded: ");
    }
  }
  await expectWorking();
});

describe("a Mesh with invalid data", () => {
  const { positions, indices } = sphere(6, 8);
  const changed = (i: number, value: number) => positions.map((v, k) => (k === i ? value : v));

  test.each([
    [
      "an index past its vertices",
      positions,
      indices.map((v, i) => (i === 7 ? 63 : v)),
      "its index 63 is past the last vertex",
    ],
    [
      "the largest index",
      positions,
      indices.map((v, i) => (i === 7 ? 0xffffffff : v)),
      "its index 4294967295 is past the last vertex",
    ],
    ["no vertices", new Float32Array(0), indices, "is past the last vertex"],
    [
      "a vertex that is no number",
      changed(31, Number.NaN),
      indices,
      "the position of its vertex 10 is not a finite number",
    ],
    [
      "an infinite vertex",
      changed(31, -Infinity),
      indices,
      "the position of its vertex 10 is not a finite number",
    ],
  ])("has no Mesh SDF but a reason: %s", async (_, p, i, message) => {
    await expect(bakeMeshSdf(p, i)).rejects.toThrow(`A Mesh SDF cannot be baked: `);
    await expect(bakeMeshSdf(p, i)).rejects.toThrow(message);
    await expectWorking();
  });

  test("bakes when only a vertex it does not use is invalid", async () => {
    const more = Float32Array.of(...positions, Number.NaN, Infinity, 0);
    expect(await bakeMeshSdf(more, indices)).toEqual(await bakeMeshSdf(positions, indices));
  });

  test("bakes coordinates of any size, and triangles that nest too deeply to halve", async () => {
    for (const scale of [1e-30, 1e-6, 1e12, 1e37]) {
      const sdf = await bakeMeshSdf(
        positions.map((v) => v * scale),
        indices,
      );
      if (sdf)
        for (const v of [...sdf.min, ...sdf.max, sdf.maxDist]) expect(v).toBeTypeOf("number");
    }
    // Each triangle is half as far as the one before, so every halving takes off one.
    const nested = soup(300, 1);
    for (let i = 0; i < nested.positions.length; i++) {
      nested.positions[i] = (nested.positions[i] as number) * 2 ** (90 - Math.floor(i / 9));
    }
    const sdf = await bakeMeshSdf(nested.positions, nested.indices, nested.uvs);
    expect(sdf?.voxels.length).toBeGreaterThan(0);
    await expectWorking();
  });
});
