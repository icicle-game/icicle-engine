import { commands, defineComponent, definePlugin, defineSystem, parallelQuery, query, read, write, res, defineResource, Update, u32 } from "@icicle-engine/core";
export const Big: any = defineComponent("g.Big", { ...Object.fromEntries(Array.from({ length: 512 }, (_, k) => ["f" + k, u32])) } as any);
export const Out: any = defineComponent("g.Out", { seen: u32, grow: u32, timers: u32 });
let timers = 0, started = false;
const s = defineSystem({ id: "g.s", on: Update, params: { q: parallelQuery([read(Big), write(Out)]) }, run: ({ q }: any) => { if (!started) { started = true; setInterval(() => timers++, 1); } q.forEach((b: any, o: any) => { o.seen += b.f511; o.timers = timers; }); } });
const g = defineSystem({ id: "g.g", on: Update, params: { q: parallelQuery([read(Big), read(Out)]), cmd: commands() }, run: ({ q, cmd }: any) => q.forEach((b: any, o: any) => { if (o.grow) for (let i = 0; i < 2; i++) cmd.spawn([Big, { f0: 1, f511: 7 }], [Out, { grow: 0 }]); }) });
export const P = definePlugin({ name: "g", register: [Big, Out, g, s] as any });
