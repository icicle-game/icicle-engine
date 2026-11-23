import { mkdir } from "node:fs/promises";
import { availableParallelism } from "node:os";
import { dirname, resolve } from "node:path";
import { MessageChannel, type ResourceLimits, Worker } from "node:worker_threads";
import type { Host } from "@icicle-engine/core";
import { nodeFiles, writeWhole } from "./file-asset-source.ts";
import { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";
import { encodePng } from "./png.ts";
import type { ParentRequest } from "./task-parent.ts";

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
    /** Bounds each Task Pool Worker's JS engine; one that reaches them dies, failing the Step that waits for it. */
    readonly taskWorkerLimits?: ResourceLimits;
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
  /** The thread that starts this Host's Task Pool Workers, while any is running. */
  let parent: Worker | undefined;
  /** How to fail each running Worker, by its number. */
  const failures = new Map<number, (message: string) => void>();
  const startParent = () => {
    const started = new Worker(new URL("./task-parent.ts", import.meta.url));
    // The Workers' ports keep the process alive while they start.
    started.unref();
    started.on("message", ({ n, message }) => failures.get(n)?.(message));
    started.on("error", (e) => {
      for (const fail of failures.values()) fail(e.message);
    });
    return started;
  };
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
      spawnTaskWorker(lifeline) {
        const n = ++spawned;
        const name = `Task Pool Worker ${n}`;
        const listeners: ((message: unknown) => void)[] = [];
        const deliver = (m: unknown) => {
          for (const l of listeners) l(m);
        };
        failures.set(n, (message) => deliver({ type: "error", message }));
        parent ??= startParent();
        const mine = parent;
        const { port1: port, port2 } = new MessageChannel();
        // Alive until it reports in; after that an App that is never disposed must not keep the process alive.
        port.once("message", () => port.unref());
        port.on("message", (m) => {
          if (m.type === "uncaught") options.onUncaught?.(`${name}: ${m.message}`);
          deliver(m);
        });
        const spawn: ParentRequest = {
          type: "spawn",
          n,
          port: port2,
          lifeline,
          ...(options.taskWorkerLimits && { resourceLimits: options.taskWorkerLimits }),
        };
        mine.postMessage(spawn, [port2]);
        return {
          postMessage: (message) => port.postMessage(message),
          onMessage: (listener) => listeners.push(listener),
          terminate() {
            port.unref();
            failures.delete(n);
            const terminate: ParentRequest = { type: "terminate", n };
            mine.postMessage(terminate);
            // It ends once its last Worker has; a later Worker gets a new one.
            if (failures.size === 0 && parent === mine) parent = undefined;
          },
        };
      },
    }),
  };
}
