import { createApp, importPlugin } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/node-host.ts";
import { X } from "./close-plug-wasm-ecs.ts";
import { Worker as W2, MessageChannel as MC } from "node:worker_threads";
const host: any = nodeHost();
host.spawnTaskWorker = () => { throw 0 };
host.spawnTaskWorker = () => { const w = new W2(new URL("./close-entry-wasm-ecs.ts", import.meta.url)); const { port1, port2 } = new MC(); w.postMessage({ port: port2 }, [port2]); return { postMessage: (m: any) => port1.postMessage(m), onMessage: (f: any) => port1.on("message", f), terminate() { w.terminate(); port1.close(); } }; };
const app = createApp({ plugins: [await importPlugin({ module: new URL("./close-plug-wasm-ecs.ts", import.meta.url).href, export: "P" })], host, workers: 1 });
await app.start();
const e = app.world.spawn([X, { close: 1 }]);
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
for (let i = 1; i <= 8; i++) { let r = "ok"; try { app.step(1/60); } catch (x: any) { r = x.message.slice(0, 80); } const a = app.world.get(e, X)!.n; await sleep(5); console.log("wasm-ecs step", i, r, "n right after", a, "5 ms later", app.world.get(e, X)!.n); }
await app.dispose(); process.exit(0);
