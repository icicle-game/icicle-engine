const ROOT = "/home/loki/Workspace/icicle-game/";
for (const d of ["icicle-engine", "icicle-ecs"]) {
  const k: any = await import(`${ROOT}${d}/packages/core/src/index.ts`);
  // Page kept alive by transform.ts module state after the App is disposed
  const make = async () => {
    const app = k.createApp({ plugins: [k.TransformPlugin], executor: "single" }); await app.start();
    const p = app.world.spawn([k.Transform]); app.world.spawn([k.Transform], [k.ChildOf, { parent: p }]); app.step(1 / 60);
    const ref = new WeakRef([...app.world.archetypes].find((a: any) => a.chunks.length)!.chunks[0].entities.buffer);
    await app.dispose(); return ref;
  };
  const ref = await make();
  for (let i = 0; i < 6; i++) { await new Promise((r) => setTimeout(r, 30)); (globalThis as any).gc(); }
  console.log(d, "Page of a disposed App collected:", ref.deref() === undefined);
  // spawn-list cache
  const { createWorld } = await import(`${ROOT}${d}/packages/core/src/world.ts`);
  const { createRegistryBuilder } = await import(`${ROOT}${d}/packages/core/src/registry.ts`);
  const { ComponentKind } = await import(`${ROOT}${d}/packages/core/src/component.ts`);
  const cs = Array.from({ length: 12 }, (_, i) => k.defineTag("g.T" + String.fromCharCode(65 + i)));
  const b = createRegistryBuilder(); for (const c of cs) b.add("g", ComponentKind, c);
  const w = createWorld(b.build());
  (globalThis as any).gc(); const before = process.memoryUsage().heapUsed; let s = 1;
  const t = performance.now();
  for (let i = 0; i < 100000; i++) { const l = cs.slice(); for (let j = 11; j > 0; j--) { s = (Math.imul(s, 1103515245) + 12345) >>> 0; const m = (s >>> 8) % (j + 1); [l[j], l[m]] = [l[m], l[j]]; } w.despawn(w.spawn(...l.map((c) => [c]))); }
  (globalThis as any).gc(); console.log(d, "heap after 100k spawns of one Archetype in shuffled orders: +MiB", ((process.memoryUsage().heapUsed - before) / 2 ** 20).toFixed(1), "archetypes", w.archetypes.length, (performance.now() - t | 0) + "ms");
  w.archetypes.length;
  // failed spawns of Components that are not registered
  (globalThis as any).gc(); const b2 = process.memoryUsage().heapUsed;
  for (let i = 0; i < 20000; i++) { try { w.spawn([k.defineTag("g.Z" + String.fromCharCode(65 + i % 26))]); } catch {} }
  (globalThis as any).gc(); console.log(d, "20k failed spawns +MiB", ((process.memoryUsage().heapUsed - b2) / 2 ** 20).toFixed(1));
  // spares: Archetypes of their own sizes, each emptied
  const ps = Array.from({ length: 9 }, (_, i) => k.defineComponent("g.P" + String.fromCharCode(65 + i), { a: k.array(k.f32, 4 * (2 ** i)) }));
  const tg = Array.from({ length: 10 }, (_, i) => k.defineTag("g.K" + String.fromCharCode(65 + i)));
  const b3 = createRegistryBuilder(); for (const c of [...ps, ...tg]) b3.add("g", ComponentKind, c);
  const w3 = createWorld(b3.build(), { chunkRows: 64 });
  for (let round = 0; round < 3; round++) for (let m = 1; m < 1024; m++) { const l = tg.filter((_, i) => m & (1 << i)).map((c: any) => [c]); w3.despawn(w3.spawn(...l, [ps[6]])); }
  console.log(d, "Pages after 1023 Archetypes each held one Entity for a moment:", w3.pageBuffers(0).length);
}
