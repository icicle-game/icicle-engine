import * as k from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts"; const K: any = k;
export const A: any = K.defineComponent("u.A", { x: K.f32 });
export const P: any = K.definePlugin({ name: "u", register: [A,
  K.defineSystem({ id: "u.s", on: K.Update, params: { q: K.parallelQuery([K.read(A)]), cmd: K.commands() },
    run({ q, cmd }: any) { let d = false; q.forEach(() => { if (!d) { d = true; cmd.spawn([A]); cmd.despawn(undefined); } }); } })] });
