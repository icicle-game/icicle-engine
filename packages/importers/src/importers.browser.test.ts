import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { decodeBakedTexture } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { bakeMeshSdf } from "./bake-sdf.ts";
import { imageCorpus, meshCorpus, png, sdfDigest, sha256 } from "./corpus.fixture.ts";
import { imageGoldens, sdfGoldens } from "./goldens.fixture.ts";
import { imageImporter } from "./image-importer.ts";

async function levelsOf(path: string, bytes: Uint8Array, settings: string) {
  const files = { [path]: bytes, [`${path}.import`]: settings };
  const { assets } = await importAsset(imageImporter, path, memoryAssetSource("t", files).read);
  return decodeBakedTexture(assets[""] as Uint8Array);
}

test("Chromium decodes every image to the bytes Node does", async () => {
  const got: Record<string, unknown> = {};
  for (const [name, bytes] of Object.entries(await imageCorpus())) {
    const path = name.startsWith("png") ? "a.png" : "a.jpg";
    const { width, height, levels } = await levelsOf(path, bytes, 'usage = "atlas"\n');
    got[name] = [width, height, await sha256(levels[0] as Uint8Array)];
  }
  expect(got).toEqual(imageGoldens);
});

test("Chromium resamples an image to the levels Node does", async () => {
  const bytes = await png({ width: 300, height: 200 });
  const { levels } = await levelsOf("a.png", bytes, 'usage = "wrap"\n');
  expect(await sha256(...levels)).toBe("6bd1c65f641e67eb");
});

test("Chromium bakes every Mesh SDF to the voxels Node does", async () => {
  const got: Record<string, string> = {};
  for (const [name, m] of Object.entries(meshCorpus())) {
    const options = { resolution: m.resolution };
    got[name] = await sdfDigest(await bakeMeshSdf(m.positions, m.indices, m.uvs, options));
  }
  expect(got).toEqual(sdfGoldens);
});

test("forty images too large to keep their instance leave memory for the next", async () => {
  // 128 MB each, 5 GB together.
  const bytes = await png({ width: 4096, height: 4096, rows: new Uint8Array(4096 * 16385) });
  for (let i = 0; i < 40; i++) {
    const { width } = await levelsOf("a.png", bytes, 'usage = "atlas"\n');
    expect(width).toBe(4096);
  }
});
