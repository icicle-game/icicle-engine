import { k, t, app } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 }), B = k.defineComponent("g.B", { y: k.u32 });
await t("ring through an App", async () => {
  let go = 0; let parent = 0; const leafs: number[] = [];
  const s = k.defineSystem({ id: "g.kill", params: { cmd: k.commands() }, run({ cmd }: any) { if (go !== 1) return; cmd.despawn(parent); for (const l of leafs) cmd.despawn(l); } });
  const a = await app([A], { [k.Update]: [s] }); const w = a.world; parent = w.spawn([A]); for (let i = 0; i < 450; i++) w.spawn([A], [k.ChildOf, { parent }]); for (let i = 0; i < 120; i++) leafs.push(w.spawn([A]));
  go = 1; a.step(0); go = 2; const es: number[] = []; for (let i = 0; i < 571; i++) es.push(w.spawn([A, { x: i }])); return { distinct: new Set(es).size, of: es.length, wrong: es.filter((e, i) => w.get(e, A).x !== i).length };
});
for (const how of ["forEach", "forEachChunk", "chunks"]) await t("exclusive write through stale Chunk, " + how, async () => {
  const bs: number[] = [];
  const s = k.defineSystem({ id: "g.x", params: { w: k.world(), q: k.query([k.write(A)]) }, run({ w, q }: any) {
    const es: number[] = []; q.forEach((_: any, e: number) => es.push(e)); let first = true;
    const once = () => { if (!first) return; first = false; for (let i = es.length - 1; i >= 256; i--) w.despawn(es[i]); for (let i = 0; i < 600; i++) bs.push(w.spawn([B, { y: 5 }])); };
    if (how === "forEach") q.forEach((a: any) => { once(); a.x = 1; });
    else if (how === "chunks") { for (const c of q.chunks()) { once(); const col = c.column(A); for (let r = 0; r < c.length; r++) col.f32[r * col.stride] = 1; } }
    else q.forEachChunk((c: any, from: number, to: number) => { once(); const col = c.column(A); for (let r = from; r < to; r++) col.f32[r * col.stride] = 1; });
  } });
  const a = await app([A, B], { [k.Update]: [s] }); for (let i = 0; i < 700; i++) a.world.spawn([A, { x: i }]); a.step(0);
  return { corrupted: bs.filter((e) => a.world.get(e, B).y !== 5).length, of: bs.length };
});
// a Commands object kept across runs and recorded into from outside
await t("Commands kept past its run", async () => { let kept: any; let n = 0; const s = k.defineSystem({ id: "g.k", params: { cmd: k.commands() }, run({ cmd }: any) { kept ??= cmd; n++; if (n > 1) kept.spawn([A, { x: n }]); } }); const a = await app([A], { [k.Update]: [s] }); const r: number[] = []; for (let i = 0; i < 3; i++) { a.step(0); r.push(a.world.roots().length); } return r; });
