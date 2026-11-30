// node editor.mjs <projectDir> [steps]: Editor App frames, in a headless App Host on the real GPU.
import { cpSync, mkdirSync, rmSync, writeFileSync, readFileSync, readdirSync } from "node:fs";

const t0 = performance.now();
await import(`/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2/packages/host-node/src/engine-hooks.ts`);
const R =
  process.env.ICICLE ??
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const { createAppHost } = await import(`${R}/packages/host-node/src/index.ts`);
const { editorPlugin } = await import(`${R}/packages/editor/src/index.ts`);
const { createInspectionClient } = await import(`${R}/packages/core/src/index.ts`);
const tImport = performance.now() - t0;
const project = process.argv[2];
const med = (a) => [...a].sort((x, y) => x - y)[a.length >> 1];
const size = { width: 1920, height: 1080 };
const t1 = performance.now();
const host = await createAppHost({
  game: project,
  mode: "edit",
  gpu: process.env.ADAPTER ?? "hardware",
  root: process.env.ROOT ?? "/home/loki/.cache/icicle-wasm/root",
  paused: true,
  configure: { "icicle.render": size },
  requestFrame: () => {},
  editor: (h) => editorPlugin({ connect: h.connect, project, locale: "en-US" }),
});
const tHost = performance.now() - t1;
const main = createInspectionClient(host.connect("main"));
const editor = createInspectionClient(host.connect("editor"));
await editor.call("app.pause", {});
const times = { main: [], editor: [] };
const step = async (n, rec) => {
  for (let i = 0; i < n; i++) {
    let t = performance.now();
    await main.call("app.step", {});
    if (rec) rec.main.push(performance.now() - t);
    t = performance.now();
    await editor.call("app.step", {});
    if (rec) rec.editor.push(performance.now() - t);
  }
};
const t2 = performance.now();
await step(1);
await main.call("render.ready", {});
await editor.call("render.ready", {});
const tReady = performance.now() - t2;
console.log(`startup: imports ${tImport.toFixed(0)} host+apps ${tHost.toFixed(0)} first frame+pipelines ${tReady.toFixed(0)} ms`);
await step(60);
const phase = async (name, n, act) => {
  const rec = { main: [], editor: [] };
  for (let i = 0; i < n; i++) {
    await act?.(i);
    await step(1, rec);
  }
  const p = (a, q) => [...a].sort((x, y) => x - y)[Math.floor(a.length * q)];
  const prof = await editor.call("perf.profile", {});
  console.log(
    `${name}: editor med ${med(rec.editor).toFixed(2)} p95 ${p(rec.editor, 0.95).toFixed(2)} max ${Math.max(...rec.editor).toFixed(2)}; main med ${med(rec.main).toFixed(2)} ms`,
  );
  const last = prof.spans.map((s) => [s.system, s.endMs - s.startMs]).sort((a, b) => b[1] - a[1]).slice(0, 3);
  console.log(`   ${last.map(([s, m]) => `${s} ${m.toFixed(2)}`).join(", ")}`);
};
if (process.env.STARTONLY) process.exit(0);
await phase("idle", 60);
await phase("pointer move", 120, (i) =>
  editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x: 20 + (i * 7) % 250, y: 100 + ((i * 13) % 600) }] }),
);
await phase("wheel over Hierarchy", 120, () =>
  editor.call("editor.input", { events: [{ kind: "pointer", phase: "move", x: 120, y: 300 }, { kind: "wheel", x: 120, y: 300, dy: 60 }] }).catch((e) => {
    if (!globalThis.warned) console.log(e.message.slice(0, 200));
    globalThis.warned = true;
  }),
);
const themes = ["basalt", "glacier", "glacier-light", "glacier-contrast"];
await phase("theme change", 12, (i) => editor.call("editor.run_command", { id: "view.theme", args: { theme: themes[i % 4], persist: false } }));
const { scene } = await main.call("scene.save", {});
const ids = scene.entities.filter((e) => !e.id.startsWith("~")).map((e) => e.id);
await phase("selection change", 40, (i) =>
  editor.call("editor.run_command", { id: "selection.set", args: { entities: [ids[(i * 37) % ids.length]] } }),
);
await phase("world edit", 40, (i) =>
  main.call("world.apply", { ops: [{ op: "mutate", entity: ids[(i * 37) % ids.length], components: { "icicle.Transform": { translation: [i, 1, 2] } } }] }),
);
await phase("spawn (Hierarchy grows)", 20, () => editor.call("editor.run_command", { id: "entity.create-empty" }));
await host.close();
process.exit(0);
