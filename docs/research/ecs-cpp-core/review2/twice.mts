// A value whose getter records another Command.
const R = process.env.ROOT!;
const core: any = await import(R + "/packages/core/src/index.ts");
const { createApp, definePlugin, defineComponent, defineSystem, Update, commands, query, read, f32, u32, vec2u } = core;
const A = defineComponent("n.A", { x: f32, y: f32 }), B = defineComponent("n.B", { v: f32 });
const W = defineComponent("n.W", { a: vec2u, b: vec2u });
const O = core.defineObjectComponent("n.O");
let act: (c: any) => void = () => {};
const plug = definePlugin({ name: "n", register: [A, B, W, O, defineSystem({ id: "n.s", on: Update, pinned: true, params: { cmd: commands() }, run: ({ cmd }: any) => act(cmd) })] });
const go = async (name: string, f: (cmd: any, w: any) => void) => {
  const app = createApp({ plugins: [plug], executor: "single" }); await app.start();
  let err: any; act = (c) => f(c, app.world);
  try { app.step(0); } catch (e) { err = String(e); }
  const dump = (C: any, g: any) => { const o: any[] = []; app.world.query(query([read(C)])).forEach((r: any, e: any) => { o.push([e, g(r)]); }); return o; };
  console.log(name, JSON.stringify({ A: dump(A, (r: any) => [r.x, r.y]), B: dump(B, (r: any) => r.v), W: dump(W, (r: any) => [[...r.a], [...r.b]]), err }));
  await app.dispose();
};
let n = 0;
await go("getter then Object Component", (c) => { c.spawn([A, { get x() { return ++n; }, y: 2 }], [O, 1]); });
console.log("getter ran", n, "times");
