// Random Commands where memory, Chunks or Messages run short: rows == linked, and Lifecycle Messages say who has what.
import { C, mk, cw, root, added, removed } from "./lib.mts";
const { H, HEADER } = await import(`${root}/packages/core/src/kernels.ts`);
const { ChildOf } = C; const P = C.defineComponent("a.P", { n: C.u32 }, { track: true }), Q = C.defineTag("b.Q", { track: true }), A = C.defineComponent("c.A", { m: C.vec4f }), R = C.defineComponent("d.R", { x: C.u32 }, { requires: [Q] });
const tr = [P, Q, ChildOf]; let fulls = 0, bad = 0, says = 0;
for (let seed = 1; seed <= 300; seed++) {
  let s = seed * 2654435761 % 2 ** 32; const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 2 ** 32; return Math.floor(s / 2 ** 32 * n); };
  const memory = new WebAssembly.Memory({ initial: 256, maximum: 256, shared: true });
  const w = mk([ChildOf, P, Q, A, R], { memory, pageBytes: 4096, chunkRows: 2 ** rnd(7) }); const h = new Uint32Array(memory.buffer, HEADER, 64);
  const has = new Map(tr.map((t) => [t, new Set<number>()])); const at = new Map<any, number>();
  const root0 = w.spawn(); let live: number[] = [root0]; const real = h[H.heap];
  for (let step = 0; step < 60; step++) {
    if (rnd(6) === 0) h[H.heap] = Math.max(h[H.heap]!, 2 ** 24 - 64 - rnd(40) * 1024);
    if (rnd(6) === 0) h[H.chunkLimit] = h[H.chunkLimit - 1 - 0] !== undefined ? Math.max(1, w.archetypes.reduce((n: number, a: any) => n + a.chunks.length, 0) + rnd(4)) : 0;
    else if (rnd(6) === 0) h[H.chunkLimit] = 2 ** 18;
    const c = cw(w), temps: number[] = []; const any = () => temps.length && rnd(2) ? temps[rnd(temps.length)] : live[rnd(live.length)] ?? root0;
    const n = rnd(5) ? rnd(60) : 1500;
    for (let k = 0; k < n; k++) { const o = rnd(10);
      if (o < 5) temps.push(c.spawn(...[[P, { n: k }], [Q], [A, { m: [1, 2, 3, 4] }], [R, { x: 1 }], [ChildOf, { parent: live[rnd(live.length)] ?? root0 }]].filter(() => rnd(2)) as any));
      else if (o < 8) { const e = any(); if (e !== root0) c.despawn(e); } else if (o === 8) c.insert(any(), [A, P, R, Q][rnd(4)], undefined); else c.remove(any(), [A, P, R, Q][rnd(4)]);
      if (rnd(20) === 0 && 0) c.mark(); }
    try { c.replay(); } catch (e) { if (!/full/.test(String(e))) { console.log(seed, step, e); bad++; break; } fulls++; }
    live = w.archetypes.flatMap((a: any) => a.chunks.flatMap((x: any) => [...x.entities.subarray(0, x.length)]));
    const l = [...w.roots()]; for (let i = 0; i < l.length && i < 1e6; i++) l.push(...w.children(l[i]));
    if (JSON.stringify([...live].sort()) !== JSON.stringify([...l].sort())) { console.log(seed, step, "rows", live.length, "linked", l.length); bad++; break; }
    if (new Set(live.map((e) => e >>> 0)).size !== live.length) { console.log(seed, "twice"); bad++; break; }
    for (const t of tr) { // order between added and removed of one Entity is by generation, so sets suffice
      const set = has.get(t)!; const cnt = new Map<number, number>();
      for (const [m, d] of [[added(t), 1], [removed(t), -1]] as const) { const [f, e] = w.messages.live(m); for (const v of w.messages.read(m, Math.max(f, at.get(m) ?? 0), e)) { says++; cnt.set(v.entity, (cnt.get(v.entity) ?? 0) + d); } at.set(m, e); }
      for (const [e, d] of cnt) { if (d === 1) { if (set.has(e)) { console.log(seed, step, t.id, "added twice", e); bad++; } set.add(e); } else if (d === -1) { if (!set.delete(e)) { console.log(seed, step, t.id, "removed not had", e); bad++; } } else if (d) { console.log(seed, step, t.id, "count", d); bad++; } }
      const now = live.filter((e) => w.get(e, t) !== undefined);
      if (now.length !== set.size || now.some((e) => !set.has(e))) { console.log(seed, step, t.id, "has", now.length, "said", set.size); bad++; step = 99; break; }
    }
    if (rnd(3) === 0) w.messages.endStep();
    if (bad > 8) process.exit();
  }
}
console.log("fulls", fulls, "says", says, "bad", bad);
