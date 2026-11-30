// node dag-cmp.mjs <tris...>: buildClusterDag alone: now, TS fix, WASM.
import { createHash } from "node:crypto";
import { blob } from "./gen.mjs";

const H = `${process.env.HOME}/.cache/icicle-wasm`;
const R =
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const roots = { now: R, ts: `${H}/wt-ts`, wasm: `${H}/wt-wasm` };
const med = (a) => [...a].sort((x, y) => x - y)[a.length >> 1];
for (const tris of process.argv.slice(2).map(Number)) {
  const { pos, idx } = blob(tris);
  for (const [name, root] of Object.entries(roots)) {
    const { buildClusterDag } = await import(`${root}/packages/importers/src/cluster-dag.ts`);
    const times = [];
    let digest;
    const runs = tris > 600000 && name === "now" ? 3 : 5;
    for (let i = 0; i < runs; i++) {
      const t = performance.now();
      const r = await buildClusterDag({ positions: pos, sections: [{ material: "m", indices: idx }] }, { streaming: true });
      times.push(performance.now() - t);
      if (i === 0) {
        const h = createHash("sha256");
        h.update(r.clusterLod).update(r.clusters).update(r.clusterBounds);
        for (const p of r.pages ?? []) h.update(p.clusterVertices).update(p.clusterTriangles).update(p.sourceVertices);
        digest = h.digest("hex").slice(0, 8);
      }
    }
    console.log(`dag ${tris} ${name} med ${med(times).toFixed(0)} [${Math.min(...times).toFixed(0)}-${Math.max(...times).toFixed(0)}] ${digest}`);
  }
}
