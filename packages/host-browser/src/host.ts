import type { Host, HostFiles, TaskWorker } from "@icicle-engine/core";

/**
 * What the browser scope the App Thread runs in can do; shared memory needs cross-origin isolation.
 * With a canvas, the App presents to its webgpu context.
 */
export function browserHost(
  scope: {
    readonly crossOriginIsolated: boolean;
    readonly navigator: { readonly hardwareConcurrency: number; readonly gpu?: GPU };
    readonly Worker?: unknown;
  },
  canvas?: { getContext(contextId: "webgpu"): GPUCanvasContext | null },
  files?: HostFiles,
): Host {
  const isolated = scope.crossOriginIsolated;
  const { gpu } = scope.navigator;
  const presentationTarget = canvas?.getContext("webgpu");
  const threads = typeof scope.Worker === "function";
  return {
    sharedMemory: isolated,
    threads,
    // Atomics.wait needs a SharedArrayBuffer.
    canBlock: isolated,
    coreBudget: scope.navigator.hardwareConcurrency,
    ...(gpu && { gpu }),
    ...(presentationTarget && { presentationTarget }),
    ...(threads && { spawnTaskWorker }),
    ...(files && { files }),
  };
}

/** A Task Pool Worker nested in the App Worker; it needs no animation frames. */
function spawnTaskWorker(): TaskWorker {
  const worker = new Worker(new URL("./task-worker.ts", import.meta.url), { type: "module" });
  return {
    postMessage: (message) => worker.postMessage(message),
    onMessage(listener) {
      worker.addEventListener("message", ({ data }) => listener(data));
      worker.addEventListener("error", (e) =>
        listener({ type: "error", message: e.message || "its module failed to load" }),
      );
    },
    terminate: () => worker.terminate(),
  };
}
