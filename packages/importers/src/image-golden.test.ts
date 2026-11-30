import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { type BakedTexture, decodeBakedTexture } from "@icicle-engine/render";
import jpeg from "jpeg-js";
import { describe, expect, test } from "vitest";
import { imageCorpus, png, random, sha256 } from "./corpus.fixture.ts";
import { imageGoldens } from "./goldens.fixture.ts";
import { imageImporter } from "./image-importer.ts";

async function importImage(path: string, bytes: Uint8Array, settings = ""): Promise<BakedTexture> {
  const files = { [path]: bytes, [`${path}.import`]: settings };
  const { assets } = await importAsset(imageImporter, path, memoryAssetSource("t", files).read);
  return decodeBakedTexture(assets[""] as Uint8Array);
}

// The digests are of what fast-png and jpeg-js gave for the same files.
test("each kind of PNG and JPEG decodes to its pixels", async () => {
  const corpus = await imageCorpus();
  expect(Object.keys(corpus)).toEqual(Object.keys(imageGoldens));
  const got: Record<string, unknown> = {};
  for (const [name, bytes] of Object.entries(corpus)) {
    const path = name.startsWith("png") ? "a.png" : "a.jpg";
    const t = await importImage(path, bytes, 'usage = "atlas"\n');
    got[name] = [t.width, t.height, await sha256(t.levels[0] as Uint8Array)];
  }
  expect(got).toEqual(imageGoldens);
});

/** A picture of smooth waves with hard edges and some noise. */
function picture(size: number): { width: number; height: number; data: Uint8Array } {
  const data = new Uint8Array(size * size * 4).fill(255);
  const next = random(size);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      for (let c = 0; c < 3; c++) {
        const wave = ((x * (c + 1)) & 255) ^ ((y * (3 - c)) & 255);
        data[(y * size + x) * 4 + c] = (wave >> 1) + (next() >>> 28);
      }
    }
  }
  return { width: size, height: size, data };
}

describe("a wrap image's levels", () => {
  const rgb = (width: number, height = width, type = 2) => png({ width, height, type });
  test.each([
    ["256 RGBA", () => rgb(256, 256, 6), "", "47a93f4fbc761cfe"],
    ["256 RGBA linear", () => rgb(256, 256, 6), 'colorSpace = "linear"\n', "1430fc2cc618dd41"],
    ["300x200 RGBA", () => rgb(300, 200, 6), 'usage = "wrap"\n', "6bd1c65f641e67eb"],
    [
      "300x200 linear",
      () => rgb(300, 200),
      'usage = "wrap"\ncolorSpace = "linear"\n',
      "df6764b4a9f972e6",
    ],
    [
      "300x200 nearest",
      () => rgb(300, 200),
      'usage = "wrap"\nsampler = "nearest-clamp"\n',
      "0d181c898a84e369",
    ],
    ["1x1", () => rgb(1), "", "8f8d5afc703d0226"],
    ["7x3000", () => rgb(7, 3000), 'usage = "wrap"\n', "7b99eed73e563a49"],
    ["1024", () => rgb(1024), "", "a9d2c2bb8ed7a43f"],
    ["1500", () => rgb(1500), 'usage = "wrap"\n', "2108d05471afe935"],
    ["2048 RGBA", () => rgb(2048, 2048, 6), "", "a517b46fa836c42e"],
    ["4096", () => rgb(4096), "", "4446e8e03342a453"],
  ])("of a PNG of %s", async (_, bytes, settings, digest) => {
    const t = await importImage("a.png", await bytes(), settings);
    expect(await sha256(...t.levels)).toBe(digest);
  });
  test.each([
    [1024, 90, "e7d6e3c3486787ae"],
    [1500, 75, "eb9fdd35901f4ba8"],
    [2048, 95, "5d10210010ca11b3"],
    [4096, 60, "6b8b577067bcd4df"],
  ])("of a JPEG of %i pixels at quality %i", async (size, quality, digest) => {
    const bytes = jpeg.encode(picture(size), quality).data;
    const t = await importImage("a.jpg", bytes, 'usage = "wrap"\n');
    expect(await sha256(...t.levels)).toBe(digest);
  });
});
