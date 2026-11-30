// node state.mjs <n>: World Hash, Scene save/load, TOML, spawn/despawn, Inspection JSON, over n tree Entities.
const R =
  process.env.ICICLE ??
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const core = await import(`${R}/packages/core/src/index.ts`);
const n = Number(process.argv[2] ?? 10000);
const only = process.argv[3];
const runs = Number(process.argv[4] ?? 5);
const app = core.createApp({ plugins: [core.TransformPlugin, core.InspectionPlugin, core.AnimationPlugin], profile: false });
await app.start();
const w = app.world;
function fill() {
  for (let i = 0; i < n / 10; i++) {
    const root = w.spawn([core.Transform, { translation: [i % 100, 0.1, (i / 100) | 0] }], [core.SceneId, `root${i}`]);
    for (let k = 0; k < 3; k++) {
      const c = w.spawn([core.Transform, { translation: [k, 1.5, Math.sin(i)] }], [core.ChildOf, { parent: root }]);
      for (let j = 0; j < 2; j++)
        w.spawn([core.Transform, { translation: [0, 1, j + Math.cos(i)] }], [core.ChildOf, { parent: c }]);
    }
  }
}
function clear() {
  const all = w.archetypes.flatMap((a) => a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)]));
  for (const e of all) if (w.alive(e)) w.despawn(e);
}
async function bench(name, fn, before) {
  if (only && !name.includes(only)) return;
  const t = [];
  let extra = "";
  for (let i = 0; i < runs; i++) {
    before?.();
    const s = performance.now();
    extra = (await fn()) ?? "";
    t.push(performance.now() - s);
  }
  t.sort((a, b) => a - b);
  console.log(`${name} n=${n} med ${t[t.length >> 1].toFixed(1)} min ${t[0].toFixed(1)} max ${t.at(-1).toFixed(1)} ms ${extra}`);
}
await bench("spawn", () => void fill(), clear);
await bench("despawn", () => void clear(), () => {
  clear();
  fill();
});
fill();
app.step(1 / 60);
await bench("worldState", () => core.worldHash(w).hash);
let scene;
await bench("saveScene", () => {
  scene = core.saveScene(w).scene;
});
scene ??= core.saveScene(w).scene;
let text;
await bench("sceneText", () => {
  text = core.sceneText(scene, w.registry);
  return `${(text.length / 1e6).toFixed(1)}MB`;
});
text ??= core.sceneText(scene, w.registry);
let parsed;
await bench("parseToml", () => {
  parsed = core.parseToml(text);
});
await bench("JSON.stringify", () => `${(JSON.stringify(scene).length / 1e6).toFixed(1)}MB`);
await bench("loadScene", () => void core.loadScene(w, scene, "replace"));
const client = core.createInspectionClient(core.serveInspection(app));
await bench("world.tree", async () => {
  try {
    const r = await client.call("world.hierarchy", {});
    return JSON.stringify(r).length;
  } catch (e) {
    return String(e.message).slice(0, 80);
  }
});
await bench("world.query", async () => {
  try {
    const r = await client.call("world.query", { read: ["icicle.Transform"], limit: 10000 });
    return JSON.stringify(r).length;
  } catch (e) {
    return String(e.message).slice(0, 160);
  }
});
process.exit(0);
