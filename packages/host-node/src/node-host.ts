import { mkdir } from "node:fs/promises";
import { availableParallelism } from "node:os";
import { dirname, resolve } from "node:path";
import { Worker } from "node:worker_threads";
import type { Host } from "@icicle-engine/core";
import { nodeFiles, writeWhole } from "./file-asset-source.ts";
import { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";
import { encodePng } from "./png.ts";

/**
 * The GPU adapter, capabilities to report other than Node's own, to run the App as a more
 * limited Host would, and `root`, the directory of Host IO: the Project's; the working directory
 * by default.
 */
export type NodeHostOptions = Partial<NodeGpuOptions> &
  Partial<Pick<Host, "sharedMemory" | "threads" | "canBlock" | "coreBudget">> & {
    readonly root?: string;
    /** Hears each error a Task Pool Worker does not catch, prefixed with its name, `Task Pool Worker <n>`. */
    readonly onUncaught?: (message: string) => void;
  };

/**
 * What the Node Host can do: shared memory, blocking, and Task Pool Workers on `worker_threads`.
 * Dawn loads only when a Plugin first reads `gpu`.
 */
export function nodeHost(options: NodeHostOptions = {}): Host {
  const { adapter = "software", unsafeApis = false } = options;
  const threads = options.threads ?? true;
  const root = resolve(options.root ?? ".");
  let spawned = 0;
  return {
    name: "node",
    sharedMemory: options.sharedMemory ?? true,
    threads,
    canBlock: options.canBlock ?? true,
    coreBudget: options.coreBudget ?? availableParallelism(),
    // A method of the global, so it must stay bound to it.
    now: () => performance.now(),
    files: nodeFiles(root),
    // Node is local and trusted, so an image may go anywhere, like a Headless run's `out`.
    async writeImage(path, image) {
      const target = resolve(root, path);
      await mkdir(dirname(target), { recursive: true });
      // Another run may read it back right now, e.g. to compare it with its Golden Image.
      await writeWhole(target, encodePng(image));
    },
    get gpu() {
      return createNodeGpu({ adapter, unsafeApis });
    },
    ...(threads && {
      spawnTaskWorker() {
        const worker = new Worker(new URL("./task-worker.ts", import.meta.url));
        const name = `Task Pool Worker ${++spawned}`;
        // Alive until it reports in; after that an App that is never disposed must not keep the process alive.
        worker.once("message", () => worker.unref());
        const listeners: ((message: unknown) => void)[] = [];
        worker.on("message", (m) => {
          if (m.type === "uncaught") options.onUncaught?.(`${name}: ${m.message}`);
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
