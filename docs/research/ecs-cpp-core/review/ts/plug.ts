const root = (globalThis as any).ROOT ?? process.env.ROOT;
const k: any = await import(`${root}/packages/core/src/index.ts`);
export const A = k.defineComponent("f.A", { x: k.f32.default(3), e: k.entity, id: k.u32 });
export const V = k.defineComponent("f.V", { v: k.vec3f.default([1, 2, 3]), m: k.mat2x3f, en: k.enumOf("p", "q", "r").default("q"), s: k.fixedString(8), ar: k.array(k.vec2i.default([4, 5]), 2), d: k.entity.default(7) });
export const B = k.defineComponent("f.B", { n: k.u32 }, { requires: [V] });
export const Tr = k.defineComponent("f.Tr", { z: k.f32, o: k.entity }, { track: true });
export const O = k.defineObjectComponent("f.O", { serialize: { save: (v: any) => v, load: (v: any) => v } });
export const tags = [0, 1, 2, 3].map((i) => k.defineTag(`f.T${i}`));
export const Plan = k.defineResource("f.Plan", { step: k.u32, fail: k.u32 });
const mix = (...ns: number[]) => { let h = 2166136261; for (const n of ns) { h = Math.imul(h ^ n, 16777619); h = Math.imul(h ^ (h >>> 15), 0x2c1b3c6d); } return (h ^ (h >>> 13)) >>> 0; };
const act = (cmd: any, r: number, e: number, id: number, o: any) => {
  const t = tags[r >>> 4 & 3];
  switch (r % 23) {
    case 0: cmd.insert(e, t); break;
    case 1: cmd.remove(e, t); break;
    case 2: case 17: case 18: case 19: if (r & 4096) cmd.despawn(e); break;
    case 3: { const c = cmd.spawn([A, { id: r, e }], [t]); cmd.insert(c, V, { v: [r, NaN], s: "s" + (r % 99) }); if (r & 64) cmd.insert(c, A, { id: r, e: c }); break; }
    case 4: { const p = cmd.spawn([A, { id: r }]); cmd.spawn([A, { id: r + 1, e: p }], [k.ChildOf, { parent: p }]); break; }
    case 5: cmd.insert(e, V, { m: [1, 2, 3, 4, 5, -0], en: "r", ar: [[r & 7, 2], [r & 3]], d: e }); break;
    case 6: cmd.insert(e, B, { n: r }); break;
    case 7: cmd.remove(e, V); cmd.remove(e, B); break;
    case 8: cmd.insert(e, Tr, { z: r, o: e }); break;
    case 9: cmd.remove(e, Tr); break;
    case 10: cmd.insert(e, O, { r }); break;
    case 11: { const c = cmd.spawn([A, { id: r }], [O, { q: r }]); const d = cmd.spawn([A, { id: r, e: c }], [Tr, { o: c }]); cmd.despawn(r & 32 ? c : d); break; }
    case 12: cmd.spawn([B, { n: r }], [A, { id: r }], [A]); break;
    case 13: cmd.remove(e, O); break;
    case 14: if (o !== undefined && o !== e && r & 256) cmd.insert(e, k.ChildOf, { parent: o }); break;
    case 15: cmd.remove(e, k.ChildOf); break;
    case 16: if (r & 1024) cmd.spawn(); break;
  }
};
const sys = (id: string, params: any, run: any, x: any = {}) => k.defineSystem({ id: "f." + id, on: k.Update, params, run, ...x });
const q0 = (p: number, f: any = {}) => k.parallelQuery([k.write(A)], { slicePartitions: p, ...f });
const s1 = sys("s1", { q: q0(1), cmd: k.commands(), plan: k.res(Plan) }, ({ q, cmd, plan }: any) => { let last: any; q.forEach((a: any, e: number) => { const r = mix(plan.step, a.id, 1); act(cmd, r, e, a.id, undefined); last = e; if (plan.fail === a.id && plan.fail) throw new Error("boom"); }); });
const s2 = sys("s2", { q: q0(4), a: k.commands(), b: k.commands(), plan: k.res(Plan) }, ({ q, a: c1, b: c2, plan }: any) => { q.forEach((a: any, e: number) => { const r = mix(plan.step, a.id, 2); act(r & 8192 ? c1 : c2, r, e, a.id, undefined); }); });
const ex = sys("ex", { w: k.world(), q: k.query([k.read(A)]), cmd: k.commands(), plan: k.res(Plan) }, ({ w, q, cmd, plan }: any) => { const l: any[] = []; q.forEach((a: any, e: number) => l.push([a.id, e])); let i = 0; for (const [id, e] of l) { const r = mix(plan.step, id, 3); if (r % 7 === 0 && w.alive(e)) { if (r % 5 === 0 && l.length > 900) w.despawn(e); else if (r % 3 === 0) { const c = cmd.spawn([A, { id: r, e }]); cmd.insert(c, tags[0]); } else w.insert(e, tags[r & 3]); } if (++i > 300) break; } });
const s3 = sys("s3", { q: k.parallelQuery([k.read(A), k.opt(V), k.opt(Tr), k.write(B)], { slicePartitions: 3 }), cmd: k.commands(), plan: k.res(Plan) }, ({ q, cmd, plan }: any) => { q.forEach((a: any, v: any, t: any, b: any, e: number) => { b.n = (b.n + (v ? v.v[0] : 1)) >>> 0; const r = mix(plan.step, a.id, 4); act(cmd, r, e, a.id, undefined); }); });
const s4 = sys("s4", { q: k.parallelQuery([k.read(A)], { changed: [B] }), all: k.query([k.read(A)]), cmd: k.commands(), plan: k.res(Plan) }, ({ q, all, cmd, plan }: any) => { q.forEach((a: any, e: number) => { const r = mix(plan.step, a.id, 5); if (r % 9 === 0) act(cmd, r >>> 3, e, a.id, all.has(a.e) ? a.e : undefined); }); });
const s5 = sys("s5", { q: k.parallelQuery([], { with: [A], slicePartitions: 2 }), cmd: k.commands(), plan: k.res(Plan) }, ({ q, cmd, plan }: any) => { if (!q.any()) return; q.forEach((e: number) => { const r = mix(plan.step, e % 2 ** 32, 6); if (r % 67 === 0) cmd.spawn([A, { id: r, e }]); else if (r % 13 === 0) cmd.despawn(e); }); });
const s6 = sys("s6", { q: k.query([k.read(A), k.opt(V)]), cmd: k.commands(), plan: k.res(Plan) }, ({ q, cmd, plan }: any) => { let o: any; q.forEach((a: any, v: any, e: number) => { const r = mix(plan.step, a.id, 7); if (r % 3 === 0) act(cmd, r, e, a.id, o); if (v && r % 50 === 0) { const g = q.get(e); cmd.insert(e, V, { v: g[1].v, en: g[1].en, d: g[1].d }); } o = e; }); });
export const Fz = k.definePlugin({ name: "f", register: [A, V, B, Tr, O, ...tags, Plan, s1, s2, ex, s3, s4, s5, s6] });
