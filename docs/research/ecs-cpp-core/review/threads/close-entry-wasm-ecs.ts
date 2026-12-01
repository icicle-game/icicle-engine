import { parentPort } from "node:worker_threads";
import { serveTaskWorker } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
parentPort!.once("message", ({ port }) => { let closing = false;
  const died = serveTaskWorker({ postMessage: (m: unknown) => port.postMessage(m), onMessage: (l: (m: unknown) => void) => port.on("message", (m: unknown) => { if (!closing) l(m); }) }, performance);
  // As host-browser: close() lets the script go on, but the thread takes no more messages.
  (globalThis as any).closeLikeBrowser = () => { died("it called close()"); closing = true; }; });
