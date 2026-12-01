// Transform propagation: baseline vs branch, Single, and placeSubtree.
import { createHash } from "node:crypto";
const ROOT = "/home/loki/Workspace/icicle-game/";
function rng(seed: number) { let s = seed >>> 0; return () => { s = (s + 0x6d2b79f5) >>> 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0); }; }
async function run(d: string, seed: number, steps: number) {
  const k: any = await import(`${ROOT}${d}/packages/core/src/index.ts`);
  const T = k.defineTag("g.T"), P = k.defineComponent("g.P", { x: k.f32 });
  const sub = k.defineSystem({ id: "g.sub", on: k.PostUpdate, in: [k.POSE], params: { q: k.query([k.write(k.Transform), k.write(k.GlobalTransform)], { with: [T] }), all: k.query([k.read(k.Transform), k.write(k.GlobalTransform)]), par: k.query([k.read(k.ChildOf)]), h: k.hierarchy() },
    run({ q, all, par, h }: any) { const es: number[] = []; q.forEach((_: any, __: any, e: number) => es.push(e)); for (const e of es.slice(0, 5)) { const r = q.get(e); if (!r) continue; r[0].translation = [1, 2, 3]; const p = par.get(e)?.[0].parent; const pm = p === undefined ? undefined : all.get(p)?.[1].matrix; k.placeSubtree(e, all, h, pm); } } });
  const app = k.createApp({ plugins: [k.TransformPlugin, k.definePlugin({ name: "g", register: [T, P, sub] })], executor: "single" });
  await app.start();
  const w = app.world; const r = rng(seed), n = (m: number) => r() % m;
  let ents: number[] = []; const out: string[] = [];
  const t = () => ({ translation: [n(100) / 7, -n(9), NaN && 0], rotation: [n(10) / 10, n(10) / 10, 0, n(10) / 9], scale: [n(5) / 3, 1, n(40) ? 1 : 0] });
  if (n(2)) { const o = w.spawn([k.ChildOf, { parent: w.spawn() }], [k.Transform]); ents.push(o); }
  for (let s = 0; s < steps; s++) {
    for (let i = n(60); i > 0; i--) {
      ents = ents.length > 900 ? ents.filter((e) => w.alive(e)) : ents;
      const some = () => ents[n(ents.length)] as number; const o = n(10);
      try {
        if (o < 4 || !ents.length) { const l: any[] = [[k.Transform, n(4) ? t() : undefined]]; if (n(3) && ents.length) l.push([k.ChildOf, { parent: n(4) ? ents[ents.length - 1] : some() }]); if (n(5) === 0) l.push([T]); if (n(7) === 0) l.push([P]); if (n(9) === 0) l.shift(); const e = w.spawn(...l); if (w.alive(e)) ents.push(e); }
        else if (o < 6) w.insert(some(), k.Transform, t());
        else if (o < 7) w.insert(some(), k.ChildOf, { parent: some() });
        else if (o < 8) w.remove(some(), [k.ChildOf, k.Transform, k.GlobalTransform, T][n(4)]);
        else if (o < 9 && n(3) === 0) w.despawn(some());
        else w.insert(some(), P);
      } catch { out.push("e"); }
    }
    app.step(1 / 60);
    const h = createHash("sha1");
    for (const a of w.archetypes) for (const c of a.chunks) { h.update([...c.entities.slice(0, c.length)].join() + [...c.ticks].join()); for (const x of a.components) { const col = c.column(x); if (col) h.update(col.u32.slice(0, c.length * col.stride).join()); } }
    out.push(h.digest("hex").slice(0, 10));
  }
  // deep and wide
  let top = w.spawn([k.Transform, t()]); const first = top;
  for (let i = 0; i < 30000; i++) { top = w.spawn([k.Transform, { translation: [1, 0, 0] }], [k.ChildOf, { parent: top }]); if (i % 100 === 0) w.spawn([k.Transform, { translation: [0, 1, 0] }], [k.ChildOf, { parent: top }]); }
  for (let i = 0; i < 30000; i++) w.spawn([k.Transform, { translation: [i, 0, 0] }], [k.ChildOf, { parent: first }], ...(i % 2 ? [[T]] : []) as any);
  app.step(1 / 60); w.insert(top, k.Transform, t()); app.step(1 / 60);
  const h = createHash("sha1");
  for (const a of w.archetypes) for (const c of a.chunks) { const col = c.column(k.GlobalTransform); h.update([...c.ticks].join()); if (col) h.update(col.u32.slice(0, c.length * col.stride).join()); }
  out.push("big" + h.digest("hex").slice(0, 10) + " " + k.worldHash(w).hash);
  await app.dispose();
  return out;
}
let bad = 0;
for (let s = 1; s <= Number(process.argv[2]); s++) { const a = await run("icicle-engine", s, 60), b = await run("icicle-ecs", s, 60); const i = a.findIndex((x, j) => x !== b[j]); if (i >= 0) { bad++; console.log("DIFF", s, i, a[i], b[i]); } }
console.log("bad", bad);
