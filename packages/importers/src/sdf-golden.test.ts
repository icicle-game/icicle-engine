import { expect, test } from "vitest";
import { bakeMeshSdf } from "./bake-sdf.ts";
import { bumps, meshCorpus, sdfDigest, sphere } from "./corpus.fixture.ts";
import { sdfGoldens } from "./goldens.fixture.ts";

// The digests are of what the bake gave when it was written in TypeScript.
test("the Mesh SDF of each kind of Mesh has the voxels of its triangles", async () => {
  const got: Record<string, string> = {};
  for (const [name, m] of Object.entries(meshCorpus())) {
    const options = { resolution: m.resolution };
    got[name] = await sdfDigest(await bakeMeshSdf(m.positions, m.indices, m.uvs, options));
  }
  expect(got).toEqual(sdfGoldens);
});

test("a Mesh SDF far from the origin takes no longer than one at the origin to speak of", async () => {
  const { positions, indices } = sphere(100, 200, bumps);
  const seconds = async (offset: number) => {
    const moved = positions.map((v, i) => v * 20 + (i % 3 ? 0 : offset));
    const start = performance.now();
    await bakeMeshSdf(moved, indices, undefined, { resolution: 24 });
    return performance.now() - start;
  };
  await seconds(0);
  const near = await seconds(0);
  expect(await seconds(5e6)).toBeLessThan(near * 8);
});
