const k: any = await import("/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts");
const { nodeHost }: any = await import("/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/index.ts");
const { A, B }: any = await import("./splug-icicle-wasm-ecs.ts");
for (const workers of [1, 2, 4]) {
  const p = await k.importPlugin({ module: new URL("./splug-icicle-wasm-ecs.ts", import.meta.url).href, export: "P" });
  const app = k.createApp({ plugins: [p], executor: "parallel", host: nodeHost(), workers }); await app.start();
  const one = k.createApp({ plugins: [p], executor: "single" }); await one.start();
  const es: number[] = [];
  for (let i = 0; i < 4000; i++) { es.push(app.world.spawn([A])); one.world.spawn([A]); }
  let fails = 0, wrong = 0;
  let s = 7; const r = () => (s = (s * 48271) % 2147483647) / 2147483647;
  for (let i = 0; i < 500; i++) {
    if (r() < 0.1) {
      // a failing Step: run on the parallel App only, then put every A back
      const keep = new Map<number, any>(); app.world.query(k.query([k.read(A)])).forEach((a: any, e: number) => keep.set(e, a.n));
      const e = es[(r() * es.length) | 0]; app.world.insert(e, A, { n: 1, bad: 1 + ((r() * 4) | 0) });
      let f: any; try { app.step(1 / 60); } catch (x) { f = String(x); } if (!f) console.log("no failure?"); fails++;
      for (const [e, n] of keep) app.world.insert(e, A, { n, bad: 0 });
      
    } else { for (const a of [app, one]) { if (i % 7 === 0) es.length && a.world.spawn([B, { n: 1 }]); if (i % 50 === 3) for (let q = 0; q < 300; q++) a.world.spawn([A]); a.step(1 / 60); } }
    if (i % 5 === 0) await new Promise((f) => setTimeout(f, r() * 3));
    let x = "", y = ""; app.world.query(k.query([k.read(A)])).forEach((a: any) => { x += a.n + ","; }); one.world.query(k.query([k.read(A)])).forEach((a: any) => { y += a.n + ","; });
    if (x !== y) { wrong++; if (wrong === 1) console.log("first difference at step", i); }
  }
  // after failures: every A is incremented by as many each Step
  let odd = 0; for (let i = 0; i < 100; i++) { for (let q = 0; q < 40; q++) app.world.spawn([A]); const before = new Map<number, number>(); app.world.query(k.query([k.read(A)])).forEach((a: any, e: number) => before.set(e, a.n)); app.step(1 / 60); app.world.query(k.query([k.read(A)])).forEach((a: any, e: number) => { if (a.n !== before.get(e)! + 4) odd++; }); }
  console.log("icicle-wasm-ecs workers", workers, "failed Steps", fails, "steps that differ from single", wrong, "rows not run 4 times after failures", odd);
  await app.dispose(); await one.dispose();
}
