import { parentPort } from "node:worker_threads"; import { writeSync } from "node:fs";
(globalThis as any).fsw = (t: string) => writeSync(1, t);
const { serveTaskWorker } = await import("./tw-copy.ts");
// as host-node's: the port is a MessagePort
parentPort!.once("message", ({ port }) => { const died = serveTaskWorker({ postMessage: (m: unknown) => port.postMessage(m), onMessage: (l: (m: unknown) => void) => port.on("message", l) }, performance); process.on("exit", (c) => died("exit " + c)); });
