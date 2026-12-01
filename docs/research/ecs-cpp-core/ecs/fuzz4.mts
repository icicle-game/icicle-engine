// node fuzz.mts <root> <seeds> : prints a digest per seed of every step's world under direct structural calls
import { createHash } from "node:crypto";
const [root, seeds] = process.argv.slice(2);
const core = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const { createCommandBuffer } = await import(`${root}/packages/core/src/commands.ts`);
const { added, removed } = await import(`${root}/packages/core/src/message.ts`);
const { SceneId } = await import(`${root}/packages/core/src/scene-id.ts`);
const C = core; const T = process.env.TRACK === "1";
let pm: any, cw: any; try { ({ pageMemory: pm } = await import(`${root}/packages/core/src/kernels.ts`)); ({ createWordCommands: cw } = await import(`${root}/packages/core/src/commands.ts`)); } catch {}
const A = C.defineComponent("f.A", { x: C.f32.default(3), e: C.entity, v: C.vec3f.default([1, 2, 3]) }, { track: T });
const B = C.defineComponent("f.B", { n: C.u32 }, { requires: [A] });
const D = C.defineComponent("f.D", { m: C.mat3x4f }, { requires: [B], track: T });
const tags = [0, 1, 2].map((i) => C.defineTag(`f.Tag${i}`));
const O = C.defineObjectComponent("f.O", { track: T });
const all = [A, B, D, ...tags, O, C.ChildOf, SceneId];
const order = [...all];
for (let seed = 1; seed <= +seeds; seed++) {
  let s = seed * 2654435761 % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const builder = createRegistryBuilder();
  for (const c of order) builder.add(c.id.split(".")[0], ComponentKind, c);
  const world = createWorld(builder.build(), { chunkRows: 2 ** rnd(5), pageBytes: 4096, ...(pm && { memory: pm() }) });
  const h = createHash("sha256"); const log: unknown[] = [];
  if (T || seed % 3 === 0) world.observe = (k: string, e: number, cs: any[]) => log.push([k, e, cs.map((c) => c.id)]);
  let live: number[] = [];
  const val = (c: any) => c === A ? (rnd(4) ? { x: rnd(9), ...(rnd(2) && { e: pick() }), ...(rnd(2) && { v: [rnd(5), NaN, -0] }) } : undefined) : c === B ? { n: rnd(100) } : c === D ? { m: Array.from({ length: 12 }, () => rnd(3)) } : c === O ? { o: rnd(9) } : c === SceneId ? `s${rnd(6)}` : undefined;
  const pick = () => live.length ? live[rnd(live.length)] : 0;
  for (let step = 0; step < 400; step++) {
    world.tick = step + 1;
    const cmd0 = rnd(4) ? (cw ? cw(world) : createCommandBuffer()) : world; const cmd: any = process.env.STEP == String(step) ? new Proxy(cmd0, { get: (t: any, k: any) => typeof t[k] === "function" ? (...a: any[]) => { const r = t[k](...a); console.log("OP", k, JSON.stringify(a, (kk, v) => v?.id ?? (kk === "world" ? 0 : v))?.slice(0, 200), r, cmd0 === world); return r; } : t[k] }) : cmd0; const temps: number[] = [];
    for (let k = rnd(12); k >= 0; k--) {
      try {
        globalThis.TR = process.env.STEP == String(step); const e = cmd0 !== world && temps.length && rnd(4) === 0 ? temps[rnd(temps.length)] : pick(); const op = rnd(8);
        if (op < 3) { const n = rnd(5); const made = cmd.spawn(...Array.from({ length: n }, () => { const c = all[rnd(all.length - 2)]; return [c, val(c)]; })); if (cmd0 !== world) temps.push(made); }
        else if (op === 3) cmd.despawn(e);
        else if (op === 4) cmd.remove(e, all[rnd(all.length)]);
        else if (op === 5) { const p = pick(); if (p !== e) cmd.insert(e, C.ChildOf, { parent: p }); }
        else { const c = all.filter((x) => x !== C.ChildOf)[rnd(all.length - 1)]; cmd.insert(e, c, val(c)); }
        if (rnd(30) === 0 && cmd0 === world) for (const x of live) if (world.alive(x)) world.despawn(x);
        if (rnd(9) === 0 && cmd0 === world) world.reorder(pick());
      } catch (err) { log.push(String((err as Error).message)); }
    }
    if (cmd0 !== world) try { cmd.replay(world); } catch (err) { log.push(String((err as Error).message)); }
    live = world.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    { const j = JSON.stringify([log.splice(0), live, world.roots(), live.map((e) => world.children(e)), world.archetypes.map((a: any) => [a.components.map((c: any) => c.id), a.chunks.map((c: any) => [c.length, [...c.ticks], c.columns.map((x: any) => x ? [...x.u32.subarray(0, x.stride * c.length)] : 0), c.held.map((x: any) => x ? x.slice(0, c.length) : 0)])]), [...world.sceneIds.keys()].map((k) => [k, world.sceneIds.get(k)]), (T ? [A, D, O] : []).flatMap((c) => [added(c), removed(c)]).map((m) => [...world.messages.read(m, ...world.messages.live(m))])]); h.update(j); if (process.env.SEED) console.log(step, createHash("sha256").update(j).digest("hex").slice(0,8), process.env.STEP == String(step) ? j : ""); }
  }
  console.log(seed, live.length, world.archetypes.length, h.digest("hex").slice(0, 24));
}
