const [root] = process.argv.slice(2);
if (process.env.TS) (globalThis as any).ICICLE_NO_WASM = true;
const C = await import(`${root}/packages/core/src/index.ts`);
const M = C.defineComponent("z.M", { k: C.enumOf("a", "b"), v: C.vec3f });
let mode = 0;
const plug = C.definePlugin({ name: "z", register: [M, C.defineSystem({ id: "z.s", on: C.Update, params: { commands: C.commands() }, run({ commands }: any) {
  if (mode === 1) { const v = [0, 0, 0]; for (let i = 1; i < 4; i++) { v[0] = i; commands.spawn([M, { v }]); } }
  if (mode === 2) { commands.spawn([M, { k: "b" }]); commands.spawn([M, { k: "zzz" }]); commands.spawn([M, {}]); }
  if (mode === 3) { commands.spawn([M, { k: "b" }]); try { commands.spawn([M, { k: "zzz" }]); } catch { } commands.spawn([M, {}]); }
} })] });
for (mode of [1, 2, 3]) { const app = C.createApp({ plugins: [C.TransformPlugin, plug], executor: "single" }); await app.start();
try { app.step(1 / 60); } catch (e) { console.log(mode, String(e)); }
const out: any[] = []; app.world.query(C.query([C.read(M)])).forEach((m: any) => out.push([m.k, m.v[0]])); console.log(mode, JSON.stringify(out)); }
process.exit(0);
