// Pages full (a small maximum stands for 4 GiB): an Archetype that could not be made is there half-made the next time.
import { builderOf, core } from "./lib.mts";
const m = await core(); const { c, w, k } = m;
const A = c.defineComponent("t.A", { x: c.u32 }), B = c.defineComponent("t.B", { y: c.u32 }), D = c.defineComponent("t.D", { z: c.u32, more: c.array(c.vec4f, 4) });
const tags = Array.from({ length: 60 }, (_, i) => c.defineTag(`t.T${i}`));
const memory = new WebAssembly.Memory({ initial: 256, maximum: 300, shared: true });
const world = w.createWorld(builderOf(m, [A, B, D, ...tags], false), { memory, pageBytes: 65536 });
// use memory up through Archetypes / Chunks
let n = 0;
const st = new Uint32Array(memory.buffer, k.HEADER, k.H.words);
const es: number[] = [];
try { for (;;) { es.push(world.spawn([A, { x: ++n }])); } } catch (e) { console.log("after", n, String(e)); }
// room that is left in the block/heap
let left = 300 * 65536 - st[k.H.heap]; console.log("heap left", left);
const keep = new Map<number, number>(); for (const e of es) keep.set(e, (world.get(e, A) as any).x);
// free a few: lots of free Chunks / indices
for (let i = 0; i < 3000; i++) world.despawn(es.pop()!);
let made = 0;
for (let bits = 0; bits < 1024; bits++) {
  const list = tags.slice(0, 10).filter((_: any, i: number) => bits & (1 << i)).map((t: any) => [t]);
  let failed = false; for (let t = 0; t < 2; t++) try {
    const e = world.spawn([D, { z: 7 }], ...list); made++;
    if (t === 1 && failed) console.log("bits", bits, "spawned into the half-made Archetype; bytes in its table:", new Uint32Array(memory.buffer, st[k.H.archetypes])[(world as any).find(e) ? (world as any).found.archetype.id * 32 + k.A.bytes : 0], "D read back", JSON.stringify(world.get(e, D)));
  } catch (e) { failed = true; console.log("bits", bits, "try", t, String(e)); }
  if (bits > 4 && made === 0 ) break;
}


// go on as an App would
const hit = tags.slice(0, 10);
for (let bits = 0; bits < 1024; bits++) for (let t = 0; t < 3; t++) {
  const list = hit.filter((_: any, i: number) => bits & (1 << i)).map((t: any) => [t]);
  try { const e = world.spawn([D, { z: 99, more: Array(4).fill([9, 9, 9, 9]) }], ...list); } catch {}
}
let bad = 0; for (const e of es) if (!world.alive(e) || (world.get(e, A) as any).x !== keep.get(e)) bad++;
console.log("damaged rows of A:", bad, "of", es.length);
const spans = world.archetypes.flatMap((a: any) => a.chunks.map((ch: any) => [ch.offset, ch.offset + a.bytes, a.id])).sort((x: any, y: any) => x[0] - y[0]);
let over = 0, ex: any; for (let i = 1; i < spans.length; i++) if (spans[i][0] < spans[i - 1][1]) { over++; ex ??= [spans[i - 1], spans[i]]; }
console.log("live Chunks that overlap another:", over, "e.g. [from,to,archetype]", JSON.stringify(ex));
let wrong = 0, all = 0;
for (const a of world.archetypes) if (a.has(D)) for (const ch of a.chunks) for (let i = 0; i < ch.length; i++) { all++; const v: any = world.get(ch.entities[i], D); if (!(v.z === 99 || v.z === 7)) wrong++; }
console.log("D rows with another's value:", wrong, "of", all);
