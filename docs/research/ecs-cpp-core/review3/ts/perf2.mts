import { mk, cb, k } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32, v: k.vec3f }), P2 = k.defineComponent("g.P", { q: k.vec4f }), O = k.defineObjectComponent("g.O"), T = k.defineTag("g.T", { track: true });
const all = [A, O, T, k.ChildOf]; const N = 100000;
const only = process.argv[4];
for (const [name, f] of Object.entries({
  object: (c: any) => { for (let i = 0; i < N; i++) c.spawn([A, { x: i }], [O, i]); },
  tracked: (c: any) => { for (let i = 0; i < N; i++) c.spawn([A, { x: i }], [T]); },
  childOf: (c: any, p: number) => { for (let i = 0; i < N; i++) c.spawn([A, { x: i }], [k.ChildOf, { parent: p }]); },
})) { if (only && only !== name) continue; const rec: number[] = [], rep: number[] = [];
  for (let r = 0; r < 11; r++) { const w = mk(all); w.tick = 1; const c = cb(w), p = w.spawn(); const a = performance.now(); f(c, p); const b = performance.now(); c.replay(w); const d = performance.now(); rec.push(b - a); rep.push(d - b); }
  const m = (x: number[]) => x.sort((a, b) => a - b)[5]!.toFixed(1); console.log(name, "record", m(rec), "replay", m(rep), "both", (Number(m(rec)) + Number(m(rep))).toFixed(1)); }
