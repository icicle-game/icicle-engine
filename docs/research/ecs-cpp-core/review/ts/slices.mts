import { mk, k, t } from "./lib.mts";
import { createHash } from "node:crypto";
const A = k.defineComponent("g.A", { x: k.f32 }); const tags = Array.from({ length: 10 }, (_, i) => k.defineTag("g.T" + i));
const w = mk([A, ...tags], { chunkRows: 4, pageBytes: 4096 }); w.tick = 1; let s = 1; const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor(s / 4294967296 * n); };
const { bindQuery } = await import(process.argv[2] + "/packages/core/src/query.ts");
const q = bindQuery(w, k.query([k.read(A)])); const live: number[] = []; const h = createHash("md5"); let mx = 0;
for (let i = 0; i < 1500; i++) {
  for (let j = 0; j < 6; j++) { if (live.length && rnd(5) === 0) w.despawn(live.splice(rnd(live.length), 1)[0]); else { const b = rnd(i < 500 ? 8 : 1024); live.push(w.spawn([A, { x: i }], ...tags.filter((_, n) => b >> n & 1).map((x) => [x]))); } }
  for (const p of [1, 2, 4, 64]) { const sl = q.slices(p); const n = sl.length; if (q.sliceCount) { const parts = [0, n >> 2, n >> 1, n].flatMap((f, ix, a) => ix < 3 ? q.slicesIn(f, a[ix + 1], p) : []); if (q.sliceCount(p) !== n || parts.length !== n || parts.some((x: any, ix: number) => x[1] !== sl[ix][1] || x[2] !== sl[ix][2] || x[3] !== sl[ix][3])) console.log("BAD", i, p); }
    h.update(JSON.stringify(sl.map(([a, c, f, to]: any) => [a.id, c.entities[f], f, to]))); }
  mx = Math.max(mx, w.archetypes.length);
}
console.log(mx, live.length, h.digest("hex"));
