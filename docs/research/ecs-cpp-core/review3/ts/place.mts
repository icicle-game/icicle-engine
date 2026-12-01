import { k, t, app } from "./lib.mts";
import { createHash } from "node:crypto";
let s = 7; const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor(s / 4294967296 * n); };
const odd = [0, -0, NaN, Infinity, 1e30, 1e-40, -1]; const num = () => rnd(10) ? (rnd(2000) - 1000) / 37 : odd[rnd(7)];
const arr = (n: number) => Array.from({ length: n }, num);
const val = () => ({ ...(rnd(3) && { translation: arr(3) }), ...(rnd(2) && { rotation: arr(4) }), ...(rnd(2) && { scale: arr(3) }) });
const fmt = (a: any) => Array.from(a, (x: any) => Object.is(x, -0) ? "-0" : String(x)).join();
await t("globalMatrix", () => { const h = createHash("md5"); let p: any; for (let i = 0; i < 20000; i++) { const m = k.globalMatrix(val(), rnd(3) ? p : rnd(2) ? undefined : Float32Array.from(arr(12))); h.update(fmt(m)); p = rnd(4) ? m : undefined; } return h.digest("hex"); });
for (let seed = 1; seed <= 25; seed++) await t("place " + seed, async () => {
  s = seed * 77777; const Skip = k.defineTag("g.Skip"); const h = createHash("md5"); const ents: number[] = [];
  const sys = k.defineSystem({ id: "g.pose", in: [k.POSE], on: k.PostUpdate, params: { nodes: k.query([k.read(k.Transform), k.write(k.GlobalTransform)], { without: [Skip] }), all: k.query([k.write(k.Transform)]), changed: k.query([k.read(k.GlobalTransform)], { changed: [k.GlobalTransform] }), hi: k.hierarchy() },
    run({ nodes, all, changed, hi }: any) { for (let i = 0; i < 6; i++) { const e = ents[rnd(ents.length)]!; const tr = all.get(e)?.[0]; if (tr && rnd(2)) tr.translation = arr(3); k.placeSubtree(e, nodes, hi, rnd(2) ? arr(12) : rnd(2) ? Float32Array.from(arr(12)) : undefined); } const c: any[] = []; changed.forEach((g: any, e: number) => c.push(e, fmt(g.matrix))); h.update(c.join()); } });
  const p = k.definePlugin({ name: "g", register: [Skip, sys] }); const a = k.createApp({ plugins: [k.TransformPlugin, p] }); await a.start(); const w = a.world;
  for (let i = 0, n = 30 + rnd(900); i < n; i++) { const x: any[] = [[k.Transform, val()]]; if (!rnd(15)) x.pop(); if (!rnd(12)) x.push([Skip]); if (ents.length && rnd(8)) x.push([k.ChildOf, { parent: ents[rnd(2) ? ents.length - 1 : rnd(ents.length)] }]); ents.push(w.spawn(...x)); }
  for (let i = 0; i < 8; i++) { for (let j = 0; j < 3; j++) { const e = ents[rnd(ents.length)]!; if (!w.alive(e)) continue; try { if (rnd(3) === 0) w.remove(e, k.Transform); else if (rnd(3)) w.insert(e, k.ChildOf, { parent: ents[rnd(ents.length)] }); else w.insert(e, k.Transform, val()); } catch {} } a.step(0.016); }
  for (const e of ents) if (w.alive(e)) { const g = w.get(e, k.GlobalTransform); if (g) h.update(fmt(g.matrix)); }
  return h.digest("hex");
});
