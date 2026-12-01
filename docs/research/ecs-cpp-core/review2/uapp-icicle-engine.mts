const k: any = await import("/home/loki/Workspace/icicle-game/icicle-engine/packages/core/src/index.ts");
const { nodeHost }: any = await import("/home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/index.ts");
const { A }: any = await import("./uplug-icicle-engine.ts");
for (const o of [{ executor: "single" }, { executor: "parallel", host: nodeHost(), workers: 1 }] as any[]) {
  const p = await k.importPlugin({ module: new URL("./uplug-icicle-engine.ts", import.meta.url).href, export: "P" });
  const app = k.createApp({ plugins: [p], ...o }); await app.start(); app.world.spawn([A]);
  let err = "no error"; try { app.step(0); } catch (e) { err = String(e); }
  console.log("icicle-engine", o.executor, err); await app.dispose();
}
