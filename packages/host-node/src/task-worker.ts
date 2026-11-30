import { MessagePort, workerData } from "node:worker_threads";
import { type Optional, serveTaskWorker } from "@icicle-engine/core";

// The entry module of every Task Pool Worker the Node Host starts; it talks to the App Thread over
// the port it is started with.
const port: unknown = workerData;
if (!(port instanceof MessagePort)) {
  throw new Error("The Task Pool Worker entry must run in a worker thread given its port.");
}
const died = serveTaskWorker(
  {
    postMessage: (message) => port.postMessage(message),
    onMessage: (listener) => port.on("message", listener),
  },
  performance,
);

let uncaught: Optional<string>;
// Node ends a worker thread on an error nothing catches; the App Thread logs it.
process.on("uncaughtExceptionMonitor", (e, origin) => {
  const at = e instanceof Error && /file:\/\/\S+?:\d+:\d+/.exec(e.stack ?? "")?.[0];
  // The place in the file, whichever load of it this is.
  const where = at ? ` (at ${at.replace(/\?[^:]*/, "")})` : "";
  uncaught =
    origin === "unhandledRejection"
      ? `Unhandled rejection: ${e instanceof Error ? e.message : String(e)}${where}`
      : `Uncaught ${String(e)}${where}`;
  port.postMessage({ type: "uncaught", message: uncaught });
});
process.on("exit", (code) => died(uncaught ?? `its thread exited with code ${code}`));
