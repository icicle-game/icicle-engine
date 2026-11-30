// node rt.mjs <scenario> [n] [executor] [workers]: median Step ms and the top Systems.
const R =
  process.env.ICICLE ??
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const core = await import(`${R}/packages/core/src/index.ts`);
const { nodeHost } = await import(`${R}/packages/host-node/src/index.ts`);
const [scenario, nArg, executor = "single", workers] = process.argv.slice(2);
const med = (a) => [...a].sort((x, y) => x - y)[a.length >> 1];
const pct = (a, p) => [...a].sort((x, y) => x - y)[Math.floor(a.length * p)];

const plugin = await core.importPlugin({
  module: new URL("./rt-plugin.mjs", import.meta.url).href,
  export: `${scenario}Plugin`,
});
globalThis.process.env.RT_N = nArg ?? "10000";
const app = core.createApp({
  plugins: [plugin],
  host: nodeHost(),
  executor,
  ...(workers && { workers: Number(workers) }),
});
await app.start();
app.step(1 / 60);
await app.assets.settled();
for (let i = 0; i < 60; i++) app.step(1 / 60);
const steps = [];
const sys = {};
const STEPS = Number(process.env.STEPS ?? 120);
const gc0 = performance.eventLoopUtilization;
for (let i = 0; i < STEPS; i++) {
  const t = performance.now();
  app.step(1 / 60);
  steps.push(performance.now() - t);
  for (const s of app.profile.schedules) void s;
  for (const [sched, systems] of Object.entries(app.timings))
    if (sched === "systems") for (const [id, ms] of Object.entries(systems)) {
      sys[`${sched} ${id}`] ??= [];
      sys[`${sched} ${id}`].push(ms);
    }
}
const ents = app.world.archetypes.reduce((n, a) => n + a.chunks.reduce((m, c) => m + c.length, 0), 0);
console.log(
  `${scenario} n=${nArg} ${executor}${workers ?? ""} entities=${ents} step med ${med(steps).toFixed(2)} p10 ${pct(steps, 0.1).toFixed(2)} p95 ${pct(steps, 0.95).toFixed(2)} ms`,
);
for (const [id, a] of Object.entries(sys)
  .map(([id, a]) => [id, med(a)])
  .sort((a, b) => b[1] - a[1])
  .slice(0, 6))
  if (a > 0.02) console.log(`    ${a.toFixed(2).padStart(7)} ms ${id}`);
if (globalThis.after) await globalThis.after(app);
await app.dispose();
process.exit(0);
