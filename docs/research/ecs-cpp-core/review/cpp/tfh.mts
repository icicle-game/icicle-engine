import { createHash } from "node:crypto";
const [root, a0, b0] = process.argv.slice(2);
if (process.env.TS) (globalThis as any).ICICLE_NO_WASM = true;
const C = await import(`${root}/packages/core/src/index.ts`);
const Tag = C.defineTag("z.T"); const X = C.defineComponent("z.X", { n: C.u32 });
const odd = [0, -0, 1, -1, 0.1, 1e-30, 1e30, Infinity, -Infinity, NaN, 3.3, 1e-45, 3.4e38];
for (let seed = +a0; seed <= +b0; seed++) {
  let s = (seed * 2654435761) % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const num = () => (rnd(20) === 0 ? odd[rnd(odd.length)] : (rnd(2001) - 1000) / 37);
  const val = () => ({ ...(rnd(3) && { translation: [num(), num(), num()] }), ...(rnd(2) && { rotation: [num(), num(), num(), num()] }), ...(rnd(2) && { scale: [num(), num(), num()] }) });
  const late: (() => void)[] = []; let P: any, GW: any;
  const sys = C.defineSystem({ id: "z.late", on: C.PostUpdate, after: ["icicle.transform"], params: { ts: C.query([C.write(C.Transform)]), gs: C.query([C.write(C.GlobalTransform)], { without: [C.Transform] }) }, run({ ts, gs }: any) { if (rnd(4) === 0) gs.forEach((g: any, e: number) => { if (e % 3 === 0) g.matrix = Array.from({ length: 12 }, num); }); if (rnd(5) === 0) ts.forEach((t: any, e: number) => { if (e % 5 === 0) t.translation = [num(), num(), num()]; }); } });
  const app = C.createApp({ plugins: [C.TransformPlugin, C.definePlugin({ name: "z", register: [Tag, X, sys] })], executor: "single" }); await app.start();
  const w = app.world; { const K = await import(`${root}/packages/core/src/kernels.ts`); const m = w.kernels.memory; const st = new Uint32Array(m.buffer, K.HEADER, 64); st[K.H.heap] = 0xd0000000; st[27] = st[28] = 0; w.kernels = K.createKernels(m, w.threadMemory()); } if (seed === +a0 && process.env.V) console.log(!!w.kernels); const live: number[] = []; const pick = () => live[rnd(live.length)];
  for (let i = 0; i < 40 + rnd(1500); i++) { live.push(rnd(12) ? w.spawn([C.Transform, val()], ...(rnd(3) ? [] : [[Tag]]), ...(rnd(3) ? [] : [[X, { n: i }]])) : rnd(2) ? w.spawn([C.GlobalTransform, { matrix: Array.from({ length: 12 }, num) }]) : w.spawn()); if (rnd(3) && live.length > 1) try { w.insert(live.at(-1), C.ChildOf, { parent: rnd(2) ? pick() : live.at(-2) }); } catch {} }
  if (seed % 4 === 0) { let p = pick(); const n = 4000 + rnd(1500); for (let i = 0; i < n; i++) { const c = w.spawn([C.Transform, { translation: [0.1, 0, 0] }], [C.ChildOf, { parent: p }]); live.push(c); if (rnd(1500)) w.spawn([C.Transform, val()], [C.ChildOf, { parent: p }]); p = c; } }
  const h = createHash("sha256");
  for (let step = 0; step < 30; step++) {
    for (let k = rnd(8); k > 0; k--) { const e = pick(); if (!w.alive(e)) continue; const op = rnd(14);
      try { if (op < 4) w.insert(e, C.Transform, val()); else if (op === 4) w.insert(e, C.ChildOf, { parent: pick() }); else if (op === 5) w.remove(e, C.ChildOf); else if (op === 6) w.remove(e, C.Transform); else if (op === 7) w.remove(e, C.GlobalTransform); else if (op === 8 && !rnd(6)) w.despawn(e); else if (op === 9) w.insert(e, C.GlobalTransform, {}); else if (op === 10) w.reorder(e); else if (op === 11) w.remove(e, rnd(2) ? Tag : X); else w.query(C.query([C.write(C.Transform)])).forEach((t: any, x: number) => { if (x % 7 === step % 7) t.translation = [num(), num(), num()]; }); } catch {} }
    app.step(1 / 60);
    for (const a of w.archetypes) for (const c of a.chunks) { const g = c.column(C.GlobalTransform); if (g) { const u = new Uint32Array(g.u32.subarray(0, c.length * g.stride)), f = new Float32Array(u.buffer); for (let i = 0; i < u.length; i++) if (f[i] !== f[i]) u[i] = 0x7fc00000; h.update(u); } h.update(new Float64Array(c.entities.subarray(0, c.length))); h.update(new Uint32Array(c.ticks)); }
    h.update(String(w.stamps(C.GlobalTransform).count > 0));
  }
  console.log(seed, live.length, h.digest("hex").slice(0, 20)); await app.dispose();
}
process.exit(0);
