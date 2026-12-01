// Random memory/Chunk shortages; after each failure and each step the World must be consistent.
const [from, to] = process.argv.slice(2);
const root = "/home/loki/Workspace/icicle-game/icicle-ecs-core";
const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const { SceneId } = await import(`${S}/scene-id.ts`);
const cm = await import(`${S}/commands.ts`);
const { H, HEADER } = await import(`${S}/kernels.ts`);
let lastStack = ""; let fails = 0, kinds: Record<string, number> = {};
for (let seed = +from; seed <= +to; seed++) {
  let s = seed * 2654435761 % 4294967296;
  const rnd = (n: number) => { s = (s * 1664525 + 1013904223) % 4294967296; return Math.floor((s / 4294967296) * n); };
  const A = C.defineComponent("g.A", { x: C.f32, e: C.entity }), B = C.defineComponent("g.B", { m: C.mat4x4f }, { requires: [A] }), T = C.defineComponent("g.T", { n: C.u32 }, { track: true });
  const tags = [0, 1, 2, 3].map((i) => C.defineTag(`g.Tag${i}`)); const O = C.defineObjectComponent("g.O");
  const all = [A, B, ...tags, ...(rnd(2) ? [T, O] : [])];
  const b = createRegistryBuilder(); for (const c of [...new Set([...all, T, O, C.ChildOf, SceneId])]) b.add(c.id.split(".")[0], ComponentKind, c);
  const memory = new WebAssembly.Memory({ initial: 256, maximum: 400, shared: true });
  const w: any = createWorld(b.build(), { memory, chunkRows: 2 ** rnd(5), pageBytes: [16, 256, 4096][rnd(3)] });
  const st = new Uint32Array(memory.buffer, HEADER, H.words);
  const heapMax = 400 * 65536 - 64;
  let live: number[] = []; const pick = () => live.length ? live[rnd(live.length)] : 0;
  const check = (where: string) => {
    const bad = (m: string) => { throw new Error(`INVARIANT seed ${seed} ${where}: ${m}`); };
    live = w.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
    const set = new Set(live); if (set.size !== live.length) bad("dup");
    const seen = new Set<number>(); const walk = (e: number) => { if (seen.has(e)) bad("twice in lists " + e); seen.add(e); if (!w.alive(e)) bad("dead in list " + e); for (const c of w.children(e)) walk(c); };
    for (const r of w.roots()) walk(r);
    for (const e of live) { if (!w.alive(e)) bad("dead row " + e); if (!seen.has(e)) bad("unlisted " + e); const r = w.locate(e); if (r[1].entities[r[2]] !== e) bad("loc"); if (!r[0].chunks.includes(r[1])) bad("chunk not listed"); const p = w.get(e, C.ChildOf)?.parent; if (p !== undefined && !w.children(p).includes(e)) bad("not its parent's"); }
    if (seen.size !== live.length) bad("list has more");
    for (const a of w.archetypes) a.chunks.forEach((c: any, i: number) => { if (c.length === 0) bad("empty chunk"); if (i < a.chunks.length - 1 && c.length !== a.chunks[0].length) bad("gap"); });
    const bases = new Set(w.archetypes.flatMap((a: any) => a.chunks.map((c: any) => c.offset))); if (bases.size !== w.archetypes.reduce((n: number, a: any) => n + a.chunks.length, 0)) bad("shared base");
    const fr = new Set<number>(); const n = (st[H.freeTail] - st[H.freeHead]) >>> 0; const ring = new Uint32Array(memory.buffer, st[H.free], st[H.freeMask] + 1); const idx = new Set(live.map((e) => e % 2 ** 32)); if (st[H.free]) for (let i = 0; i < n; i++) { const x = ring[(st[H.freeHead] + i) & st[H.freeMask]]; if (fr.has(x)) bad("free twice"); if (idx.has(x)) bad("free but live"); fr.add(x); } if (fr.size + idx.size !== st[H.indices]) bad(`lost index ${fr.size} + ${idx.size} != ${st[H.indices]}`);
  };
  const val = (c: any) => c === A ? { x: rnd(5), e: pick() } : c === T ? { n: rnd(4) } : c === O ? { o: 1 } : undefined;
  try {
    for (let step = 0; step < 60; step++) {
      w.tick = step + 1;
      const mode = rnd(4); const limit0 = st[H.chunkLimit]; const heap0 = st[H.heap];
      if (mode === 1) st[H.chunkLimit] = Math.min(limit0, st[31] + rnd(3));
      if (mode === 2) st[H.heap] = heapMax - 64 * rnd(8);
      const direct = rnd(2); const cmd: any = direct ? w : cm.createWordCommands(w); const temps: number[] = [];
      for (let k = rnd(40); k > 0; k--) try {
        const e = temps.length && rnd(3) === 0 ? temps[rnd(temps.length)] : pick(); const op = rnd(9);
        if (op < 4) { const pairs: any[] = Array.from({ length: rnd(4) }, () => { const c = all[rnd(all.length)]; return [c, val(c)]; }); if (live.length && rnd(3) === 0) pairs.push([C.ChildOf, { parent: pick() }]); const m = cmd.spawn(...pairs); if (!direct) temps.push(m); }
        else if (op === 4) cmd.despawn(e); else if (op === 5) cmd.remove(e, rnd(3) ? all[rnd(all.length)] : C.ChildOf);
        else if (op === 6) { const p = pick(); if (p !== e) cmd.insert(e, C.ChildOf, { parent: p }); }
        else { const c = all[rnd(all.length)]; cmd.insert(e, c, val(c)); }
      } catch (err) { const m = String((err as Error).message).replace(/\d+/g, "#"); kinds[m] = (kinds[m] ?? 0) + 1; lastStack = (err as Error).stack ?? ""; if (direct) check("after " + m); }
      if (!direct) try { cmd.replay(w); } catch (err) { lastStack = (err as Error).stack ?? ""; const m = "replay " + String((err as Error).message).replace(/\d+/g, "#"); kinds[m] = (kinds[m] ?? 0) + 1; }
      check("step " + step + " mode " + mode + (direct ? " direct" : " cmds"));
      if (mode === 1) st[H.chunkLimit] = limit0;
      if (mode === 2) { if (st[H.heap] >= heapMax - 512) st[H.heap] = heap0; else break; }
      if (mode === 2) break; // what it reserved meanwhile must not be handed out again
    }
  } catch (err) { if (!String(err).includes("INVARIANT")) console.log(seed, (err as Error).stack); else console.log(String(err).slice(0,90), "<-", (lastStack.match(/(Object\.)?(write|allocate|lifecycle|spawn|insert|remove|despawn|destroy|attach|place|newChunk|wordsFor)\b/g) ?? []).slice(0,8).join(" ")); if (++fails > 60) break; }
}
console.log(kinds, fails); process.exit(0);
