// BENCH=arch:300:1 node bench804.mts <root> <workers; 0 Single> prints the median ms of a Step
const [root, w] = process.argv.slice(2);
const core = await import(`${root}/packages/core/src/index.ts`);
const { nodeHost } = await import(`${root}/packages/host-node/src/node-host.ts`);
const url = `file://${root}/.icicle/scratch/bench-flecs-plugin.ts`;
const plugins = [await core.importPlugin({ module: url, export: "BenchPlugin" })];
const n = Number(w);
const app = core.createApp(
  n
    ? { plugins, host: nodeHost(), executor: "parallel", workers: n, profile: false }
    : { plugins, executor: "single", profile: false },
);
await app.start();
import { createHash } from "node:crypto";
if (process.argv[4]) { const h = createHash("sha256"); for (let i = 0; i < Number(process.argv[4]); i++) { app.step(1/60); for (const a of app.world.archetypes) for (const c of a.chunks) { h.update(new Float64Array(c.entities.subarray(0, c.length))); for (const s of c.slots.values()) { const x = c.columnAt ? c.columnAt(s) : c.columns[s]; if (!x) continue; h.update(new Uint32Array(x.u32.subarray(0, x.stride * c.length)));} } } console.log(h.digest("hex").slice(0,24)); process.exit(0);
  for (let i = 0; i < Number(process.argv[4]); i++) app.step(1 / 60);
  let match = 0;
  const s = [0, 0, 0, 0];
  app.world.query(core.query([core.read(core.GlobalTransform)])).forEach((v: any, e: any) => {
    if (((e % 4294967296) % Number((process.env.BENCH as any).split(":")[3])) === 0) match++;
    const matrix = v.matrix ?? v[0]?.matrix;
    s[0]++; s[1] += matrix[3]; s[2] += matrix[7]; s[3] += matrix[0] + matrix[5] + matrix[10];
  });
  console.log(s.map((v: number, i: number) => (i ? Number(v.toPrecision(6)).toString() : v)).join(" "));
  console.log("match", match);
  process.exit(0);
}
const end = performance.now() + 1200;
let steps = 0;
while (performance.now() < end || steps < 60) {
  app.step(1 / 60);
  steps++;
}
const times: number[] = [];
for (let i = 0; i < 200; i++) {
  const t = performance.now();
  app.step(1 / 60);
  times.push(performance.now() - t);
}
times.sort((a, b) => a - b);
console.log("hash", core.worldHash(app.world).hash);
process.exit(0);
