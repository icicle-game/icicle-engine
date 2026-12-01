// An Entity of another World (or forged): the generation a freed index will have next.
const root = process.argv[2]; const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const cm = await import(`${S}/commands.ts`);
const A = C.defineComponent("g.A", { x: C.u32 }), B = C.defineComponent("g.B", { m: C.array(C.u32, 16) });
for (const how of ["cmd despawn", "cmd insert", "cmd remove", "despawn", "get"]) for (const others of [0, 5]) {
const b = createRegistryBuilder(); for (const c of [A, B, C.ChildOf]) b.add(c.id.split(".")[0], ComponentKind, c);
const w: any = createWorld(b.build()); const es = Array.from({ length: 3 }, (_, x) => w.spawn([B, { m: Array(16).fill(x + 1) }]));
const os = Array.from({ length: others }, (_, x) => w.spawn([A, { x: x + 10 }]));
const e = w.spawn([A, { x: 1 }]); w.despawn(e); const f = e + 2 ** 32;
const c = cm.createWordCommands ? cm.createWordCommands(w) : cm.createCommandBuffer(); let err = "";
try { if (how === "cmd despawn") c.despawn(f); if (how === "cmd insert") c.insert(f, B, { m: Array(16).fill(99) }); if (how === "cmd remove") c.remove(f, A); if (how === "despawn") w.despawn(f); if (how === "get") console.log(w.get(f, A)); c.replay(w); } catch (x) { err = String(x).slice(0, 80); }
let after = ""; try { const n = [w.spawn([A, { x: 77 }]), w.spawn([A, { x: 78 }])]; after = JSON.stringify([n.map((n) => w.get(n, A)?.x), new Set(n).size, w.roots().length, es.map((e) => w.get(e, B).m[0]), os.map((o) => w.get(o, A)?.x), w.archetypes.map((a: any) => a.chunks.map((c: any) => c.length))]); } catch (x) { after = "BROKEN " + String(x).slice(0, 90); }
console.log(how.padEnd(12), others, "err:", err || "-", "| after", after); }
process.exit(0);
