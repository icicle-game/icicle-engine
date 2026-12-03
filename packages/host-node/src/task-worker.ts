import "./engine-hooks.ts";
import { MessagePort, workerData } from "node:worker_threads";
import { type Optional, serveTaskWorker } from "@icicle-engine/core";

// The entry module of every Task Pool Worker the Node Host starts; it talks to the App Thread over
// the port it is started with.
const rawPort: unknown = workerData;
if (!(rawPort instanceof MessagePort)) {
  throw new Error("The Task Pool Worker entry must run in a worker thread given its port.");
}
const port: MessagePort = rawPort;
const died = serveTaskWorker(
  {
    postMessage: (message) => port.postMessage(message),
    onMessage: (listener) => port.on("message", listener),
  },
  performance,
);

let uncaught: Optional<string>;
function extractLocation(e: unknown): string {
  if (!(e instanceof Error) || !e.stack) return "";
  const fileUrl = /file:\/\/\S+?:\d+:\d+/.exec(e.stack)?.[0];
  if (fileUrl) return ` (at ${fileUrl.replace(/\?[^:]*/, "")})`;
  const absPath = /(\/[^\s():]+:\d+:\d+)/.exec(e.stack)?.[1];
  if (absPath) return ` (at file://${absPath.replace(/\?[^:]*/, "")})`;
  return "";
}

function reportUncaught(e: unknown, origin: string): void {
  if (uncaught !== undefined) return;
  const where = extractLocation(e);
  uncaught =
    origin === "unhandledRejection"
      ? `Unhandled rejection: ${e instanceof Error ? e.message : String(e)}${where}`
      : `Uncaught ${String(e)}${where}`;
  port.postMessage({ type: "uncaught", message: uncaught });
}

// End a worker thread on an error nothing catches; the App Thread logs it.
process.on("uncaughtExceptionMonitor", (e, origin) => {
  reportUncaught(e, origin);
});
process.on("unhandledRejection", (reason) => {
  reportUncaught(reason, "unhandledRejection");
  process.exit(1);
});
process.on("exit", (code) => died(uncaught ?? `its thread exited with code ${code}`));
