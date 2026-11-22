// biome-ignore lint/correctness/noNodejsModules: this module runs only in tests, as a Task Pool Worker.
import { parentPort } from "node:worker_threads";
import { serveTaskWorker } from "@icicle-engine/core";

const port = parentPort;
if (port) {
  serveTaskWorker({
    postMessage: (message) => port.postMessage(message),
    onMessage: (listener) => port.on("message", listener),
  });
}
