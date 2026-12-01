// node tf.mts <root> <seeds>: random hierarchies, Transforms changed, reparented, orphaned; a digest per seed
import { createHash } from "node:crypto";
const [root, seeds] = process.argv.slice(2);
if (process.env.TS) (globalThis as any).ICICLE_NO_WASM = true;
const C = await import(`${root}/packages/core/src/index.ts`);
for (let seed = 1; seed <= +seeds; seed++) {
  let s = (seed * 2654435761) % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const odd = [0, -0, 1, -1, 0.1, 1e-30, 1e30, Infinity, NaN, 3.3];
  const num = () => (rnd(12) === 0 ? odd[rnd(odd.length)] : (rnd(2001) - 1000) / 37);
  const val = () => ({ ...(rnd(3) && { translation: [num(), num(), num()] }), ...(rnd(2) && { rotation: [num(), num(), num(), num()] }), ...(rnd(2) && { scale: [num(), num(), num()] }) });
  const app = C.createApp({ plugins: [C.TransformPlugin], executor: "single" }); await app.start();
  const w = app.world; const live: number[] = []; const pick = () => live[rnd(live.length)];
  for (let i = 0; i < 40 + rnd(700); i++) { live.push(rnd(12) ? w.spawn([C.Transform, val()]) : w.spawn()); if (rnd(3) && live.length > 1) try { w.insert(live.at(-1), C.ChildOf, { parent: rnd(2) ? pick() : live.at(-2) }); } catch {} }
  const h = createHash("sha256");
  for (let step = 0; step < 40; step++) {
    for (let k = rnd(6); k > 0; k--) { const e = pick(); if (!w.alive(e)) continue; const op = rnd(9);
      try { if (op < 4) w.insert(e, C.Transform, val()); else if (op === 4) w.insert(e, C.ChildOf, { parent: pick() }); else if (op === 5) w.remove(e, C.ChildOf); else if (op === 6) w.remove(e, C.Transform); else if (op === 7 && !rnd(4)) w.despawn(e); else w.query(C.query([C.write(C.Transform)])).forEach((t: any, x: number) => { if (x % 7 === step % 7) t.translation = [num(), num(), num()]; }); } catch {} }
    app.step(1 / 60);
    for (const a of w.archetypes) for (const c of a.chunks) { const g = c.column(C.GlobalTransform); if (g) { const u = new Uint32Array(g.u32.subarray(0, c.length * g.stride)), f = new Float32Array(u.buffer); for (let i = 0; i < u.length; i++) if (f[i] !== f[i]) u[i] = 0x7fc00000; if (process.env.W !== "t") h.update(u); } h.update(new Float64Array(c.entities.subarray(0, c.length))); if (process.env.W !== "m" && c.ticks) h.update(new Uint32Array(c.ticks)); }
  }
  console.log(seed, live.length, h.digest("hex").slice(0, 20)); await app.dispose();
}
process.exit(0);
