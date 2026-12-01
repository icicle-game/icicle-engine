// A value whose getter records another Command.
const R = process.env.ROOT!;
const core: any = await import(R + "/packages/core/src/index.ts");
const { createApp, definePlugin, defineComponent, defineSystem, Update, commands, query, read, f32, u32, vec2u } = core;
const A = defineComponent("n.A", { x: f32, y: f32 }), B = defineComponent("n.B", { v: f32 });
const W = defineComponent("n.W", { a: vec2u, b: vec2u });
let act: (c: any) => void = () => {};
const plug = definePlugin({ name: "n", register: [A, B, W, defineSystem({ id: "n.s", on: Update, pinned: true, params: { cmd: commands() }, run: ({ cmd }: any) => act(cmd) })] });
const go = async (name: string, f: (cmd: any, w: any) => void) => {
  const app = createApp({ plugins: [plug], executor: "single" }); await app.start();
  let err: any; act = (c) => f(c, app.world);
  try { app.step(0); } catch (e) { err = String(e); }
  const dump = (C: any, g: any) => { const o: any[] = []; app.world.query(query([read(C)])).forEach((r: any, e: any) => { o.push([e, g(r)]); }); return o; };
  console.log(name, JSON.stringify({ A: dump(A, (r: any) => [r.x, r.y]), B: dump(B, (r: any) => r.v), W: dump(W, (r: any) => [[...r.a], [...r.b]]), err }));
  await app.dispose();
};
await go("spawn in spawn's value ", (c) => { c.spawn([A, { get x() { c.spawn([B, { v: 5 }]); return 1; }, y: 2 }]); c.spawn([B, { v: 6 }]); });
await go("spawn in insert's value", (c, w) => { const e = w.spawn(); c.insert(e, A, { get x() { c.spawn([B, { v: 5 }]); return 1; }, y: 2 }); c.spawn([B, { v: 6 }]); });
await go("despawn in spawn's     ", (c, w) => { const e = w.spawn([B, { v: 1 }]); c.spawn([A, { get x() { c.despawn(e); return 1; }, y: 2 }]); });
await go("same Component, aligned", (c) => { const e = c.spawn(); c.spawn([W, { get a() { c.insert(e, W, { a: [7, 7], b: [8, 8] }); return [1, 2]; }, b: undefined }]); });
