import * as k from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
const { f32, u32, entity, vec3f, fixedString } = k as any; const K: any = k;
export const A: any = K.defineComponent("f.A", { x: f32, seed: u32 });
export const V: any = K.defineComponent("f.V", { v: vec3f.default([1, 2, 3]), n: u32 });
export const L: any = K.defineComponent("f.L", { to: entity.default(9) });
export const T: any = K.defineComponent("f.T", { s: fixedString(8) }, { track: true });
export const O: any = K.defineObjectComponent("f.O", { serialize: { save: (v: any) => v, load: (v: any) => v } });
export const M: any = K.defineMessage("f.M", { n: u32 });
const all = () => [A, V, L, T, O];
const mk = (s: number) => () => { s = (s + 0x6d2b79f5) | 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32; };
const act = (cmd: any, r: () => number, e: number, st: { temps: number }) => {
  const ent = () => (st.temps && r() < 0.5 ? -1 - ((r() * st.temps) | 0) : e);
  const val = (C: any) => C === A ? { x: r() < 0.1 ? NaN : r() < 0.1 ? -0 : r(), seed: (r() * 1e9) | 0 } : C === V ? (r() < 0.3 ? { n: 4 } : { v: [r(), -0, Infinity], n: 1 }) : C === L ? (r() < 0.2 ? {} : { to: ent() }) : C === T ? { s: r() < 0.3 ? "#é" : "x" } : { o: (r() * 100) | 0, s: "#1", a: [1, 2] };
  const p = r();
  if (p < 0.35) { const cs = all().filter(() => r() < 0.35); const list = cs.map((C) => r() < 0.2 ? [C, ...(C === O ? [{ o: 1 }] : [])] : [C, val(C)]); if (r() < 0.3 && st.temps) list.push([K.ChildOf, { parent: ent() }]); cmd.spawn(...list); st.temps++; }
  else if (p < 0.5) cmd.despawn(ent());
  else if (p < 0.75) { const C = all()[(r() * 5) | 0]; cmd.insert(ent(), C, val(C)); }
  else if (p < 0.9) cmd.remove(ent(), all()[(r() * 5) | 0]);
  else { try { cmd.spawn([A, { x: 1 }], [T, { s: "ok" }]); } catch { cmd.spawn([A, { x: 5, seed: (r() * 1e9) | 0 }]); st.temps++; } }
};
export const P: any = K.definePlugin({ name: "f", register: [A, V, L, T, O, M,
  K.defineSystem({ id: "f.one", on: K.Update, params: { q: K.parallelQuery([K.read(A)], { slicePartitions: 8 }), cmd: K.commands(), m: K.writeMessages(M), log: K.logger() },
    run({ q, cmd, m }: any) { const st = { temps: 0 }; q.forEach((a: any, e: number) => { const r = mk(a.seed + e % 65536); if (r() < 0.5) act(cmd, r, e, st); if (r() < 0.02) m.write({ n: e % 1000 }); }); } }),
  K.defineSystem({ id: "f.two", on: K.Update, params: { q: K.parallelQuery([K.write(V)], { slicePartitions: 8 }), c1: K.commands(), c2: K.commands() },
    run({ q, c1, c2 }: any) { const s1 = { temps: 0 }, s2 = { temps: 0 }; q.forEach((v: any, e: number) => { v.n++; const r = mk(v.n * 7 + e % 65536); if (r() < 0.2) act(c1, r, e, s1); if (r() < 0.2) act(c2, r, e, s2); }); } }),
  K.defineSystem({ id: "f.whole", on: K.Update, params: { q: K.query([K.read(L)]), m: K.readMessages(M), cmd: K.commands() },
    run({ q, m, cmd }: any) { const st = { temps: 0 }; let i = 0; for (const { n } of m) if (i++ < 20) act(cmd, mk(n), 3, st); q.forEach((l: any, e: number) => { const r = mk(e % 99991 + l.to % 100); if (r() < 0.1) act(cmd, r, e, st); }); } }),
] });
