// 256 rows of a Component of 16 MiB are 4 GiB: the Chunk's bytes wrap to 2 KiB in the table, so its rows lie over other Chunks.
const root = process.argv[2]; const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const cm = await import(`${S}/commands.ts`);
const A = C.defineComponent("g.A", { x: C.u32 }), H = C.defineComponent("g.H", { a: C.array(C.mat4x4f, 2 ** 18) });
const b = createRegistryBuilder(); for (const c of [A, H]) b.add("g", ComponentKind, c);
const w: any = createWorld(b.build());
const cmd = () => cm.createWordCommands ? cm.createWordCommands(w) : cm.createCommandBuffer();
const bT = C.defineTag("g.t");
w.spawn(); // the block both Chunks are in
let c = cmd(); c.spawn([A, { x: 1 }]); c.replay(w);
try { w.kernels?.memory.grow(1024); } catch {}
c = cmd(); c.spawn([H]); try { c.replay(w); console.log("spawned"); } catch (e) { console.log(String(e).slice(0, 100)); }
const es: number[] = []; for (let i = 0; i < 600; i++) es.push(w.spawn([A, { x: 100 + i }]));
console.log("before", es.filter((e, i) => w.get(e, A).x !== 100 + i).length, "wrong");
c = cmd(); c.spawn([H]); try { c.replay(w); console.log("spawned"); } catch (e) { console.log(String(e).slice(0, 100)); }
console.log("after", es.filter((e, i) => w.alive(e) && w.get(e, A).x !== 100 + i).length, "wrong of", es.length);
process.exit(0);
