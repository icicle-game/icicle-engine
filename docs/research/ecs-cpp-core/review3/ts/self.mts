import { mk, cb, k } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 });
for (const how of ["direct", "cmd"]) for (const v of [undefined, { parent: 0 }]) {
  const w = mk([A, k.ChildOf]); w.tick = 1; let r: any = [];
  const t = (f: any) => { try { r.push(f()); } catch (e) { r.push(String(e).slice(0, 80)); } };
  if (how === "direct") t(() => w.spawn([k.ChildOf, v])); else { const c = cb(w); c.spawn([k.ChildOf, v]); t(() => c.replay(w)); }
  t(() => w.alive(0)); t(() => w.roots()); t(() => w.alive(0) && w.archetypes.flatMap((a: any) => a.chunks.map((c: any) => c.length)));
  t(() => w.spawn()); t(() => w.alive(0) && w.despawn(0)); t(() => w.roots());
  console.log(how, JSON.stringify(v), JSON.stringify(r));
}
