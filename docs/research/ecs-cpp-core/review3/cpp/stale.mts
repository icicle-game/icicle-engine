const root = "/home/loki/Workspace/icicle-game/icicle-ecs-core"; const S = `${root}/packages/core/src`;
const C = await import(`${S}/index.ts`); const { createWorld } = await import(`${S}/world.ts`); const { createRegistryBuilder } = await import(`${S}/registry.ts`); const { ComponentKind } = await import(`${S}/component.ts`); const cm = await import(`${S}/commands.ts`);
const A = C.defineComponent("g.A", { m: C.mat4x4f }); const b = createRegistryBuilder(); b.add("g", ComponentKind, A);
const w: any = createWorld(b.build()); const { memory } = w.kernels; const c = cm.createWordCommands(w);
const g = memory.grow.bind(memory); let js = 0; memory.grow = (n: number) => { js += n; return g(n); };
for (let r = 0; r < 5; r++) { for (let i = 0; i < 200000; i++) c.spawn([A]); c.replay(w); console.log(memory.buffer.byteLength, g(0) * 65536, "heap", new Uint32Array(memory.buffer, 1024, 64)[26], "js grew", js); }
process.exit(0);
