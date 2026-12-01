const [root] = process.argv.slice(2); const p = `${root}/packages/core/src`;
const F = await import(`${p}/ecs-random.fixture.ts`); const { createWorld } = await import(`${p}/world.ts`); const CM = await import(`${p}/commands.ts`);
let pm: any; try { ({ pageMemory: pm } = await import(`${p}/kernels.ts`)); } catch {}
const make = { world: (r: any, chunkRows: number) => createWorld(r, { chunkRows, pageBytes: 4096, ...(pm && { memory: pm() }) }), commands: (w: any) => CM.createWordCommands ? CM.createWordCommands(w) : CM.createCommandBuffer() };
const C = await import(`${p}/app.ts`); const { TransformPlugin } = await import(`${p}/transform.ts`);
const s: string[] = [], t: string[] = [], x: string[] = [];
for (let i = 1; i <= 8; i++) { s.push(F.digestStructure(i, false, make)); t.push(F.digestStructure(i, true, make)); }
for (let i = 1; i <= 40; i++) { const app = C.createApp({ plugins: [TransformPlugin], executor: "single" }); await app.start(); x.push(F.digestTransforms(i, app)); await app.dispose(); }
console.log(JSON.stringify({ s, t, x }));
