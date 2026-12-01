const root = process.argv[2]; const k: any = await import(`${root}/packages/core/src/index.ts`); const { nodeHost } = await import(`${root}/packages/host-node/src/node-host.ts`);
const m = new URL("./timer-plug.ts?r=" + encodeURIComponent(root), import.meta.url).href; const { T } = await import(m);
const app = k.createApp({ plugins: [await k.importPlugin({ module: m, export: "P" })], host: nodeHost(), executor: "parallel", workers: 2 }); await app.start(); for (let i = 0; i < 2000; i++) app.world.spawn([T]); for (let i = 0; i < 50; i++) app.step(1 / 60);
if (process.argv[3]) await app.dispose(); console.log("end", process.argv[3]);
