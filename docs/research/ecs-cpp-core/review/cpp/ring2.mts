// 1 vehicle of 40 parts and 6 bullets despawned per step for a while, all by Commands
const root = process.argv[2]; const C = await import(`${root}/packages/core/src/index.ts`);
let hit = 0; const runs = 200;
for (let r = 0; r < runs; r++) {
  const parts = 1 + (r % 50), bullets = 1 + (r % 7); let q: number[] = [];
  const plug = C.definePlugin({ name: "z", register: [C.defineSystem({ id: "z.s", on: C.Update, params: { commands: C.commands() }, run({ commands }: any) { for (const e of q) commands.despawn(e); } })] });
  const app = C.createApp({ plugins: [C.TransformPlugin, plug], executor: "single" }); await app.start(); const w = app.world;
  const vs: number[] = [], bs: number[] = []; for (let i = 0; i < 30; i++) { const v = w.spawn(); for (let k = 0; k < parts; k++) w.spawn([C.ChildOf, { parent: v }]); vs.push(v); for (let k = 0; k < bullets; k++) bs.push(w.spawn()); }
  for (let i = 0; i < 30; i++) { q = [vs.pop()!, ...bs.splice(0, bullets)]; app.step(1 / 60); }
  const made = Array.from({ length: 30 * (1 + parts + bullets) }, () => w.spawn()); if (new Set(made).size !== made.length) hit++;
  await app.dispose();
}
console.log("runs with duplicate Entities", hit, "of", runs); process.exit(0);
