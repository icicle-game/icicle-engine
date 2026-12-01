import * as k from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts"; const K: any = k;
export const A: any = K.defineComponent("s.A", { n: K.u32, bad: K.u32 }), B: any = K.defineComponent("s.B", { n: K.u32 });
export const M: any = K.defineMessage("s.M", { n: K.u32 });
const many = Object.fromEntries(Array.from({ length: 60 }, (_, i) => [`q${i}`, K.query([K.read(A)], {})]));
export const P: any = K.definePlugin({ name: "s", register: [A, B, M,
  ...[0, 1, 2, 3].map((i) => K.defineSystem({ id: "s.s" + i, on: i === 3 ? K.PostUpdate ?? K.Update : K.Update, params: { q: K.parallelQuery([K.write(A)], { slicePartitions: 8 }), cmd: K.commands(), m: K.writeMessages(M), log: K.logger(), ...(i === 1 ? many : {}) },
    run({ q, cmd, m }: any) { let c = 0; q.forEach((a: any, e: number) => { a.n++; if (a.bad === i + 1) throw "bad " + i; if (c++ === 0) m.write({ n: 1 }); if (i === 2 && a.n % 97 === 0) cmd.spawn([B, { n: 1 }]); }); } })),
  K.defineSystem({ id: "s.b", on: K.Update, params: { q: K.parallelQuery([K.write(B)]), r: K.readMessages(M), cmd: K.commands() }, run({ q, r, cmd }: any) { let n = 0; for (const _ of r) n++; q.forEach((b: any, e: number) => { b.n++; if (b.n > 5 && e % 3 === 0) cmd.despawn(e); }); } }),
] });
