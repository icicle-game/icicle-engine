import * as k from "/home/loki/Workspace/icicle-game/icicle-engine/packages/core/src/index.ts";
export const C: any = k.defineComponent("g.C", { x: k.f32 });
export const N: any = k.defineComponent("g.N", { x: k.f32 });
export const AnyPlugin: any = k.definePlugin({ name: "g", register: [C, N,
  k.defineSystem({ id: "g.s", on: k.Update, params: { par: k.parallelQuery([k.write(C)], { slicePartitions: 8 }), seen: k.query([], { changed: [C] }), cmd: k.commands() },
    run({ par, seen, cmd }: any) {
      seen.any();
      let s = 0; for (let i = 0; i < 3e6; i++) s += i; // other Workers run their Slices meanwhile
      par.forEach((c: any) => { c.x += s > 0 ? 1 : 0; });
      if (!seen.any()) cmd.spawn([N]);
    } }),
  k.defineSystem({ id: "g.wait", on: k.Update, pinned: true, params: {}, run() {} }),
] });
