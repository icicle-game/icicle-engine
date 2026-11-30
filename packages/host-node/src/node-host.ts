import { availableParallelism } from "node:os";
import { resolve } from "node:path";
import { MessageChannel, type MessagePort, type ResourceLimits, Worker } from "node:worker_threads";
import type { Host, Optional, TaskWorkerLifeline } from "@icicle-engine/core";
import { writeWhole } from "@icicle-engine/node-io";
import { nodeFiles } from "./file-asset-source.ts";
import { createNodeGpu, type NodeGpuOptions } from "./node-gpu.ts";
import { encodePng } from "./png.ts";

/**
 * The GPU adapter, capabilities to report other than Node's own, to run the App as a more
 * limited Host would, and `root`, the directory of Host IO: the Project's; the working directory
 * by default. An App Host also lends its Shared Device and Window Textures.
 */
export type NodeHostOptions = Partial<NodeGpuOptions> &
  Partial<Pick<Host, "sharedMemory" | "threads" | "canBlock" | "coreBudget">> &
  SharedHostFields & {
    readonly root?: string;
    /** Hears each error a Task Pool Worker does not catch, prefixed with its name, `Task Pool Worker <n>`. */
    readonly onUncaught?: (message: string) => void;
    /** Bounds each Task Pool Worker's JS engine; one that reaches them dies, failing the Step that waits for it. */
    readonly taskWorkerLimits?: ResourceLimits;
  };

/** The Host fields an App Host gives each App in its App table. */
export type SharedHostFields = Partial<
  Pick<
    Host,
    | "name"
    | "gpuDevice"
    | "windowTextures"
    | "presentationTargets"
    | "input"
    | "upscaler"
    | "fontFallback"
    | "assignIds"
  >
>;

/** What the App Thread asks of the Task Pool Workers' parent, `task-parent.js`. */
type ParentRequest =
  | {
      readonly type: "spawn";
      readonly n: number;
      /** The Worker's end of its channel to the App Thread. */
      readonly port: MessagePort;
      readonly lifeline: TaskWorkerLifeline;
      readonly resourceLimits?: ResourceLimits;
    }
  | { readonly type: "terminate"; readonly n: number };

/** The thread that starts every Node Host's Task Pool Workers; a new one replaces it if it ends. */
let parent: Optional<Worker>;
/** How to fail each running Task Pool Worker, by its number across all Node Hosts. */
const engineHooks = new URL("./engine-hooks.ts", import.meta.url).href;
const failures = new Map<number, (message: string) => void>();
let parented = 0;
const startParent = () => {
  // Task Pool Workers import the Game's modules too, so they resolve @icicle-engine/* the same way;
  // the Workers task-parent starts inherit its execArgv.
  const started = new Worker(new URL("./task-parent.js", import.meta.url), {
    execArgv: [...process.execArgv, "--import", engineHooks],
  });
  started.on("message", ({ n, message }) => failures.get(n)?.(message));
  started.on("error", (e) => {
    for (const fail of failures.values()) fail(e.message);
  });
  started.on("exit", () => {
    if (parent === started) parent = undefined;
  });
  // It idles between Apps, so it must not keep the process alive; after the listeners, which
  // would keep it alive again. The Workers' ports keep the process alive while they start.
  started.unref();
  return started;
};
// Started with the module, so that an App's start does not wait for this thread to start too.
try {
  parent = startParent();
} catch {
  // Workers may be forbidden, e.g. by Node's permission model; only a Task Pool needs them.
}

/**
 * What the Node Host can do: shared memory, blocking, and Task Pool Workers on `worker_threads`.
 * Dawn loads only when a Plugin first reads `gpu`.
 */
export function nodeHost(options: NodeHostOptions = {}): Host {
  const { adapter = "software", unsafeApis = false } = options;
  const { name = "node", gpuDevice, windowTextures, presentationTargets } = options;
  const { input, upscaler, fontFallback, assignIds = false } = options;
  const threads = options.threads ?? true;
  const root = resolve(options.root ?? ".");
  let spawned = 0;
  return {
    name,
    ...(gpuDevice && { gpuDevice }),
    ...(windowTextures && { windowTextures }),
    ...(presentationTargets && { presentationTargets }),
    ...(input && { input }),
    ...(upscaler && { upscaler }),
    ...(fontFallback && { fontFallback }),
    assignIds,
    sharedMemory: options.sharedMemory ?? true,
    threads,
    canBlock: options.canBlock ?? true,
    coreBudget: options.coreBudget ?? availableParallelism(),
    // A method of the global, so it must stay bound to it.
    now: () => performance.now(),
    timeOrigin: performance.timeOrigin,
    files: nodeFiles(root),
    // Node is local and trusted, so an image may go anywhere, like a Headless run's `out`.
    async writeImage(path, image) {
      const target = resolve(root, path);
      // Another run may read it back right now, e.g. to compare it with its Golden Image.
      await writeWhole(target, encodePng(image));
    },
    get gpu() {
      return createNodeGpu({ adapter, unsafeApis });
    },
    // The API Dawn picks first on each platform, the software adapter's too.
    gpuBackend: ({ linux: "vulkan", darwin: "metal", win32: "d3d12" } as Record<string, string>)[
      process.platform
    ],
    ...(threads && {
      spawnTaskWorker(lifeline) {
        const n = ++spawned;
        const id = ++parented;
        const name = `Task Pool Worker ${n}`;
        const listeners: ((message: unknown) => void)[] = [];
        const deliver = (m: unknown) => {
          for (const l of listeners) l(m);
        };
        failures.set(id, (message) => deliver({ type: "error", message }));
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
          n: id,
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
            failures.delete(id);
            const terminate: ParentRequest = { type: "terminate", n: id };
            mine.postMessage(terminate);
          },
        };
      },
    }),
  };
}
