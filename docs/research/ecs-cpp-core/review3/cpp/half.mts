// Memory full just when a tracked Component's Lifecycle Message needs a segment: spawn / insert ChildOf are left half done.
const root = "/home/loki/Workspace/icicle-game/icicle-ecs-core";
const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const { H, HEADER } = await import(`${S}/kernels.ts`);
const A = C.defineComponent("g.A", { x: C.f32 }); const T = C.defineComponent("g.T", { x: C.f32 }, { track: true });
const b = createRegistryBuilder(); for (const c of [A, T, C.ChildOf]) b.add(c.id.split(".")[0], ComponentKind, c);
const memory = new WebAssembly.Memory({ initial: 256, maximum: 400, shared: true });
const w: any = createWorld(b.build(), { memory, pageBytes: 4096, chunkRows: 16 });
const st = new Uint32Array(memory.buffer, HEADER, H.words);
const roots = [1, 2, 3].map((x) => w.spawn([A, { x }]));
w.despawn(w.spawn()); // room for a freed index
for (let i = 0; i < 5; i++) w.despawn(w.spawn([T]));
const max = 400 * 65536 - 64;
// A spawn of a tracked Component until the shortage hits its Message, not its Chunk.
for (let i = 0; i < 4000; i++) {
  const heap = st[H.heap]; st[H.heap] = max;
  const n = w.archetypes.reduce((k: number, a: any) => k + a.chunks.reduce((m: number, c: any) => m + c.length, 0), 0);
  let err: any; try { w.spawn([T, { x: i }]); } catch (e) { err = e; }
  st[H.heap] = heap;
  if (err) {
    const rows = w.archetypes.reduce((k: number, a: any) => k + a.chunks.reduce((m: number, c: any) => m + c.length, 0), 0);
    if (rows !== n) {
      const all = w.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)]));
      const lost = all.filter((e: number) => !w.roots().includes(e));
      console.log("spawn threw:", err.message, "| rows before", n, "after", rows, "| alive but in no list:", lost, lost.map((e: number) => w.alive(e)));
      console.log("roots before", w.roots().length); w.despawn(lost[0]);
      console.log("roots after despawning it", w.roots().length, "of", n, "live");
      process.exit(0);
    }
    w.spawn([T, { x: i }]);
  } 
}
console.log("never"); process.exit(0);
