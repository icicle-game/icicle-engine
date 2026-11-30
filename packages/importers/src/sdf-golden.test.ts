import { expect, test } from "vitest";
import { bakeMeshSdf, bumps, meshCorpus, sdfDigest, sphere } from "./corpus.fixture.ts";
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

test("a Mesh SDF far from the origin takes no more work to speak of than one at the origin", async () => {
  const { positions, indices } = sphere(100, 200, bumps);
  // This thread's CPU time, which other load adds nothing to by taking the CPU away, and the least of
  // several runs: what else slows one, as a collection or a compilation, does not slow them all. Not
  // moved to the origin the Mesh takes tens of times as much.
  const work = { near: Infinity, far: Infinity };
  for (let run = 0; run < 4; run++) {
    for (const name of ["near", "far"] as const) {
      const offset = name === "far" ? 5e6 : 0;
      const moved = positions.map((v, i) => v * 20 + (i % 3 ? 0 : offset));
      const { user } = process.threadCpuUsage();
      await bakeMeshSdf(moved, indices, undefined, { resolution: 16 });
      work[name] = Math.min(work[name], process.threadCpuUsage().user - user);
    }
  }
  expect(work.far).toBeLessThan(work.near * 8);
});
