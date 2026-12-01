// A value a field refuses, given to World.spawn / World.insert directly (baseline too): the Entity is alive, in no list, and despawning it empties the root list.
const root = process.argv[2]; const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const K = C.defineComponent("g.K", { k: C.enumOf("a", "b") });
const b = createRegistryBuilder(); for (const c of [K, C.ChildOf]) b.add(c.id.split(".")[0], ComponentKind, c);
{ const w: any = createWorld(b.build()); for (let i = 0; i < 3; i++) w.spawn([K]);
try { w.spawn([K, { k: "zz" }]); } catch (e) { console.log(String(e)); }
console.log("alive", w.alive(3), "roots", w.roots()); w.despawn(3); console.log("roots after despawn", w.roots()); }
{ const w: any = createWorld(b.build()); const es = [0, 1, 2].map(() => w.spawn([K])); w.insert(es[2], C.ChildOf);
w.despawn(es[2]); const n = w.spawn([K]); console.log("after insert(ChildOf) without value, despawn, spawn: alive", w.alive(n), "roots", w.roots(), "children of 0", (() => { try { return w.children(es[0]).length; } catch (e) { return String(e); } })()); }
process.exit(0);
