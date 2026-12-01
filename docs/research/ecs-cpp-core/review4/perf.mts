import { C, mk, cw } from "./lib.mts";
const run = (name: string, nt: number, f: (w: any, c: any, T: any[], A: any, es: number[]) => () => void, n = 200000) => {
  const T = Array.from({ length: nt }, (_, i) => C.defineComponent(`p.T${i}`, { x: C.f32 }, { track: true }));
  const A = C.defineComponent("p.A", { x: C.f32 }), Bc = C.defineComponent("p.B", { x: C.f32 });
  const w = mk([C.ChildOf, A, Bc, ...T]); (w as any).B = Bc;
  for (const t of T) w.spawn([t]);
  const es = Array.from({ length: 64 }, (_, i) => w.spawn([A, { x: i }]));
  const c = cw(w); const go = f(w, c, T, A, es);
  let best = 1e9; for (let r = 0; r < 7; r++) { const t0 = performance.now(); for (let i = 0; i < n / 7; i++) { go(); if (i % 4 === 0) w.messages.endStep(); } best = Math.min(best, performance.now() - t0); }
  console.log(name.padEnd(46), nt, (best / (n / 7) * 1e3).toFixed(3), "us");
};
for (const nt of [0, 20, 60]) {
  run("1 insert same archetype", nt, (w, c, T, A, es) => { let i = 0; return () => { c.insert(es[i++ & 63], A, { x: 1 }); c.replay(w); }; });
  run("3 inserts", nt, (w, c, T, A, es) => { let i = 0; return () => { for (let k = 0; k < 3; k++) c.insert(es[i++ & 63], A, { x: 1 }); c.replay(w); }; });
  run("spawn+despawn untracked", nt, (w, c, T, A) => () => { c.despawn(c.spawn([A, { x: 1 }])); c.replay(w); });
  if (nt) {
    run("spawn+despawn tracked", nt, (w, c, T, A) => () => { c.despawn(c.spawn([T[0], { x: 1 }])); c.replay(w); });
    run("insert+remove tracked", nt, (w, c, T, A, es) => { let i = 0; return () => { const e = es[i++ & 63]; c.insert(e, T[0], { x: 1 }); c.remove(e, T[0]); c.replay(w); }; });
    run("(insert A, insert T, insert A, remove T) x50", nt, (w, c, T, A, es) => () => { for (let i = 0; i < 50; i++) { const e = es[i]; c.insert(e, A, { x: 1 }); c.insert(e, T[1], { x: 1 }); c.insert(e, A, { x: 2 }); c.remove(e, T[1]); } c.replay(w); }, 7000);
    run("spawn tracked x1000, despawn", nt, (w, c, T, A, es) => () => { const m = []; for (let i = 0; i < 1000; i++) m.push(c.spawn([T[0], { x: 1 }])); for (const e of m) c.despawn(e); c.replay(w); }, 1400);
    run("spawn 20 tracked x100, despawn", nt, (w, c, T, A, es) => () => { const m = []; for (let i = 0; i < 100; i++) m.push(c.spawn(...T.slice(0, 20).map((t) => [t, { x: 1 }]))); for (const e of m) c.despawn(e); c.replay(w); }, 1400);
    run("reparent x100", nt, (w, c, T, A, es) => { let j = 0; return () => { j++; for (let i = 2; i < 64; i++) c.insert(es[i], C.ChildOf, { parent: es[j & 1] }); c.replay(w); }; }, 7000);
  }
}
