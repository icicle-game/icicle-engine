
import { builderOf, core } from "./lib.mts";
const m = await core(); const { c, w, h, k } = m;
{ const A = c.defineComponent("t.A", { x: c.f32 }), B = c.defineComponent("t.B", { x: c.f32 });
  const memory = k.pageMemory(); const world = w.createWorld(builderOf(m, [A, B]), { memory }); const st = new Uint32Array(memory.buffer, k.HEADER, k.H.words);
  world.despawn(world.spawn([A])); st[k.H.chunkLimit] = 1;
  try { world.spawn([B]); console.log("spare used"); } catch (e) { console.log("a spare Chunk of B's size exists, but:", String(e)); } }
{ const tags = Array.from({ length: 17 }, (_, i) => c.defineTag("t.T" + i));
  const memory = k.pageMemory(); const world = w.createWorld(builderOf(m, tags), { memory, chunkRows: 1, pageBytes: 65536 });
  const of = (n: number) => tags.filter((_: any, i: number) => n & (1 << i)).map((t: any) => [t]);
  for (let n = 0; n < k.ARCHETYPES; n++) world.despawn(world.spawn(...of(n)));
  const a = world.spawn(...of(1)), b = world.spawn(...of(2)), d = world.spawn(...of(3));
  try { world.insert(b, h.ChildOf, { parent: a }); } catch (e) { console.log(String(e)); }
  console.log("roots expect 3, got", world.roots().length); world.despawn(b); console.log("after despawn(b) expect 2, got", world.roots().length);
}
{ const A = c.defineComponent("t.A", { x: c.f32 });
  const memory = new WebAssembly.Memory({ initial: 256, maximum: 300, shared: true }); const world = w.createWorld(builderOf(m, [A]), { memory, pageBytes: 65536 }); const st = new Uint32Array(memory.buffer, k.HEADER, k.H.words);
  const p = world.spawn([A]); const kids = Array.from({ length: 100 }, () => world.spawn([A], [h.ChildOf, { parent: p }]));
  st[k.H.heap] = 300 * 65536 - 64; // the Pages are full
  try { world.despawn(p); } catch (e) { console.log("despawn:", String(e)); }
  const left = kids.filter((e) => world.alive(e)); console.log("parent alive", world.alive(p), "children alive", left.length, "of 100; in roots:", world.roots().length, "their parent", (world.get(left[0], h.ChildOf) as any).parent);
}
