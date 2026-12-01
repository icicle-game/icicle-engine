import { createHash } from "node:crypto";
import * as k from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/index.ts";
const K: any = k;
function rng(seed: number) { let s = seed >>> 0; return () => { s = (s + 0x6d2b79f5) >>> 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0); }; }
const module = "file:///home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
for (let seed = 1; seed <= 12; seed++) for (const o of ("icicle-wasm-ecs" === "icicle-wasm-ecs" ? [{ executor: "single" }, { host: nodeHost(), executor: "parallel", workers: 3 }] : [{ executor: "single" }]) as any[]) {
  const app: any = K.createApp({ plugins: [await K.importPlugin({ module, export: "TransformPlugin" })], ...o }); await app.start();
  const w = app.world, r = rng(seed), n = (m: number) => r() % m; let ents: number[] = []; const h = createHash("sha1"); let out = "";
  const t = () => ({ translation: [n(100) / 7, -n(9), 0], rotation: [n(10) / 10, n(10) / 10, 0, n(10) / 9], scale: [n(5) / 3, 1, 1] });
  const all: any[] = [];
  for (let s = 0; s < 50; s++) {
    for (let i = n(s % 10 === 0 ? 1500 : 200); i > 0; i--) {
      const some = () => ents[n(ents.length)] as number; const q = n(12);
      try {
        if (q < 6 || !ents.length) { const l: any[] = [[K.Transform, t()]]; if (n(3) && ents.length) l.push([K.ChildOf, { parent: n(4) ? ents.at(-1) : some() }]); if (n(9) === 0) l.shift(); const e = w.spawn(...l); if (w.alive(e)) ents.push(e); }
        else if (q < 8) w.insert(some(), K.Transform, t());
        else if (q < 9) w.insert(some(), K.ChildOf, { parent: some() });
        else if (q < 10) w.remove(some(), [K.ChildOf, K.Transform, K.GlobalTransform][n(3)]);
        else if (n(3) === 0) w.despawn(some());
      } catch {}
    }
    if (s % 13 === 12) { for (const e of w.roots()) if (w.alive(e)) w.despawn(e); }
    ents = ents.filter((e) => w.alive(e));
    app.step(1 / 60);
    for (const a of w.archetypes) for (const c of a.chunks) { h.update([...c.entities.slice(0, c.length)].join() + [...c.ticks].join()); for (const x of a.components) { const col = c.column(x); if (col) h.update(col.u32.slice(0, c.length * col.stride).join()); } }
  }
  await app.dispose(); console.log(seed, h.digest("hex"));
}
