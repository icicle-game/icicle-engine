// node fz2.mts <root> <from> <to>
import { createHash } from "node:crypto";
const [root, from, to] = process.argv.slice(2);
const C: any = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const CM: any = await import(`${root}/packages/core/src/commands.ts`);
const { added, removed } = await import(`${root}/packages/core/src/message.ts`);
const { SceneId } = await import(`${root}/packages/core/src/scene-id.ts`);
let pm: any; try { ({ pageMemory: pm } = await import(`${root}/packages/core/src/kernels.ts`)); } catch {}
const { ChildOf } = C;
const A = C.defineComponent("f.A", { x: C.f32.default(3), e: C.entity, v: C.vec3f.default([1, 2, 3]) }, { track: true });
const P = C.defineComponent("a.P", { n: C.u32 });
const TT = C.defineTag("g.TT", { track: true });
const T0 = C.defineTag("b.T0");
const B = C.defineComponent("f.B", { n: C.u32 }, { requires: [A, TT] });
const D = C.defineComponent("f.D", { m: C.mat3x4f }, { requires: [P], track: true });
const K = C.defineComponent("z.K", { n: C.u32 }, { requires: [ChildOf] }); // a child of Entity 0
const O = C.defineObjectComponent("f.O", { track: true });
const many = Array.from({ length: 34 }, (_, i) => C.defineComponent(`m.M${i}`, { n: C.u32 }, { track: i % 3 === 0 }));
const all = [A, P, TT, T0, B, D, ChildOf, K, O, SceneId, ...many];
const tracked = [A, TT, D, O, ChildOf, ...many.filter((_, i) => i % 3 === 0)];
const seen = new Map<any, number>();
for (let seed = +from!; seed < +to!; seed++) {
  let s = seed * 2654435761 % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const b = createRegistryBuilder(); for (const c of all) b.add(c.id.split(".")[0], ComponentKind, c);
  const w: any = createWorld(b.build(), { chunkRows: 2 ** rnd(6), pageBytes: 4096, ...(pm && { memory: pm() }) });
  const cw = () => w.kernels ? CM.createWordCommands(w) : CM.createCommandBuffer();
  w.spawn(); w.spawn(); const pick0 = 0; const h = createHash("sha256"); const log: any[] = []; let live: number[] = [1];
  const pick = () => (() => { const e = live.length ? live[rnd(live.length)] : 1; return e === 0 ? 1 : e; })();
  const many1 = seed % 4 === 0;
  let n0 = 0;
  for (let step = 0; step < 150; step++) {
    w.tick = step + 1; const temps: number[] = []; const cmd = cw();
    if (rnd(12) === 0) w.observe = (k: string, e: number, cs: any[]) => { log.push([k, e, cs.map((c) => c.id)]); if (rnd(6) === 0) w.observe = undefined; if (k === "nope" && rnd(40) === 0) { w.observe = undefined; throw new Error("obs"); } };
    const any = () => temps.length && rnd(2) ? temps[rnd(temps.length)] : pick();
    const val = (c: any): any => c === A ? (rnd(4) ? { x: rnd(9), ...(rnd(5) === 0 && { e: any() }), v: [rnd(5), -0, 1] } : undefined) : c === P || c === B || c === K || c.id.startsWith("m.") ? rnd(4) ? { n: rnd(100) } : undefined : c === D ? { m: Array.from({ length: 12 }, () => rnd(3)) } : c === O ? { o: rnd(9) } : c === SceneId ? `s${rnd(6)}` : c === ChildOf ? (rnd(12) ? { parent: any() } : undefined) : c === TT && rnd(2) ? {} : undefined;
    const pool = many1 ? all : [A, P, TT, T0, B, D, ChildOf, ChildOf, ChildOf, ...(rnd(4) ? [] : [K, O, SceneId])];
    const count = rnd(8) === 0 ? 900 : rnd(40);
    for (let k = 0; k < count; k++) {
      const op = rnd(10);
      if (op < 4) temps.push(cmd.spawn(...Array.from({ length: many1 && rnd(9) === 0 ? 33 : rnd(5) }, () => { const c = pool[rnd(pool.length)]; return [c, val(c)]; })));
      else if (op < 7) cmd.despawn(any());
      else if (op === 7) cmd.remove(any(), pool[rnd(pool.length)]);
      else { const c = pool[rnd(pool.length)]; if (c === K || c === ChildOf && rnd(3)) continue; cmd.insert(any(), c, c === ChildOf ? { parent: any() } : val(c)); }
      if (cmd.mark && 0) cmd.mark();
    }
    try { cmd.replay(w); } catch (err) { log.push(String((err as Error).message)); if (w.observe && rnd(2)) w.observe = undefined; }
    if (rnd(5) === 0) w.messages.endStep();
    live = w.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    if (live.length > 400) for (const e of live.slice(0, 350)) if (e !== 0 && w.alive(e)) w.despawn(e);
    live = w.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    const msgs = tracked.flatMap((c) => [added(c), removed(c)]).map((m: any) => [...w.messages.read(m, ...w.messages.live(m))].map((v: any) => v.entity));
    n0 += msgs.flat().length;
    const kids = live.flatMap((e) => w.children(e));
    if (kids.length + w.roots().length !== live.length) log.push("LOST", kids.length, w.roots().length, live.length);
    const d = JSON.stringify([log.splice(0), live, w.roots(), live.map((e) => [w.children(e), w.nextSibling(e)]), msgs, w.archetypes.map((a: any) => [a.components.map((c: any) => c.id), a.chunks.map((c: any) => [c.length, [...c.ticks], [...c.slots.values()].map((s: any) => c.columnAt ? c.columnAt(s) : c.columns[s]).map((x: any) => x ? [...x.u32.subarray(0, x.stride * c.length)] : 0)])])]);
    h.update(d); if (process.env.V === `${seed}`) console.log(step, d.length, createHash("sha256").update(d).digest("hex").slice(0, 8), process.env.S === `${step}` ? d : "");
  }
  console.log(seed, live.length, w.archetypes.length, n0, h.digest("hex").slice(0, 20));
}
process.exit(0);
