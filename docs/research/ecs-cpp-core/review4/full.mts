import { C, mk, cw, root } from "./lib.mts";
const { H, HEADER } = await import(`${root}/packages/core/src/kernels.ts`);
const Price = C.defineComponent("core.Price", { of: C.u32 }, { track: true }); const A = C.defineComponent("core.A", { x: C.f32 });
const Kind = C.defineComponent("core.Kind", { kind: C.enumeration ? C.enumeration(["a", "b"]) : C.u32 });
const small = (all: any[]) => { const memory = new WebAssembly.Memory({ initial: 256, maximum: 256, shared: true }); const w = mk(all, { memory, pageBytes: 65536 }); return { w, fill: () => { const h = new Uint32Array(memory.buffer, HEADER, 64); h[H.heap] = 2 ** 24 - 64; } }; };
const show = (w: any) => { const rows = w.archetypes.flatMap((a: any) => a.chunks.flatMap((c: any) => [...c.entities.subarray(0, c.length)])); const l = [...w.roots()]; for (let i = 0; i < l.length; i++) l.push(...w.children(l[i])); return `rows ${rows} linked ${l}`; };
const t = (f: () => void) => { try { f(); return "ok"; } catch (e) { return String(e).slice(0, 60); } };
{ // 1: spawn under a parent that is gone; no room for removed(Price)
  const { w, fill } = small([C.ChildOf, Price, A]); const p = w.spawn([A]); w.spawn([Price], [C.ChildOf, { parent: p }]); w.spawn([A]); const gone = p + 2 ** 33; 
  fill(); console.log("1 before", show(w)); console.log(t(() => w.spawn([Price, { of: 1 }], [C.ChildOf, { parent: gone }]))); console.log("1 after ", show(w)); }
{ // 2: insert ChildOf of a gone parent
  const { w, fill } = small([C.ChildOf, Price, A]); const p = w.spawn([A]); w.spawn([Price], [C.ChildOf, { parent: p }]); const e = w.spawn([Price]); 
  fill(); console.log("2 before", show(w)); console.log(t(() => w.insert(e, C.ChildOf, { parent: 2 ** 33 }))); console.log("2 after ", show(w), w.get(e, C.ChildOf)); }
{ // 3: bad value where there is no room for the list of free indices
  const { w, fill } = small([A, C.ChildOf]); w.spawn([A, { x: 1 }]); fill(); console.log("3 before", show(w)); console.log(t(() => w.spawn([A, { get x() { throw new Error("bad"); } }]))); console.log("3 after ", show(w)); }
{ // 4: Commands that need no Message where there is no room for any
  const { w, fill } = small([A, Price, C.ChildOf]); const e = w.spawn([A, { x: 1 }]); w.spawn([Price]); fill(); const c = cw(w);
  console.log(4, "direct", t(() => w.insert(e, A, { x: 2 })), "cmd", (c.insert(e, A, { x: 3 }), t(() => c.replay())), w.get(e, A)); 
  c.despawn(e); console.log(4, "despawn cmd", t(() => c.replay()), w.alive(e)); }
