import { commands, defineComponent, definePlugin, defineSystem, parallelQuery, read, write, Update, u32 } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
export const Big = defineComponent("g.Big", { ...Object.fromEntries(Array.from({ length: 512 }, (_, k) => ["f" + k, u32])) } as any);
export const Out = defineComponent("g.Out", { seen: u32, grow: u32 });
const s = defineSystem({ id: "g.s", on: Update, params: { q: parallelQuery([read(Big), write(Out)]) }, run: ({ q }) => q.forEach((b: any, o: any) => { o.seen += b.f511; }) });
const g = defineSystem({ id: "g.g", on: Update, params: { q: parallelQuery([read(Big), read(Out)]), cmd: commands() }, run: ({ q, cmd }) => q.forEach((b: any, o: any) => { if (o.grow) for (let i = 0; i < 2; i++) cmd.spawn([Big, { f0: 1, f511: 7 }], [Out, { grow: 0 }]); }) });
export const P = definePlugin({ name: "g", register: [Big, Out, g, s] });
