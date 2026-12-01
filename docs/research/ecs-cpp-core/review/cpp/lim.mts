const root="/home/loki/Workspace/icicle-game/icicle-wasm-ecs";
const C = await import(`${root}/packages/core/src/index.ts`);
const { createWorld } = await import(`${root}/packages/core/src/world.ts`);
const K = await import(`${root}/packages/core/src/kernels.ts`);
const { createWordCommands: cw } = await import(`${root}/packages/core/src/commands.ts`);
const { createRegistryBuilder } = await import(`${root}/packages/core/src/registry.ts`);
const { ComponentKind } = await import(`${root}/packages/core/src/component.ts`);
const tags = Array.from({ length: 17 }, (_, i) => C.defineTag(`f.T${i}`));
const b = () => { const x = createRegistryBuilder(); for (const c of tags) x.add("f", ComponentKind, c); return x.build(); };
const st = (m: any) => new Uint32Array(m.buffer, K.HEADER, 64);
if (process.argv[2] === "arch") {
  const memory = K.pageMemory(); const w = createWorld(b(), { memory, chunkRows: 1 });
  const combo = (i: number) => tags.filter((_, k) => i >> k & 1).map((c) => [c]);
  let first = -1; let err = "";
  for (let i = 0; i < 65536; i++) { w.spawn(...combo(i)); }
  for (let t = 0; t < 4; t++) try { const e = w.spawn(...combo(65536)); console.log("spawned", e, "archetypes", w.archetypes.length, "sizes[0..3] region", [...new Uint32Array(memory.buffer, st(memory)[K.H.sizes], 24)]); } catch (e) { console.log(String(e)); }
}
if (process.argv[2] === "chunk") {
  const memory = K.pageMemory(); const w = createWorld(b(), { memory, chunkRows: 1 });
  const a = w.spawn([tags[0]]); st(memory)[K.H.chunkLimit] = 1;
  const c = cw(w); c.spawn([tags[0]]); try { c.replay(w); } catch (e) { console.log(String(e)); }
  try { w.spawn([tags[0]]); } catch (e) { console.log(String(e)); }
  console.log("alive(1)", w.alive(1), "locate(1)", w.locate(1)[2], w.locate(1)[0].id, "entity there", w.locate(1)[1].entities[0]);
  w.despawn(1); console.log("after despawn(1): row count", w.archetypes.map((x: any) => x.chunks.length), "alive(0)", w.alive(0));
}
if (process.argv[2] === "wrap") {
  const memory = K.pageMemory(); const w = createWorld(b(), { memory });
  st(memory)[K.H.heap] = 2 ** 32 - 2 ** 20; w.assetData.set(1, "k", new Uint8Array(2 ** 20)); console.log("heap", st(memory)[K.H.heap]);
  w.assetData.set(2, "k", new Uint8Array(2 ** 20).fill(255)); console.log("header now", [...st(memory)].slice(0, 6));
}
if (process.argv[2] === "oom") {
  const memory = K.pageMemory(); const w = createWorld(b(), { memory });
  const grow = memory.grow.bind(memory); (memory as any).grow = (n: number) => { if (n > 30000) throw new RangeError("grow failed"); return grow(n); };
  try { w.assetData.set(1, "k", { length: 2 ** 31 + 2 ** 30 } as any); } catch (e) { console.log(String(e)); }
  try { w.spawn([tags[0]]); console.log("spawned"); } catch (e) { console.log("then spawn:", String(e)); }
}
if (process.argv[2] === "mem") {
  for (const T of [0, 1]) {
  const memory = T ? undefined : K.pageMemory(); const app = C.createApp({ plugins: [C.TransformPlugin], executor: "single" }); const w = app.world; const m = w.kernels.memory;
  const c = cw(w); const before = st(m)[K.H.heap]; for (let i = 0; i < 1e6; i++) c.spawn([C.Transform, { translation: [i, 0, 0] }]); c.replay(w); console.log("heap MiB for 1M Transform spawns", (st(m)[K.H.heap] - before) / 2 ** 20, "chunk bytes MiB", w.archetypes.reduce((n: number, a: any) => n + a.chunkCount * a.bytes, 0) / 2 ** 20); break; }
}
