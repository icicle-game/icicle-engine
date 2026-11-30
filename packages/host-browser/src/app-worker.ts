/** The App Worker: the App Thread of one mounted App. */
import {
  type App,
  type AppOptions,
  addressedDriver,
  addressedInspectionPlugin,
  createApp,
  drive,
  type HostInput,
  type HostInputEvent,
  importExecutor,
  importPlugin,
  type Optional,
  type PresentationTarget,
  serveInspection,
} from "@icicle-engine/core";
import { describe, located } from "./errors.ts";
import { bakedAssets, projectAssets, type WorkerMessageScope, workerFiles } from "./files.ts";
import { browserHost } from "./host.ts";
import type { PageToWorker, StartMessage, WorkerToPage } from "./worker-protocol.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as WorkerMessageScope;

interface MutablePresentationTarget extends PresentationTarget {
  scaleFactor?: Optional<number>;
}

function wrapTarget(context: GPUCanvasContext, scaleFactor?: number): MutablePresentationTarget {
  const wrapped: MutablePresentationTarget = {
    canvas: context.canvas,
    configure: (config) => context.configure(config),
    unconfigure: () => context.unconfigure(),
    getCurrentTexture: () => context.getCurrentTexture(),
    ...(scaleFactor !== undefined ? { scaleFactor } : {}),
  };
  return wrapped;
}

/** Set once the App has started; until then an error nothing catches fails the start. */
let started: Optional<App>;
let targets: Optional<Map<string, MutablePresentationTarget>>;
const windowScales = new Map<string, number>();
const pendingInput: HostInputEvent[] = [];
const workerInput: HostInput = {
  drain() {
    if (pendingInput.length === 0) return [];
    return pendingInput.splice(0, pendingInput.length);
  },
  setImeState(window, state) {
    post({ kind: "ime-state", window, state });
  },
  setCursor(window, cursor) {
    post({ kind: "cursor", window, cursor });
  },
  setPointerLock(window, locked) {
    post({ kind: "pointer-lock", window, locked });
  },
};
let inspect = false;
let startRequested = false;

function post(message: WorkerToPage): void {
  scope.postMessage(message);
}

/**
 * Writes an error nothing caught to the App's log and tells the page, instead of only the console;
 * false before the App has started.
 */
function uncaught(message: string): boolean {
  if (!started) return false;
  console.error(message);
  started.log.write("error", "host", message);
  post({ kind: "status", lastError: message });
  return true;
}
addEventListener("error", (e) => {
  if (uncaught(located(e, "an error"))) e.preventDefault();
});
addEventListener("unhandledrejection", (e) => {
  if (uncaught(`Unhandled rejection: ${describe(e.reason)}`)) e.preventDefault();
});

async function handleStart(data: StartMessage): Promise<void> {
  if (startRequested) return;
  startRequested = true;
  try {
    // Every root by address, so the Parallel Executor's Task Pool Workers can rebuild the App.
    const game = await importPlugin({ module: data.game });
    const { root, assets } = data;
    let executor: AppOptions["executor"];
    try {
      executor =
        typeof data.executor === "object" ? await importExecutor(data.executor) : data.executor;
    } catch (e) {
      // The address is at fault, not the Game: the page reports this message as it is.
      post({ kind: "start-failed", error: (e as Error).message, badExecutor: true });
      return;
    }
    const appTargets = new Map<string, MutablePresentationTarget>();
    const context = data.canvas?.getContext("webgpu");
    if (context) appTargets.set("main", wrapTarget(context, windowScales.get("main")));
    const app = createApp({
      plugins: [
        ...(data.inspect ? [addressedInspectionPlugin] : []),
        addressedDriver,
        ...(assets === undefined
          ? []
          : [data.baked ? bakedAssets(root) : projectAssets(root, assets)]),
        game,
      ],
      host: browserHost(globalThis, appTargets, workerFiles(root, scope), uncaught, workerInput),
      mode: data.mode,
      ...(data.workers && { workers: data.workers }),
      ...(executor && { executor }),
    });
    for (const warning of await blockedByPolicy()) {
      console.warn(warning);
      app.log.write("warn", "host", warning);
    }
    await app.start();
    targets = appTargets;
    inspect = data.inspect;
    started = app;
    post({
      kind: "started",
      executor: app.registryReport().executor.kind,
      instance: app.instance,
    });
    // From now on the page hears of every pause and resume, and why a failed Step paused the App.
    drive(app, requestAnimationFrame, {
      paused: data.paused ?? false,
      onPausedChange: (paused, lastError) =>
        post(
          lastError === undefined
            ? { kind: "status", paused }
            : { kind: "status", paused, lastError },
        ),
    });
  } catch (e) {
    post({ kind: "start-failed", error: describe(e) });
  }
}

scope.addEventListener("message", (event: MessageEvent<PageToWorker>) => {
  const data = event.data;
  if (!data || typeof data !== "object") return;
  switch (data.kind) {
    case "start":
      void handleStart(data);
      break;
    case "add-window": {
      const port = event.ports[0];
      if (!port || !targets) return;
      const ctx = data.canvas.getContext("webgpu") as GPUCanvasContext;
      targets.set(data.window, wrapTarget(ctx, windowScales.get(data.window)));
      port.postMessage({});
      break;
    }
    case "remove-window": {
      const port = event.ports[0];
      if (!port || !targets) return;
      targets.delete(data.window);
      windowScales.delete(data.window);
      port.postMessage({});
      break;
    }
    case "input-events":
      if (data.events.length > 0) pendingInput.push(...data.events);
      break;
    case "window-scale": {
      windowScales.set(data.window, data.scaleFactor);
      const target = targets?.get(data.window);
      if (target) target.scaleFactor = data.scaleFactor;
      break;
    }
    case "open-port": {
      const port = event.ports[0];
      if (!port || !started || !inspect) return;
      const notify = data.push
        ? (notification: string) => port.postMessage({ notification })
        : undefined;
      const send = serveInspection(started, { readOnly: data.readOnly, notify });
      port.addEventListener(
        "message",
        async ({ data: request }: MessageEvent<{ seq: number; message: string }>) =>
          port.postMessage({ seq: request.seq, response: await send(request.message) }),
      );
      port.start();
      break;
    }
    case "file-reply":
    case "files-changed":
      break;
  }
});

/** What the page's Content Security Policy forbids that engine threads rely on, as warnings. */
async function blockedByPolicy(): Promise<string[]> {
  const warnings: string[] = [];
  // In a variable, so no bundler resolves it.
  const empty = "data:text/javascript,";
  try {
    await import(/* @vite-ignore */ empty);
  } catch {
    warnings.push(
      "The Content Security Policy's script-src lacks data:, so Jolt's worker threads cannot load their code and physics runs on the App Thread alone.",
    );
  }
  try {
    await WebAssembly.compile(new Uint8Array([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0]));
  } catch {
    warnings.push(
      "The Content Security Policy's script-src lacks 'wasm-unsafe-eval', so no Wasm module, Jolt's among them, can compile.",
    );
  }
  return warnings;
}
