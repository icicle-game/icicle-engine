const R = "/home/loki/Workspace/icicle-game/icicle-ecs-core/packages/core/src";
const root = process.argv[2] ?? "/home/loki/Workspace/icicle-game/icicle-ecs-core";
const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`);
const { createWorld } = await import(`${S}/world.ts`);
const { createRegistryBuilder } = await import(`${S}/registry.ts`);
const { ComponentKind } = await import(`${S}/component.ts`);
const cm = await import(`${S}/commands.ts`);
const mk = (cs: any[], o: any = {}) => { const b = createRegistryBuilder(); for (const c of cs) b.add(c.id.split(".")[0], ComponentKind, c); return createWorld(b.build(), o); };
const cmds = (w: any) => cm.createWordCommands ? cm.createWordCommands(w) : cm.createCommandBuffer();
const t = (name: string, f: () => unknown) => { try { console.log(name, "->", JSON.stringify(f())); } catch (e) { console.log(name, "-> THROW", String(e).slice(0, 160)); } };
const A = C.defineComponent("g.A", { x: C.f32 });
// 1. Chunk bytes past 4 GiB
const Huge = C.defineComponent("g.Huge", { a: C.array(C.mat4x4f, 2 ** 18) }); // 16 MiB a row
t("huge bytes by World", () => { const w: any = mk([A, Huge]); const a = w.spawn([A, { x: 7 }]); try { w.spawn([Huge]); } catch (e) { console.log("  spawn:", String(e).slice(0, 120)); } try { w.spawn([Huge]); } catch (e) { console.log("  spawn2:", String(e).slice(0, 120)); } const b = w.spawn([A, { x: 8 }]); return [w.get(a, A), w.get(b, A), w.roots(), w.archetypes.map((x: any) => x.chunks.map((c: any) => c.length))]; });
t("huge bytes by Commands", () => { const w: any = mk([A, Huge]); const a = w.spawn([A, { x: 7 }]); const c = cmds(w); c.spawn([Huge]); try { c.replay(w); } catch (e) { console.log("  replay:", String(e).slice(0, 120)); } const b = w.spawn([A, { x: 8 }]); return [w.get(a, A), w.get(b, A), w.roots(), w.archetypes.map((x: any) => x.chunks.map((c: any) => c.length))]; });
// 2. temporary index overflow
t("temporary past the end", () => { const w: any = mk([A]); const c = cmds(w); c.spawn([A, { x: 1 }]); c.spawn([A, { x: 2 }]); c.mark?.(); c.spawn([A, { x: 3 }]); c.despawn(-(2 ** 32 - 1)); c.replay(w); return w.roots(); });
// 3. insert ChildOf without value
t("insert ChildOf without value", () => { const w: any = mk([A, C.ChildOf]); const es = [0, 1, 2].map((x) => w.spawn([A, { x }])); w.insert(es[2], C.ChildOf); const r = [w.roots(), w.children(es[0])]; w.despawn(es[1]); return [...r, w.roots(), w.children(es[0])]; });
t("cmd insert ChildOf {}", () => { const w: any = mk([A, C.ChildOf]); const es = [0, 1, 2].map((x) => w.spawn([A, { x }])); const c = cmds(w); c.insert(es[2], C.ChildOf, {}); c.replay(w); return [w.roots(), w.children(es[0])]; });
process.exit(0);
