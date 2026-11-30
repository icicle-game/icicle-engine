// node sdf-cmp.mjs <glb...>: bakeMeshSdf of every Section: TypeScript now, WASM, TS fix; equality of every voxel.
import { readFileSync } from "node:fs";
import { loadSdf } from "../wasm/sdf.mjs";

const R =
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const { bakeMeshSdf } = await import(`${R}/packages/importers/src/bake-sdf.ts`);
const { bakeMeshSdf: tsFix } = await import("../wasm/bake-sdf-ts.ts").catch(() => ({}));
const { WebIO } = await import(`${R}/packages/importers/node_modules/@gltf-transform/core/dist/index.js`);
const wasm = await loadSdf(readFileSync(new URL("../wasm/sdf.wasm", import.meta.url)));
const med = (a) => [...a].sort((x, y) => x - y)[a.length >> 1];
for (const file of process.argv.slice(2)) {
  const io = new WebIO();
  io.setLogger({ debug() {}, info() {}, warn() {}, error() {} });
  const doc = await io.readBinary(new Uint8Array(readFileSync(file)));
  const sections = [];
  for (const m of doc.getRoot().listMeshes())
    for (const p of m.listPrimitives()) {
      const a = p.getAttribute("POSITION");
      const uv = p.getAttribute("TEXCOORD_0");
      if (!p.getIndices()) continue;
      sections.push([
        Float32Array.from(a.getArray()),
        Uint32Array.from(p.getIndices().getArray()),
        uv ? Float32Array.from(uv.getArray()) : undefined,
      ]);
    }
  const tris = sections.reduce((n, s) => n + s[1].length / 3, 0);
  const run = (f) => {
    const t = performance.now();
    const out = sections.map(([p, i, u]) => f(p, i, u));
    return [performance.now() - t, out];
  };
  const impls = { ts: bakeMeshSdf, wasm, ...(process.env.TSFIX && { tsFix }) };
  const line = [];
  let base;
  for (const [name, f] of Object.entries(impls)) {
    const times = [];
    let out;
    for (let i = 0; i < 5; i++) {
      const [t, o] = run(f);
      times.push(t);
      out = o;
    }
    const m = med(times);
    base ??= { m, out };
    let diff = 0;
    let total = 0;
    out.forEach((o, i) => {
      const b = base.out[i];
      if (!o !== !b) diff++;
      if (!o || !b) return;
      if (String(o.min) !== String(b.min) || String(o.dims) !== String(b.dims) || o.maxDist !== b.maxDist || o.flags !== b.flags) diff += 1000000;
      o.voxels.forEach((v, k) => {
        total++;
        if (v !== b.voxels[k]) diff++;
      });
    });
    line.push(`${name} ${m.toFixed(0)} ms [${Math.min(...times).toFixed(0)}-${Math.max(...times).toFixed(0)}] x${(base.m / m).toFixed(1)} diff ${diff}/${total}`);
  }
  console.log(`${file.split("/").pop()} ${sections.length} sections ${tris} tris: ${line.join("; ")}`);
}
