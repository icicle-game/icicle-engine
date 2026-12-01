// Thread B's World adopts A's Pages. A stamps the Chunk at tick T between B's two looks; B itself also writes it.
const ROOT = "/home/loki/Workspace/icicle-game/";
for (const d of ["icicle-engine", "icicle-ecs"]) {
  const k: any = await import(`${ROOT}${d}/packages/core/src/index.ts`);
  const { createWorld } = await import(`${ROOT}${d}/packages/core/src/world.ts`);
  const { createRegistryBuilder } = await import(`${ROOT}${d}/packages/core/src/registry.ts`);
  const { ComponentKind } = await import(`${ROOT}${d}/packages/core/src/component.ts`);
  const C = k.defineComponent("g.C", { x: k.f32 });
  const reg = () => { const b = createRegistryBuilder(); b.add("g", ComponentKind, C); return b.build(); };
  const a: any = createWorld(reg(), { shared: true, chunkRows: 4 }), b: any = createWorld(reg(), { chunkRows: 4 });
  a.tick = 1; for (let i = 0; i < 4; i++) a.spawn([C]);
  const pages = a.pageBuffers(0); b.adopt(a.layout(), pages);
  const ch = b.query(k.query([], { changed: [C] })), wr = b.query(k.query([k.write(C)])), wrA = a.query(k.query([k.write(C)]));
  a.tick = b.tick = 5; ch.resume(3); wr.resume(3);
  console.log(d, "before", ch.any());
  wrA.forEach(() => {});          // another Worker's Slice of the same System Run
  wr.forEach(() => {});           // this Worker's Slice writes it too
  console.log(d, "after own write", ch.any());
}
