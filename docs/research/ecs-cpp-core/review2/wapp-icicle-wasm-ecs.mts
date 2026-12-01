const R = "/home/loki/Workspace/icicle-game/icicle-wasm-ecs";
if (process.env.NOWASM) (globalThis as any).ICICLE_NO_WASM = true;
const k: any = await import(R + "/packages/core/src/index.ts");
const { nodeHost }: any = await import(R + "/packages/host-node/src/index.ts");
const { A, V, L, T, O }: any = await import("./wplug-icicle-wasm-ecs.ts");
const hash = (w: any) => { let h = 2166136261; const mix = (x: number) => { h = Math.imul(h ^ (x | 0), 16777619) >>> 0; }; let n = 0;
  for (const a of w.archetypes) for (const c of a.components) if (!c.object) { } 
  for (const C of [A, V, L, T]) w.query(k.query([k.read(C)])).forEach((v: any, e: number) => { n++; mix(e); mix(e / 2 ** 32); const g = w.get(e, C); const s = JSON.stringify(g, (_: any, x: any) => typeof x === "number" && !Number.isFinite(x) ? String(x) : Object.is(x, -0) ? "-0" : x); for (let i = 0; i < s.length; i++) mix(s.charCodeAt(i)); });
  for (const e of w.roots()) { mix(e); const o = w.get(e, O); if (o) mix(o.o); for (const c of w.children(e)) mix(c); }
  return n + ":" + w.roots().length + ":" + h; };
for (const o of [{ executor: "single" }, { executor: "parallel", host: nodeHost(), workers: 1 }, { executor: "parallel", host: nodeHost(), workers: 3 }] as any[]) {
  const p = await k.importPlugin({ module: new URL("./wplug-icicle-wasm-ecs.ts", import.meta.url).href, export: "P" });
  const app = k.createApp({ plugins: [p], ...o }); await app.start();
  for (let i = 0; i < 3000; i++) app.world.spawn([A, { x: i, seed: i * 31 }], ...(i % 3 ? [[V, { n: i }]] : []), ...(i % 5 ? [] : [[L, { to: 0 }]]));
  const out: string[] = []; for (let i = 0; i < 25; i++) { try { app.step(1 / 60); } catch (e) { out.push(String(e).slice(0, 120)); break; } if (i % 4 === 0 || i === 24) out.push(hash(app.world)); }
  console.log("icicle-wasm-ecs", process.env.NOWASM ? "TS" : "", o.executor, o.workers ?? "", out.slice(-2).join(" | "), k.worldHash(app.world).hash);
  await app.dispose();
}
