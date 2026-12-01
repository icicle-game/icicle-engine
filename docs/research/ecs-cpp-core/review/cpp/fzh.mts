import { createHash } from "node:crypto";
const [root, from, to] = process.argv.slice(2);
if (process.env.TS) (globalThis as any).ICICLE_NO_WASM = true;
const C = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const { createCommandBuffer } = await import(`${root}/packages/core/src/commands.ts`);
const { added, removed } = await import(`${root}/packages/core/src/message.ts`);
const { SceneId } = await import(`${root}/packages/core/src/scene-id.ts`);
let pm: any, cw: any; try { ({ pageMemory: pm } = await import(`${root}/packages/core/src/kernels.ts`)); ({ createWordCommands: cw } = await import(`${root}/packages/core/src/commands.ts`)); } catch {}
const A = C.defineComponent("f.A", { x: C.f32.default(3), e: C.entity, v: C.vec3f.default([1, 2, 3]) });
const B = C.defineComponent("f.B", { n: C.u32 }, { requires: [A] });
const D = C.defineComponent("f.D", { m: C.mat3x4f }, { requires: [B] });
const E = C.defineComponent("f.E", { a: C.array(C.vec3f, 21), k: C.enumOf("p", "q", "r"), s: C.fixedString(12), b: C.u32 });
const G = C.defineComponent("f.G", { n: C.i32.default(-5), w: C.vec2f }, { track: true });
const H = C.defineComponent("f.H", { n: C.u32 }, { requires: [G] });
const tags = Array.from({ length: 45 }, (_, i) => C.defineTag(`f.Tag${i}`, i % 9 === 3 ? { requires: [B] } : {}));
const O = C.defineObjectComponent("f.O");
const pods = [A, B, D, E, ...(process.env.NOTRACK ? [] : [G, H, O])];
const all = [...pods, ...tags];
const order = [...all, C.ChildOf, SceneId, ...(process.env.NOTRACK ? [G, H, O] : [])];
for (let seed = +from; seed <= +to; seed++) {
  let s = seed * 2654435761 % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const builder = createRegistryBuilder();
  for (const c of order) builder.add(c.id.split(".")[0], ComponentKind, c);
  const memory = pm?.();
  const world = createWorld(builder.build(), { chunkRows: 2 ** rnd(6), pageBytes: [4096, 65536][rnd(2)], ...(memory && { memory }) });
  if (process.env.V) console.log(!!world.kernels);
  { const K = await import(`${root}/packages/core/src/kernels.ts`); const st = new Uint32Array(memory.buffer, K.HEADER, 64); st[K.H.heap] = 0xe0000000 - 64; st[27] = st[28] = 0; }
  if (!process.env.NORING) { const pre = Array.from({ length: 4200 }, () => world.spawn()); for (const e of pre) world.despawn(e); }
  const h = createHash("sha256"); const log: unknown[] = [];
  let live: number[] = [];
  const pick = () => live.length ? live[rnd(live.length)] : 0;
  const val = (c: any) => rnd(4) === 0 ? undefined : c === A ? { ...(rnd(2) && { x: rnd(9) }), ...(rnd(2) && { e: pick() }), ...(rnd(2) && { v: [rnd(5), NaN, -0] }) } : c === B || c === H ? { n: rnd(100) } : c === D ? { m: Array.from({ length: 12 }, () => rnd(3)) } : c === E ? { ...(rnd(2) && { a: Array.from({ length: 21 }, () => [rnd(2), rnd(3), 1e39]) }), ...(rnd(2) && { k: "pqr"[rnd(3)] }), ...(rnd(2) && { s: "abc".slice(rnd(3)) }), ...(rnd(2) && { b: rnd(2) }) } : c === G ? { ...(rnd(2) && { n: rnd(9) - 4 }), ...(rnd(2) && { w: [1, Infinity] }) } : c === O ? { o: rnd(9) } : c === SceneId ? `s${rnd(6)}` : undefined;
  // a few lists that are used over and over, and the odd one
  const lists = Array.from({ length: 12 }, () => Array.from({ length: rnd(8) ? rnd(6) : rnd(40) }, () => all[rnd(all.length)]));
  for (let step = 0; step < 60; step++) {
    world.tick = step % 7 === 6 ? 4294967290 + (step % 5) : step + 1;
    if (seed % 5 === 0) world.observe = step % 4 === 0 ? (k: string, e: number, cs: any[]) => log.push([k, e, cs.map((c) => c.id)]) : undefined;
    const words = cw && memory;
    const shared = words ? cw(world) : undefined;
    const buffers: any[] = [];
    const nSlices = 1 + rnd(4);
    const direct = rnd(5) === 0;
    for (let sl = 0; sl < nSlices; sl++) {
      let cmd: any;
      if (direct) cmd = world; else if (words) { cmd = shared; shared.mark(); } else { cmd = createCommandBuffer(); buffers.push(cmd); }
      const temps: number[] = [];
      for (let k = rnd(rnd(4) ? 20 : 200); k > 0; k--) {
        try {
          const e = !direct && temps.length && rnd(3) === 0 ? temps[rnd(temps.length)] : pick(); const op = rnd(12);
          if (op < 4 && (live.length < 800 || rnd(3) === 0)) { const list = rnd(6) ? lists[rnd(12)] : Array.from({ length: rnd(5) }, () => all[rnd(all.length)]); const pairs = list.map((c) => [c, val(c)]); if (rnd(8) === 0 && live.length) pairs.push([C.ChildOf, { parent: !direct && temps.length && rnd(2) ? temps[rnd(temps.length)] : pick() }]); if (rnd(9) === 0) pairs.push([SceneId, val(SceneId)]); const made = cmd.spawn(...pairs); if (!direct) temps.push(made); }
          else if (op < 6) cmd.despawn(e);
          else if (op < 8) cmd.remove(e, order[rnd(order.length)]);
          else if (op === 8 && rnd(3) === 0) { const p = !direct && temps.length && rnd(2) ? temps[rnd(temps.length)] : pick(); if (p !== e) cmd.insert(e, C.ChildOf, { parent: p }); }
          else { const c = all[rnd(all.length)]; cmd.insert(e, c, c === A && temps.length && rnd(3) === 0 && !direct ? { e: temps[rnd(temps.length)] } : val(c)); }
        } catch (err) { log.push(String((err as Error).message)); }
      }
    }
    for (const b of words && !direct ? [shared] : buffers) try { b.replay(world); } catch (err) { log.push(String((err as Error).message)); break; }
    live = world.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    if (new Set(live).size !== live.length) { console.log("DUP", seed, step); break; }
    h.update(JSON.stringify([log.splice(0), live, world.roots(), live.map((e) => world.children(e)), live.map((e) => { const r = world.locate(e); return [r[0].id, r[0].chunks.indexOf(r[1]), r[2]]; }), world.archetypes.map((a: any) => [a.components.map((c: any) => c.id), a.chunks.map((c: any) => [c.length, [...c.ticks], [...c.slots.values()].map((s: any) => c.columnAt ? c.columnAt(s) : c.columns[s]).map((x: any) => x ? [...x.u32.subarray(0, x.stride * c.length)] : 0), [...c.slots.values()].map((s: any) => c.held[s]).map((x: any) => x ? x.map((y: any) => y ?? null) : 0)])]), [...world.sceneIds.keys()].map((k) => [k, world.sceneIds.get(k)]), [C.ChildOf, G].flatMap((c) => [added(c), removed(c)]).map((m) => [...world.messages.read(m, ...world.messages.live(m))])]));
    if (process.env.STEP) console.log(seed, step, h.copy().digest("hex").slice(0, 16), live.length);
  }
  console.log(seed, live.length, world.archetypes.length, h.digest("hex").slice(0, 24));
}
process.exit(0);
