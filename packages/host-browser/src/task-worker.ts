/** The entry module of every Task Pool Worker the Browser Host starts. */
import { serveTaskWorker } from "@icicle-engine/core";
import { describe } from "./errors.ts";

// A dedicated worker's global scope talks to the App Worker like a MessagePort.
const scope = globalThis as unknown as MessagePort;
const died = serveTaskWorker({
  postMessage: (message) => scope.postMessage(message),
  onMessage: (listener) => scope.addEventListener("message", ({ data }) => listener(data)),
});
// A closed Worker takes no more tasks, and nothing tells the App Worker, so it says so first.
const close = globalThis.close.bind(globalThis);
globalThis.close = () => {
  died("it called close()");
  close();
};
// The App Worker hears of uncaught errors on its own, but not of unhandled rejections.
addEventListener("unhandledrejection", (e) => {
  e.preventDefault();
  scope.postMessage({ type: "uncaught", message: `Unhandled rejection: ${describe(e.reason)}` });
});
