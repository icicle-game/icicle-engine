// >256 slots and >30 in list, through word commands vs World API
const root = process.argv[2];
const C = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const K = await import(`${root}/packages/core/src/kernels.ts`);
const { createWordCommands: cw, createCommandBuffer } = await import(`${root}/packages/core/src/commands.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const cs = Array.from({ length: 300 }, (_, i) => C.defineComponent(`f.C${String(i).padStart(3, "0")}`, { n: C.u32.default(i), ...(i % 3 === 0 && { v: C.vec3f }) }));
const root0 = C.defineComponent("f.Z", { a: C.f32 }, { requires: cs });
const mk = (memory: any) => { const x = createRegistryBuilder(); for (const c of [...cs, root0]) x.add("f", ComponentKind, c); return createWorld(x.build(), { memory, chunkRows: 4 }); };
const dump = (w: any) => JSON.stringify(w.archetypes.map((a: any) => a.chunks.map((c: any) => [c.length, [...c.entities.subarray(0, c.length)], [...c.ticks], [...c.slots.values()].map((s: any) => [...c.columnAt(s).u32.subarray(0, c.columnAt(s).stride * c.length)])])));
const w1 = mk(K.pageMemory()), w2 = mk(undefined); let bad = 0;
let s = 7; const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
for (let step = 1; step < 60; step++) { w1.tick = w2.tick = step; const a: any = cw(w1), b: any = createCommandBuffer();
  for (let k = 0; k < 20; k++) { const n = [1, 29, 30, 31, 40][rnd(5)]; const list = Array.from({ length: n }, () => cs[rnd(300)]).map((c) => rnd(2) ? [c, { n: rnd(99) }] : [c]); if (rnd(2)) list[0] = [root0, { a: 3 }]; a.spawn(...list); b.spawn(...list); const e = rnd(step * 10); const c = cs[rnd(300)]; const op = rnd(3); if (op === 0) { a.despawn(e); b.despawn(e); } else if (op === 1) { a.remove(e, c); b.remove(e, c); } else { a.insert(e, c, { n: 5 }); b.insert(e, c, { n: 5 }); } }
  a.replay(w1); b.replay(w2); if (dump(w1) !== dump(w2)) { bad++; console.log("differs", step); break; } }
console.log("bad", bad, w1.archetypes.length);
process.exit(0);
