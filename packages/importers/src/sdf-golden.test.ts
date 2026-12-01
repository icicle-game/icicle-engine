import { expect, test } from "vitest";
import { bakeMeshSdf, meshCorpus, sdfDigest } from "./corpus.fixture.ts";
import { sdfGoldens } from "./goldens.fixture.ts";

// The digests are of what the bake gave when it was written in TypeScript, and of the hard Meshes what it
// gives when it tries every triangle.
test("the Mesh SDF of each kind of Mesh has the voxels of its triangles", async () => {
  const got: Record<string, string> = {};
  for (const [name, m] of Object.entries(meshCorpus())) {
    const options = { resolution: m.resolution };
    got[name] = await sdfDigest(await bakeMeshSdf(m.positions, m.indices, m.uvs, options));
  }
  expect(got).toEqual(sdfGoldens);
});
