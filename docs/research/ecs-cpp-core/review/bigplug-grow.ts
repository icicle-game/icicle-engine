import * as k from "/home/loki/Workspace/icicle-game/icicle-ecs/packages/core/src/index.ts";
import { isMainThread } from "node:worker_threads"; if (!isMainThread) (SharedArrayBuffer as any).prototype.grow = () => { throw new RangeError("SharedArrayBuffer.prototype.grow: Out of memory"); };
export const C: any = k.defineComponent("g.C", { x: k.f32, y: k.f32 });
export const P: any = k.defineResource("g.Plan", { n: k.u32, len: k.u32 });
export const BigPlugin: any = k.definePlugin({ name: "g", register: [C, P,
  k.defineSystem({ id: "g.big", on: k.Update, params: { p: k.res(P), cmd: k.commands() },
    run({ p, cmd }: any) { if (p.len) throw new Error("e".repeat(p.len)); for (let i = 0; i < p.n; i++) cmd.insert(0, C, { x: i + 0.123456789012, y: -i / 3 }); } }),
  k.defineSystem({ id: "g.wait", on: k.Update, pinned: true, params: {}, run() {} }),
] });
