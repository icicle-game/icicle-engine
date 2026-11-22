import type { Host, HostFiles, TaskWorker } from "@icicle-engine/core";
import { located } from "./errors.ts";

/**
 * What the browser scope the App Thread runs in can do; shared memory needs cross-origin isolation.
 * With a canvas, the App presents to its webgpu context. `onUncaught` hears each error a Task Pool
 * Worker does not catch, prefixed with the Worker's name, `Task Pool Worker <n>`.
 */
export function browserHost(
  scope: {
    readonly crossOriginIsolated: boolean;
    readonly navigator: { readonly hardwareConcurrency: number; readonly gpu?: GPU };
    readonly Worker?: unknown;
  },
  canvas?: { getContext(contextId: "webgpu"): GPUCanvasContext | null },
  files?: HostFiles,
  onUncaught?: (message: string) => void,
): Host {
  const isolated = scope.crossOriginIsolated;
  const { gpu } = scope.navigator;
  const presentationTarget = canvas?.getContext("webgpu");
  const threads = typeof scope.Worker === "function";
  let spawned = 0;
  /** A Task Pool Worker nested in the App Worker; it needs no animation frames. */
  const spawnTaskWorker = (): TaskWorker => {
    const worker = new Worker(new URL("./task-worker.ts", import.meta.url), { type: "module" });
    const name = `Task Pool Worker ${++spawned}`;
    worker.addEventListener("error", (e) => {
      e.preventDefault();
      onUncaught?.(`${name}: ${located(e, "an error")}`);
    });
    worker.addEventListener("message", ({ data }) => {
      if (data.type === "uncaught") onUncaught?.(`${name}: ${data.message}`);
    });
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
  };
  return {
    name: "browser",
    sharedMemory: isolated,
    threads,
    // Atomics.wait needs a SharedArrayBuffer.
    canBlock: isolated,
    coreBudget: scope.navigator.hardwareConcurrency,
    ...(gpu && { gpu }),
    ...(presentationTarget && { presentationTarget }),
    ...(threads && { spawnTaskWorker }),
    ...(files && {
      files,
      async writeImage(path, { width, height, data }) {
        // shortcut: the 2D canvas stores premultiplied alpha, so translucent pixels may come back
        // off by one; encode the PNG directly if a browser screenshot ever needs exact alpha.
        const image = new OffscreenCanvas(width, height);
        const pixels = new ImageData(new Uint8ClampedArray(data), width, height);
        (image.getContext("2d") as OffscreenCanvasRenderingContext2D).putImageData(pixels, 0, 0);
        const png = await image.convertToBlob({ type: "image/png" });
        await files.write(path, new Uint8Array(await png.arrayBuffer()));
      },
    }),
  };
}
