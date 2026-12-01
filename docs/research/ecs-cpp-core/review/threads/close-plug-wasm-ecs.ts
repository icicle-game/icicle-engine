import { defineComponent, definePlugin, defineSystem, parallelQuery, write, Update, u32 } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
export const X = defineComponent("c.X", { n: u32, close: u32 });
const s = defineSystem({ id: "c.s", on: Update, params: { q: parallelQuery([write(X)]) }, run: ({ q }) => q.forEach((x) => { x.n++; if (x.close && x.n === 2) (globalThis as any).closeLikeBrowser?.(); }) });
export const P = definePlugin({ name: "c", register: [X, s] });
