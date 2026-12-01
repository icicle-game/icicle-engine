import { C, mk, cw } from "./lib.mts";
const A = C.defineComponent("n.A", { x: C.f32 });
const w = mk([C.ChildOf, A]); const c = cw(w), d = cw(w);
const bystander = w.spawn([A, { x: 99 }]);
let once = true;
w.observe = (k: string, e: number) => { if (k === "spawn" && once) { once = false; d.spawn([A, { x: 50 }]); d.spawn([A, { x: 51 }]); d.replay(w); } };
const a = c.spawn([A, { x: 1 }]); const b = c.spawn([A, { x: 2 }]);
c.insert(a, A, { x: 10 }); c.insert(b, A, { x: 20 });
try { c.replay(w); } catch (e) { console.log(String(e)); }
console.log(w.roots().map((e: number) => w.get(e, A).x));
