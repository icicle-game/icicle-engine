import { availableParallelism } from "node:os";
import { resolve } from "node:path";
import { Worker } from "node:worker_threads";
import type { Host } from "@icicle-engine/core";
import { nodeFiles } from "./file-asset-source.ts";
import { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";

/**
 * The GPU adapter, capabilities to report other than Node's own, to run the App as a more
 * limited Host would, and `root`, the directory of Host IO: the Project's; the working directory
 * by default.
 */
export type NodeHostOptions = Partial<NodeGpuOptions> &
  Partial<Pick<Host, "sharedMemory" | "threads" | "canBlock" | "coreBudget">> & {
    readonly root?: string;
  };

/**
 * What the Node Host can do: shared memory, blocking, and Task Pool Workers on `worker_threads`.
 * Dawn loads only when a Plugin first reads `gpu`.
 */
export function nodeHost(options: NodeHostOptions = {}): Host {
  const { adapter = "software" } = options;
  const threads = options.threads ?? true;
  let gpu: GPU | undefined;
  return {
    sharedMemory: options.sharedMemory ?? true,
    threads,
    canBlock: options.canBlock ?? true,
    coreBudget: options.coreBudget ?? availableParallelism(),
    // A method of the global, so it must stay bound to it.
    now: () => performance.now(),
    files: nodeFiles(resolve(options.root ?? ".")),
    get gpu() {
      gpu ??= createNodeGpu({ adapter });
      return gpu;
    },
    ...(threads && {
      spawnTaskWorker() {
        const worker = new Worker(new URL("./task-worker.ts", import.meta.url));
        // Alive until it reports in; after that an App that is never disposed must not keep the process alive.
        worker.once("message", () => worker.unref());
        const listeners: ((message: unknown) => void)[] = [];
        worker.on("message", (m) => {
          for (const l of listeners) l(m);
        });
        worker.on("error", (e) => {
          for (const l of listeners) l({ type: "error", message: e.message });
        });
        return {
          postMessage: (message) => worker.postMessage(message),
          onMessage: (listener) => listeners.push(listener),
          terminate: () => void worker.terminate(),
        };
      },
    }),
  };
}
