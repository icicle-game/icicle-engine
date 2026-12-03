import type {
  Host,
  HostAudio,
  HostFiles,
  HostInput,
  HostStorage,
  Optional,
  PresentationTarget,
  TaskWorker,
  TaskWorkerLifeline,
} from "@icicle-engine/core";
import { located } from "./errors.ts";

/**
 * What the browser scope the App Thread runs in can do; shared memory needs cross-origin isolation.
 * With `presentationTargets`, the App presents each Window to its entry, which the caller may add
 * and delete while the App runs. `onUncaught` hears each error a Task Pool Worker does not catch,
 * prefixed with the Worker's name, `Task Pool Worker <n>`.
 */
export function browserHost(
  scope: {
    readonly crossOriginIsolated: boolean;
    readonly navigator: { readonly hardwareConcurrency: number; readonly gpu?: GPU };
    readonly Worker?: unknown;
    readonly performance?: Pick<Performance, "now" | "timeOrigin">;
  },
  presentationTargets?: ReadonlyMap<string, PresentationTarget>,
  files?: HostFiles,
  onUncaught?: (message: string) => void,
  input?: HostInput,
  audio?: HostAudio,
  storage?: HostStorage,
): Host {
  const isolated = scope.crossOriginIsolated;
  const { gpu } = scope.navigator;
  const threads = typeof scope.Worker === "function";
  let spawned = 0;
  /** Hears each Task Pool Worker's thread end; it ends with the App Worker. */
  let watch: Optional<Worker>;
  /** A Task Pool Worker nested in the App Worker; it needs no animation frames. */
  const spawnTaskWorker = (lifeline: TaskWorkerLifeline): TaskWorker => {
    // Started now, it loads while the Task Pool Workers rebuild the App.
    watch ??= new Worker(new URL("./task-watch.ts", import.meta.url), { type: "module" });
    const watching = watch;
    // The Web Lock it holds while its thread lives.
    const lock = `icicle.task-worker.${crypto.randomUUID()}`;
    const worker = new Worker(new URL("./task-worker.ts", import.meta.url), {
      type: "module",
      name: lock,
    });
    const name = `Task Pool Worker ${++spawned}`;
    worker.addEventListener("error", (e) => {
      e.preventDefault();
      onUncaught?.(`${name}: ${located(e, "an error")}`);
    });
    // It holds its lock before it says anything, and the App hears it only once the watch waits
    // for that lock: a Worker started while the App Thread blocks would not start until it stops.
    let watched: Optional<Promise<void>>;
    const listeners: ((message: unknown) => void)[] = [];
    worker.addEventListener("message", ({ data }) => {
      if (data.type === "uncaught") onUncaught?.(`${name}: ${data.message}`);
      watched ??= new Promise((resolve) => {
        const { port1, port2 } = new MessageChannel();
        port1.onmessage = () => {
          resolve();
          // An open port keeps all that its listener can reach, such as the World's memory.
          port1.close();
        };
        watching.postMessage({ lock, lifeline, port: port2 }, [port2]);
      });
      void watched.then(() => {
        for (const l of listeners) l(data);
      });
    });
    return {
      postMessage: (message) => worker.postMessage(message),
      onMessage(listener) {
        listeners.push(listener);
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
    // Cap browser Worker count so rebuilding an App on 32+ thread CPUs stays inside Chromium's Wasm memory cage.
    coreBudget: Math.min(scope.navigator.hardwareConcurrency, 10),
    ...(scope.performance && {
      now: scope.performance.now.bind(scope.performance),
      timeOrigin: scope.performance.timeOrigin,
    }),
    ...(gpu && { gpu }),
    ...(presentationTargets && { presentationTargets }),
    ...(input && { input }),
    ...(audio && { audio }),
    ...(storage && { storage }),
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
