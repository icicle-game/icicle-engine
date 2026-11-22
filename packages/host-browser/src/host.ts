import type { Host } from "@icicle-engine/core";

/** What the browser scope the App Thread runs in can do; shared memory needs cross-origin isolation. */
export function browserHost(scope: {
  readonly crossOriginIsolated: boolean;
  readonly navigator: { readonly hardwareConcurrency: number };
  readonly Worker?: unknown;
}): Host {
  const isolated = scope.crossOriginIsolated;
  return {
    sharedMemory: isolated,
    threads: typeof scope.Worker === "function",
    // Atomics.wait needs a SharedArrayBuffer.
    canBlock: isolated,
    coreBudget: scope.navigator.hardwareConcurrency,
  };
}
