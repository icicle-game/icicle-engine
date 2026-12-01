const root = process.argv[2]; const k: any = await import(`${root}/packages/core/src/index.ts`); const { nodeHost } = await import(`${root}/packages/host-node/src/node-host.ts`);
const m = new URL("./timer-plug.ts?r=" + encodeURIComponent(root), import.meta.url).href; const { T } = await import(m);
const app = k.createApp({ plugins: [await k.importPlugin({ module: m, export: "P" })], host: nodeHost(), executor: "parallel", workers: 2 }); await app.start(); for (let i = 0; i < 2000; i++) app.world.spawn([T]);
const t0 = performance.now(); let n = 0; while (performance.now() - t0 < 3000) { app.step(1 / 60); n++; await new Promise((r) => setTimeout(r, 16)); }
let max = 0; app.world.query(k.query([k.read(T)])).forEach((o: any) => { max = Math.max(max, o.timers); }); console.log(root.slice(-14), "steps", n, "1ms-interval fires in 3 s", max); await app.dispose(); process.exit(0);
