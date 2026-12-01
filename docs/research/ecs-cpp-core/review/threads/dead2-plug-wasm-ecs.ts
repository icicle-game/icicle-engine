import { defineComponent, defineMessage, definePlugin, defineSystem, parallelQuery, read, writeMessages, res, Time, Update, u32 } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
const N = 200;
export const X = defineComponent("d.X", { x: u32 });
export const msgs = Array.from({ length: N }, (_, i) => defineMessage("d.m" + i, Object.fromEntries(Array.from({ length: 1024 }, (_, k) => ["f" + k, u32]))));
const systems = msgs.map((m, i) => defineSystem({ id: "d.s" + i, on: Update, params: { q: parallelQuery([read(X)]), out: writeMessages(m), time: res(Time) },
  run: ({ q, out, time }) => { for (const t = performance.now() + (globalThis.process?.env.BUSY ?? 0) / 1000; performance.now() < t; );
    if ((time.frame * 7 + i * 13) % +(globalThis.process?.env.MOD ?? 66) === 0) for (let k = 0; k < 5; k++) out.write({ f0: i });
  } }));
export const P = definePlugin({ name: "d", register: [X, ...msgs, ...systems] });
