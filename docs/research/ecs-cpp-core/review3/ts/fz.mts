import { createHash } from "node:crypto";
const ROOT = "";
const load = (d: string) => import(`${ROOT}${d}/packages/core/src/index.ts`);
const loadI = async (d: string, f: string) => import(`${ROOT}${d}/packages/core/src/${f}.ts`);
async function kit(d: string) {
  const [comp, reg, w, cmd, hi, sid, q, msg, hash] = await Promise.all(["component","registry","world","commands","hierarchy","scene-id","query","message","scene"].map((f) => loadI(d, f)));
  const A = comp.defineComponent("g.A", { v: comp.vec3f, m: comp.enumOf("x", "y") });
  const B = comp.defineComponent("g.B", { e: comp.entity, n: comp.u32.default(7) }, { requires: [A], track: true });
  const C = comp.defineTag("g.C", { track: true });
  const D = comp.defineObjectComponent("g.D");
  const E = comp.defineComponent("g.E", { s: comp.fixedString(8), f: comp.f32.default(1.5) }, { requires: [C] });
  const F = comp.defineComponent("g.F", { a: comp.array(comp.f32, 3) }, { track: true });
  const G = comp.defineComponent("g.G", { n: comp.u32, m: comp.u32, e: comp.entity, e2: comp.entity });
  const X = comp.defineComponent("g.X", { n: comp.u32 });
  const U1 = comp.defineComponent("g.U1", { n: comp.u32.default(3), v: comp.vec3f.default([1,2,3]) }), U2 = comp.defineTag("g.U2"), U3 = comp.defineComponent("g.U3", { e: comp.entity, m: comp.mat3x4f }, { requires: [U1] }), U4 = comp.defineTag("g.U4", { requires: [U2] }), U5 = comp.defineComponent("g.U5", { a: comp.array(comp.vec3f, 2), b: comp.vec2u, s: comp.fixedString(4) });
  const cs = [A, B, C, D, E, F, G, hi.ChildOf, sid.SceneId, U1, U2, U3, U4, U5];
  return { comp, reg, w, cmd, hi, sid, q, msg, hash, cs, X };
}
function rng(seed: number) { let s = seed >>> 0; return () => { s = (s + 0x6d2b79f5) >>> 0; let t = Math.imul(s ^ (s >>> 15), 1 | s); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0); }; }
function drive(k: any, seed: number, steps: number): string[] {
  const BAD = false; const r = rng(seed); const n = (m: number) => r() % m;
  const b = k.reg.createRegistryBuilder();
  for (const c of k.cs) b.add(c.id.startsWith("icicle.") ? "icicle" : "g", k.comp.ComponentKind, c);
  const world = k.w.createWorld(b.build(), { chunkRows: [1, 2, 4, 8][n(4)], pageBytes: [128, 256, 1024, 4096][n(4)] });
  const out: string[] = []; let log: string[] = [];
  if (seed % 3 === 0) world.observe = (kind: string, e: number, c: any[]) => log.push(`${kind} ${e} ${c.map((x) => x.id)}`);
  const ents: number[] = [];
  const some = () => ents.length ? ents[n(ents.length)] : 2 ** 40 + n(5);
  const val = (c: any): any => {
    const o = n(12);
    if (c === k.hi.ChildOf) return ents.length ? { parent: some() } : { parent: 2 ** 40 };
    if (o === 0) return undefined;
    if (c.object) return c.id.includes("SceneId") ? `s${n(6)}` : { k: n(100) };
    switch (c.id) {
      case "g.A": return o === 1 && BAD ? { m: "bad" } : o === 2 ? null : { v: [n(9), n(9), NaN], m: n(2) ? "x" : "y" };
      case "g.B": return { e: some(), ...(n(2) ? { n: n(50) } : {}) };
      case "g.E": return o === 1 && BAD ? { s: "waaaaaaaaaay too long" } : { s: `t${n(99)}`, f: n(3) ? n(9) / 3 : -0 };
      case "g.F": return { a: [n(9), n(9), n(9)] };
      case "g.U1": return { n: n(9), v: [n(3), n(3), -0] }; case "g.U3": return { e: some(), m: Array.from({length: 12}, () => n(4)) }; case "g.U5": return { a: [[1,n(4),3],[n(3),5,6]], b: [n(9), n(9)], s: "q" + n(9) };
      case "g.G": return { n: n(99), e: some(), e2: some() };
      default: return c === k.hi.ChildOf ? { parent: some() } : {};
    }
  };
  const list = () => { const l: any[] = []; for (let i = n(6); i > 0; i--) { const c = n(60) === 0 ? k.X : k.cs[n(k.cs.length)]; l.push([c, val(c)]); } return l; };
  const qs = [
    world.query(k.q.query([k.q.read(k.cs[0])], { changed: [k.cs[0]] })),
    world.query(k.q.query([k.q.write(k.cs[0]), k.q.opt(k.cs[1])])),
    world.query(k.q.query([k.q.read(k.cs[6])], { changed: [k.cs[6], k.cs[0]], without: [k.cs[2]] })),
    world.query(k.q.query([k.q.write(k.cs[6])], { with: [k.cs[2]] })),
    world.query(k.q.query([], { changed: [k.cs[7]] })), world.query(k.q.query([k.q.write(k.cs[9]), k.q.read(k.cs[11]), k.q.opt(k.cs[13]), k.q.read(k.cs[9])], { changed: [k.cs[11]] })), world.query(k.q.query([], { without: [k.cs[10]] })),
    world.query(k.q.query([k.q.read(k.cs[3]), k.q.write(k.cs[5])])),
  ];
  const isNew = !k.cmd.createCommandBuffer; let buffers: any[] = []; let buffer: any; const kept = isNew && k.cmd.createWordCommands(world); const open = () => { if (isNew) { if (buffers.length === 0) buffers.push(kept); else kept.mark(); buffer = kept; } else { buffer = k.cmd.createCommandBuffer(); buffers.push(buffer); } };
  const op = () => {
    const o = n(100);
    if (o < 28) { const e = world.spawn(...list()); ents.push(e); return `spawn ${e}`; }
    if (o < 48) { const c = k.cs[n(k.cs.length)]; world.insert(some(), c, val(c)); return "ins"; }
    if (o < 60) { world.remove(some(), k.cs[n(k.cs.length)]); return "rem"; }
    if (o < 74) { const e = some(); world.despawn(e); ents.splice(ents.indexOf(e), 1); return "desp"; }
    if (o < 76) { world.reorder(some(), n(2) ? some() : undefined); return "reo"; }
    if (o < 78) { world.tick = (world.tick + 1 + n(3)) >>> 0; return "tick"; }
    if (o < 90) {
      const q = qs[n(qs.length)] as any; const m = n(6); const e = some();
      if (m === 0) return `any ${q.any()}`;
      if (m === 1) return `has ${q.has(e)}`;
      if (m === 2) { const g = q.get(e); return `get ${g && JSON.stringify(g.map((x: any) => x && { a: x.n, v: x.v, k: x.k }))}`; }
      if (m === 3) { const loc: any = { chunk: undefined, row: 0 }; const ok = q.locate(e, loc); return `loc ${ok} ${loc.row} ${loc.chunk?.entities?.slice(0, loc.chunk.length)}`; }
      if (m === 4) { const s: any[] = []; q.forEach((...a: any[]) => s.push(a.at(-1))); return `each ${s}`; }
      if (n(2)) { const p = 1 + n(4); const ss = q.slices(p); if (isNew) { const c = q.sliceCount(p); if (c !== ss.length) return "SLICECOUNT"; const f = c >> 1; if (JSON.stringify(q.slicesIn(0, f, p).concat(q.slicesIn(f, c, p)).map((x: any) => [x[0].id, x[1].id, x[2], x[3]])) !== JSON.stringify(ss.map((x: any) => [x[0].id, x[1].id, x[2], x[3]]))) return "SLICESIN"; } return `slices ${ss.map((x: any) => [x[0].id, x[1].entities[0], x[2], x[3]].join()).join("|")}`; }
      return `chunks ${[...q.chunks()].map((c: any) => [...c.entities.subarray(0, c.length)].join()).join("|")}`;
    }
    if (o < 97) {
      const fastOnly = n(2) === 0; const pick = () => fastOnly ? [k.cs[0], k.cs[6], ...k.cs.slice(9)][n(7)] : k.cs[n(k.cs.length)]; buffers = []; for (let sl = 1 + n(3); sl > 0; sl--) { open(); const tmp: number[] = [];
      const tgt = () => n(3) && tmp.length ? tmp[n(tmp.length)] as number : some();
      for (let i = n(12); i > 0; i--) {
        const p = n(6);
        if (p < 3) tmp.push(buffer.spawn(...(fastOnly ? Array.from({ length: n(5) }, () => { const c = pick(); return [c, val(c)]; }) : list()).map(([c, v]: any) => [c, v && typeof v === "object" && "e" in v ? { ...v, e: tgt() } : c === k.hi.ChildOf ? { parent: tgt() } : v])));
        else if (p === 3) { const c = pick(); buffer.insert(tgt(), c, val(c)); }
        else if (p === 4) buffer.remove(tgt(), pick());
        else buffer.despawn(tgt());
      }
      }
      for (const b of buffers) b.replay(world); return "replay";
    }
    if (o < 98) { for (const e of world.roots()) if (world.alive(e)) world.despawn(e); ents.length = 0; return "wipe"; }
    for (let i = 0; i < 12; i++) ents.push(world.spawn(...[[k.cs[n(7)]]] as any)); if (n(3) === 0) world.messages.endStep(); return "burst";
  };
  for (let i = 0; i < steps; i++) {
    let res: string; log = [];
    try { res = op(); } catch (e) { res = `ERR ${(e as Error).message}`; }
    const fatal = res.startsWith("ERR") && !/not alive|sibling|cannot be a child|not a temporary|not registered/.test(res);
    const h = createHash("sha1");
    let hash = "";
    for (const a of world.archetypes) {
      h.update(a.components.map((c: any) => c.id).join() + ";");
      for (const c of a.chunks) {
        h.update(`[${c.length}:${[...c.entities.slice(0, c.length)]}:${[...c.ticks]}]`);
        for (const x of a.components) {
          const col = c.column(x); if (col) h.update(col.u32.slice(0, c.length * col.stride).join());
          const o = c.objects?.(x); if (o && x.object) h.update(JSON.stringify(Array.from(o)));
        }
      }
    }
    if (!fatal) h.update(world.roots().join());
    for (const e of ents) h.update(world.alive(e) ? `${e}>${world.children(e)}` : "-");
    for (const c of k.cs) if (c.track) for (const m of [k.msg.added(c), k.msg.removed(c)]) { const [f, t] = world.messages.live(m); h.update(`${f},${t}:` + [...world.messages.read(m, f, t)].map((x: any) => x.entity).join()); }
    for (const id of [...world.sceneIds.keys()]) h.update(`${id}=${world.sceneIds.get(id)}`);
    if (i % 25 === 0) { try { hash = k.hash.worldHash(world).hash; } catch (e) { hash = (e as Error).message; } }
    out.push(`${res} ${log.join(";")} ${h.digest("hex").slice(0, 12)} ${hash}`); if (fatal) break;
  }
  
  return out;
}
const base = await kit("/home/loki/.cache/icicle-ecs/base"), br = await kit("/home/loki/Workspace/icicle-game/icicle-ecs-core");
const N = Number(process.argv[2] ?? 200), S = Number(process.argv[3] ?? 600);
let errs = 0, more = 0, less = 0, maxd = 0; const kinds = new Map<string, number>();
for (let s = Number(process.argv[4]); s < Number(process.argv[4])+N; s++) {
  const a = drive(base, s, S), b = drive(br, s, S);
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) { console.log("DIFF seed", s, "step", i, "\n", a[i], "\n", b[i]); errs++; break; }
  for (const l of a) { const k = l.startsWith("ERR") ? l.replace(/\d+/g, "#").slice(0, 60) : l.split(" ")[0]; kinds.set(k!, (kinds.get(k!) ?? 0) + 1); }
  const d = (b as any).pages - (a as any).pages; if (d > 0) more++; if (d < 0) less++; maxd = Math.max(maxd, d);
}
console.log("done", N, "diffs", errs, "pages more/less/max", more, less, maxd); console.log([...kinds].sort((a, b) => b[1] - a[1]).slice(0, 30));
