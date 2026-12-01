import { defineComponent, definePlugin, defineSystem, parallelQuery, write, Update, u32 } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
export const Beat = defineComponent("t.Beat", { beats: u32, awaits: u32, runs: u32 });
let beats = 0, awaits = 0, started = false;
const beat = defineSystem({ id: "t.beat", on: Update, params: { q: parallelQuery([write(Beat)]) },
  run: ({ q }) => { if (!started) { started = true; setInterval(() => beats++, 10);
      (async () => { const { setTimeout: s } = await import("node:timers/promises"); const fs = await import("node:fs/promises"); for (;;) { await fs.stat("/tmp"); awaits++; await s(1);} })(); }
    q.forEach((b) => { b.beats = beats; b.awaits = awaits; b.runs++; }); } });
export const P = definePlugin({ name: "t", register: [Beat, beat] });
