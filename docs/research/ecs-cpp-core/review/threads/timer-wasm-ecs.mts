import { createApp, importPlugin, query, read } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/node-host.ts";
import { Beat } from "./timer-plug-wasm-ecs.ts";
const app = createApp({ plugins: [await importPlugin({ module: new URL("./timer-plug-wasm-ecs.ts", import.meta.url).href, export: "P" })], host: nodeHost(), workers: 1 });
await app.start();
app.world.spawn([Beat, {}]);
const t0 = performance.now(); let n = 0;
while (performance.now() - t0 < 10000) { app.step(1/60); n++; await new Promise(r => setTimeout(r, 15));
 if (n % 120 === 0) app.world.query(query([read(Beat)])).forEach((b) => console.log("wasm-ecs", "t", ((performance.now()-t0)/1000).toFixed(1), "steps", n, "10ms timer fired", b.beats, "1ms async hops", b.awaits)); }
await app.dispose();
