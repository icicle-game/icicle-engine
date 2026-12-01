import { mk, cb, k } from "./lib.mts";
const A = k.defineComponent("g.A", { x: k.f32 });
const t0 = performance.now();
for (let i = 0; i <= 3000; i++) { const w = mk([A]); for (let j = 0; j < 3; j++) w.spawn([A]); if (i % 500 === 0) console.log(i, (process.memoryUsage().rss / 1e6) | 0); await null; }
