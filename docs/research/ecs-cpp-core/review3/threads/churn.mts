const W = "/home/loki/Workspace/icicle-game/icicle-ecs-core";
const k: any = await import(`${W}/packages/core/src/index.ts`); const { nodeHost } = await import(`${W}/packages/host-node/src/node-host.ts`); const { driveChurn } = await import(`${W}/packages/host-node/src/fixtures/churn.ts`);
const module = `file://${W}/packages/host-node/src/fixtures/churn.ts`;
const run = async (seed: number, o: any) => { const app = k.createApp({ plugins: [await k.importPlugin({ module, export: "ChurnPlugin" })], ...o }); await app.start(); const out = driveChurn(app, seed, 70); await app.dispose(); return out; };
for (let seed = 101; seed < 113; seed++) { const want = await run(seed, { executor: "single" }); for (const w of [1, 2, 6]) { const got = await run(seed, { host: nodeHost(), executor: "parallel", workers: w }); const d = got.findIndex((x: string, i: number) => x !== want[i]); if (d >= 0) console.log("DIFF", seed, w, d, got[d], want[d]); } }
// two at once, interleaved
const mk = async () => { const a = k.createApp({ plugins: [await k.importPlugin({ module, export: "ChurnPlugin" })], host: nodeHost(), executor: "parallel", workers: 3 }); await a.start(); return a; };
const a = await mk(), b = await mk(); const ra: any[] = [], rb: any[] = []; for (let i = 0; i < 4; i++) { ra.push(driveChurn(a, i, 15)); await a.app; rb.push(driveChurn(b, i, 15)); } console.log("two apps equal", JSON.stringify(ra) === JSON.stringify(rb)); await a.dispose(); rb.push(driveChurn(b, 9, 15)); await b.dispose(); console.log("done"); process.exit(0);
