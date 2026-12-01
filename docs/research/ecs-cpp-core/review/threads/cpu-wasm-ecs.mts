import { createApp, importPlugin } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/node-host.ts";
import { X } from "./close-plug-wasm-ecs.ts";
const app = createApp({ plugins: [await importPlugin({ module: new URL("./close-plug-wasm-ecs.ts", import.meta.url).href, export: "P" })], host: nodeHost(), workers: 14 });
await app.start(); for (let i = 0; i < 256*28; i++) app.world.spawn([X, {}]);
for (let i = 0; i < 100; i++) app.step(1/60);
const c0 = process.cpuUsage(); const t = []; for (let n = 0; n < 400; n++) { const a = performance.now(); app.step(1/60); t.push(performance.now() - a); await new Promise(r => setTimeout(r, 15)); }
const c = process.cpuUsage(c0); t.sort((a,b)=>a-b); console.log("wasm-ecs cpu ms/step", ((c.user+c.system)/1000/400).toFixed(2), "step ms median", t[200].toFixed(3), "p99", t[396].toFixed(2), "max", t[399].toFixed(2));
const c1 = process.cpuUsage(); await new Promise(r => setTimeout(r, 2000)); const c2 = process.cpuUsage(c1); console.log("idle cpu ms in 2 s", (c2.user+c2.system)/1000);
await app.dispose(); process.exit(0);
