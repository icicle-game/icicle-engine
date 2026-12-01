import { builderOf, core } from "./lib.mts";
const m = await core(); const { c, w, h, cmd, k } = m; const kinds = k ? ["ts", "wasm", "obs"] : ["ts"];
const A = c.defineComponent("t.A", { x: c.f32.default(3) }), B = c.defineComponent("t.B", { v: c.vec3f, n: c.u32 });
const L = c.defineComponent("t.L", { to: c.entity.default(5), n: c.u32 });
const P = c.defineComponent("t.P", { q: c.array(c.vec4f, 8) });
const T = c.defineComponent("t.T", { s: c.fixedString(8), k: c.enumOf("a", "b") }, { track: true });
const G = c.defineTag("t.G"), GT = c.defineTag("t.GT", { track: true });
const O = c.defineObjectComponent("t.O");
const Q = c.defineComponent("t.Q", { n: c.i32 }, { requires: [A, G] });
const QT = c.defineComponent("t.QT", { n: c.i32 }, { requires: [T] });
const all = [A, B, L, P, T, G, GT, O, Q, QT];
const rng = (s: number) => () => { s = (s + 0x6d2b79f5) | 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32; };
const opts = (r: any) => ({ chunkRows: [1, 2, 8, 256][(r() * 4) | 0], pageBytes: [4096, 16384, 65536, 2 ** 20][(r() * 4) | 0] });
function make(kind: string, o: any) {
  const memory = kind === "ts" ? undefined : k.pageMemory();
  const world = w.createWorld(builderOf(m, all), { ...o, memory, shared: true });
  if (kind === "obs") world.observe = () => {};
  return world;
}
const val = (C: any, r: any, ent: () => number) => {
  if (r() < 0.2) return undefined; if (r() < 0.05) return null;
  const f = () => [NaN, -0, 1.5, r() * 100, Infinity][(r() * 5) | 0];
  switch (C) {
    case A: return { x: r() < 0.1 ? undefined : f() }; case B: return { v: [f(), f(), f()], n: (r() * 1e6) | 0 };
    case L: return { to: r() < 0.2 ? undefined : ent(), n: 3 }; case P: return { q: Array.from({ length: 8 }, () => [f(), 1, 2, f()]) };
    case T: return { s: ["", "é", "abcd"][(r() * 3) | 0], k: r() < 0.5 ? "a" : "b" }; case O: return { o: (r() * 100) | 0 };
    case Q: case QT: return { n: (r() * 10) | 0 }; case h.ChildOf: return { parent: ent() };
  }
};
function script(world: any, seed: number, steps: number, per: number) {
  const r = rng(seed); const ents: number[] = []; const errs: string[] = []; const MAIN = !cmd.createWordCommands; let bufs: any[] = []; const fresh = () => { const x = cmd.createCommandBuffer(); bufs.push(x); return x; }; let b: any = MAIN ? fresh() : cmd.createWordCommands(world);
  const dump = () => {
    let hsh = 2166136261; const mix = (x: number) => { hsh = Math.imul(hsh ^ (x | 0), 16777619) >>> 0; };
    let n = 0;
    for (const a of world.archetypes) { mix(a.id); for (const i of a.infos) mix(i.dense); for (const ch of a.chunks) { mix(ch.length); for (let i = 0; i < ch.length; i++) { n++; mix(ch.entities[i] % 2 ** 32); mix(ch.entities[i] / 2 ** 32);
      a.infos.forEach((inf: any, s: number) => { const col = inf.c.object ? undefined : ch.column(inf.c); if (col) for (let q = 0; q < col.stride; q++) mix(col.u32[i * col.stride + q]); else if (inf.c.object) mix(ch.objects(inf.c)[i]?.o ?? -1); }); }
      a.infos.forEach((_: any, s: number) => mix(ch.ticks[s])); } }
    const roots = world.roots(); for (const e of roots) { mix(e % 2 ** 32); for (const ch of world.children(e)) mix(ch % 2 ** 32); }
    return n + ":" + roots.length + ":" + hsh;
  };
  const out: string[] = [];
  for (let s = 0; s < steps; s++) {
    world.tick = s + 1;
    let temps = 0; const n = (r() * per) | 0;
    const ent = () => { const p = r(); if (temps && p < 0.4) return -1 - ((r() * temps) | 0); if (p < 0.95 && ents.length) return ents[(r() * ents.length) | 0]; return (r() * 50) | 0; };
    for (let i = 0; i < n; i++) {
      const p = r();
      try {
        if (p < 0.02) { if (MAIN) b = fresh(); else b.mark(); temps = 0; }
        else if (p < 0.5) { const cs = all.filter(() => r() < 0.2); if (r() < 0.1 && temps) cs.push(h.ChildOf); if (r() < 0.05 && cs[0]) cs.push(cs[0]); if (r()<0.3) cs.reverse();
          b.spawn(...cs.map((C: any) => { const v = C === h.ChildOf ? { parent: ent() } : val(C, r, ent); return v === undefined ? [C] : [C, v]; })); temps++; }
        else if (p < 0.6) b.despawn(ent());
        else if (p < 0.85) { const C = all[(r() * all.length) | 0]; const v = C === h.ChildOf ? { parent: ent() } : val(C, r, ent); v === undefined ? b.insert(ent(), C) : b.insert(ent(), C, v); }
        else if (p < 2) b.remove(ent(), r() < 0.1 ? h.ChildOf : all[(r() * all.length) | 0]);
        else b.spawn([T, { s: "waytoolongforit", k: "a" }], [A, { x: 1 }]);
      } catch (e) { errs.push("R" + String(e)); }
    }
    try { if (MAIN) { for (const x of bufs) x.replay(world); bufs = []; b = fresh(); } else b.replay(world); } catch (e) { errs.push("P" + String(e)); }
    ents.length = 0; for (const a of world.archetypes) for (const ch of a.chunks) for (let i = 0; i < ch.length; i++) ents.push(ch.entities[i]);
    if (ents.length > 6000) for (const e of ents.splice(0, 3000)) if (world.alive(e)) world.despawn(e);
    for (let i = ents.length - 1; i >= 0; i--) if (!world.alive(ents[i])) ents.splice(i, 1);
    out.push(dump());
  }
  return JSON.stringify({ out, errs });
}
let bad = 0, errs = 0; const N = +(process.argv[2] ?? 30), big = process.argv[3] === "big";
for (let seed = 1; seed <= N; seed++) {
  const o = big ? {} : opts(rng(seed * 77));
  const res = kinds.map((kind) => script(make(kind, o), seed, big ? 3 : 25, big ? 60000 : 300));
  errs += JSON.parse(res[0]).errs.length;
  if (process.env.OUT) console.log("SEED", seed, res[0]); for (const i of kinds.length > 1 ? [1, 2] : []) if (res[i] !== res[0]) { bad++; const [a, b] = [JSON.parse(res[0]), JSON.parse(res[i])]; const at = a.out.findIndex((x: string, j: number) => x !== b.out[j]); console.log("DIFF seed", seed, ["", "wasm", "obs"][i], JSON.stringify(o), "step", at, a.out[at], b.out[at], a.errs.length, b.errs.length, a.errs.find((x: string, j: number) => x !== b.errs[j])); }
}
console.log("seeds", N, "diffs", bad, "errors thrown alike", errs);
