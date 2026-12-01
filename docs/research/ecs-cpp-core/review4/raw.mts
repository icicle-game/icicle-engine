import { C, mk } from "./lib.mts";
// remove(ChildOf) when its parent is gone (observer of the parent's despawn) & cw retained
const A = C.defineComponent("n.A", { x: C.f32 }); const w = mk([C.ChildOf, A]);
const p = w.spawn(), other = w.spawn([A]), e = w.spawn([C.ChildOf, { parent: p }]), third = w.spawn();
for (const a of w.archetypes) for (const ch of a.chunks) { const c = ch.column(C.ChildOf); if (c) { c.u32[0] = 4000; } } // a write Query did
w.remove(e, C.ChildOf); console.log("roots", w.roots());
