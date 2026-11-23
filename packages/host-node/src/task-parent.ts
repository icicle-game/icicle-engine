import { type MessagePort, parentPort, type ResourceLimits, Worker } from "node:worker_threads";
import type { TaskWorkerLifeline } from "@icicle-engine/core";

/** What the App Thread asks of this thread. */
export type ParentRequest =
  | {
      readonly type: "spawn";
      readonly n: number;
      /** The Worker's end of its channel to the App Thread. */
      readonly port: MessagePort;
      readonly lifeline: TaskWorkerLifeline;
      readonly resourceLimits?: ResourceLimits;
    }
  | { readonly type: "terminate"; readonly n: number };

// The parent of a Node Host's Task Pool Workers. Only a Worker's parent hears its thread end, and
// the App Thread is blocked while it waits for its Workers, so this thread, which never blocks,
// writes the death of a Worker killed before its exit handlers could.
const app = parentPort;
if (!app) throw new Error("The Task Pool Workers' parent must run in a worker thread.");
/** Workers the App Thread has not terminated. */
const workers = new Map<number, Worker>();
/** Workers whose threads have not ended. */
let running = 0;
// The App Thread starts a new parent for later Workers.
const endIfDone = () => workers.size === 0 && running === 0 && app.close();
app.on("message", (m: ParentRequest) => {
  if (m.type === "terminate") {
    void workers.get(m.n)?.terminate();
    workers.delete(m.n);
    endIfDone();
    return;
  }
  const worker = new Worker(new URL("./task-worker.ts", import.meta.url), {
    workerData: m.port,
    transferList: [m.port],
    ...(m.resourceLimits && { resourceLimits: m.resourceLimits }),
  });
  workers.set(m.n, worker);
  running++;
  let error: string | undefined;
  worker.on("error", (e) => {
    error = e.message;
    app.postMessage({ n: m.n, message: e.message });
  });
  worker.on("exit", (code) => {
    running--;
    // Loaded only now: loading it first would delay every Task Pool's start.
    void import("@icicle-engine/core").then(({ taskWorkerDied }) => {
      taskWorkerDied(m.lifeline, error ?? `its thread exited with code ${code}`);
      endIfDone();
    });
  });
});
