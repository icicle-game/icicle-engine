import "./engine-hooks.ts";
import { parentPort, Worker } from "node:worker_threads";

// The parent of every Node Host's Task Pool Workers in the process. Only a Worker's parent hears
// its thread end, and the App Thread is blocked while it waits for its Workers, so this thread,
// which never blocks, writes the death of a Worker killed before its exit handlers could.
// JavaScript, not TypeScript: Node's type stripping would about double the time this thread takes
// to start, which an App's start may wait for. It takes the `ParentRequest`s of `node-host.ts`.
const app = parentPort;
if (!app) throw new Error("The Task Pool Workers' parent must run in a worker thread.");
/** Workers the App Thread has not terminated, by number. */
const workers = new Map();
app.on("message", (m) => {
  if (m.type === "terminate") {
    void workers.get(m.n)?.terminate();
    workers.delete(m.n);
    return;
  }
  const worker = new Worker(new URL("./task-worker.ts", import.meta.url), {
    workerData: m.port,
    transferList: [m.port],
    ...(m.resourceLimits && { resourceLimits: m.resourceLimits }),
  });
  workers.set(m.n, worker);
  let error;
  worker.on("error", (e) => {
    error = e.message;
    app.postMessage({ n: m.n, message: e.message });
  });
  worker.on("exit", (code) => {
    // Loaded only now: loading it first would delay every Task Pool's start.
    void import("@icicle-engine/core").then(({ taskWorkerDied }) =>
      taskWorkerDied(m.lifeline, error ?? `its thread exited with code ${code}`),
    );
  });
});
