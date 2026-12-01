const [root] = process.argv.slice(2);
if (process.env.TS) (globalThis as any).ICICLE_NO_WASM = true;
const C = await import(`${root}/packages/core/src/index.ts`);
const M = C.defineComponent("z.M", { v: C.f32 }); const N = C.defineTag("z.N");
const plug = C.definePlugin({ name: "z", register: [M, N, C.defineSystem({ id: "z.s", on: C.Update, params: { commands: C.commands(), q: C.query([C.read(M)], { without: [N] }) }, run({ commands, q }: any) { q.forEach((m: any) => commands.spawn([M, m], [N])); } })] });
const app = C.createApp({ plugins: [plug], executor: "single" }); await app.start(); app.world.spawn([M, { v: 7 }]); app.step(1 / 60);
app.world.query(C.query([C.read(M)], { with: [N] })).forEach((m: any) => console.log("copied", m.v)); process.exit(0);
