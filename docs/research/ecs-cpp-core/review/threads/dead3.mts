import { createApp, importPlugin } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/node-host.ts";
import { writeSync } from "node:fs";
const host = nodeHost();
import { Worker as W2, MessageChannel as MC } from "node:worker_threads";
const spawn = (l) => { const w = new W2(new URL("./tw-entry.ts", import.meta.url)); const { port1, port2 } = new MC(); w.postMessage({ port: port2 }, [port2]); return { postMessage: (m) => port1.postMessage(m), onMessage: (f) => port1.on("message", f), terminate() { w.terminate(); port1.close(); } }; };
let msgs = 0;
host.spawnTaskWorker = (l) => { const w = spawn(l); return { ...w, postMessage: (m) => { if (m.type === "run") msgs++; w.postMessage(m); } }; };
const app = createApp({ plugins: [await importPlugin({ module: new URL("./dead2-plug-wasm-ecs.ts", import.meta.url).href, export: "P" })], host, workers: +(process.env.W ?? 1) });
await app.start(); { const { X } = await import("./dead2-plug-wasm-ecs.ts"); app.world.spawn([X, {}]); }
// The kernel watchdog: a thread that says where the App Thread stopped.
import { Worker } from "node:worker_threads";
const beat = new Int32Array(new SharedArrayBuffer(4));
new Worker("const {workerData:b}=require('node:worker_threads');const fs=require('fs');let last=-1;setInterval(()=>{if(b[0]===last){fs.writeSync(1,'wasm-ecs HUNG at step '+last+'\\n');process.kill(process.pid,'SIGKILL')}last=b[0]},4000)", { eval: true, workerData: beat }).unref();
for (let i = 0; i < +(process.env.STEPS ?? 5000); i++) { app.step(1/60); beat[0]++; if (i % 16 === 0) await new Promise(r => setTimeout(r, 0)); }
writeSync(1, "wasm-ecs finished, run messages " + msgs + "\n");
await app.dispose(); process.exit(0);
