import { parentPort } from "node:worker_threads";
import { serveTaskWorker } from "@icicle-engine/core";

// The entry module of every Task Pool Worker the Node Host starts.
const port = parentPort;
if (!port) throw new Error("The Task Pool Worker entry must run in a worker thread.");
serveTaskWorker({
  postMessage: (message) => port.postMessage(message),
  onMessage: (listener) => port.on("message", listener),
});
