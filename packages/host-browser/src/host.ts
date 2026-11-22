import type { Host } from "@icicle-engine/core";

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
): Host {
  const isolated = scope.crossOriginIsolated;
  const { gpu } = scope.navigator;
  const presentationTarget = canvas?.getContext("webgpu");
  return {
    sharedMemory: isolated,
    threads: typeof scope.Worker === "function",
    // Atomics.wait needs a SharedArrayBuffer.
    canBlock: isolated,
    coreBudget: scope.navigator.hardwareConcurrency,
    ...(gpu && { gpu }),
    ...(presentationTarget && { presentationTarget }),
  };
}
