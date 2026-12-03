/** The App Worker: the App Thread of one mounted App. */
import {
  type App,
  type AppOptions,
  addressedDriver,
  addressedInspectionPlugin,
  authoredEndings,
  createApp,
  drive,
  importExecutor,
  importPlugin,
  type Optional,
  type PresentationTarget,
  serveInspection,
} from "@icicle-engine/core";
import { describe, located } from "./errors.ts";
import {
  bakedAssets,
  openAssets,
  projectAssets,
  type WorkerMessageScope,
  workerFiles,
} from "./files.ts";
import { browserHost } from "./host.ts";
import { workerStorage } from "./storage-bridge.ts";
import { workerAudio } from "./worker-audio.ts";
import { workerInput } from "./worker-input.ts";
import type {
  PageToPort,
  PageToWorker,
  PortToPage,
  StartMessage,
  WorkerToPage,
} from "./worker-protocol.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as WorkerMessageScope;

function wrapTarget(context: GPUCanvasContext, window: string): PresentationTarget {
  return {
    canvas: context.canvas,
    configure: (config) => context.configure(config),
    unconfigure: () => context.unconfigure(),
    getCurrentTexture: () => context.getCurrentTexture(),
    get scaleFactor() {
      const width = shownWidths.get(window);
      return width ? context.canvas.width / width : 1;
    },
  };
}

/** Set once the App has started; until then an error nothing catches fails the start. */
let started: Optional<App>;
let targets: Optional<Map<string, PresentationTarget>>;
/** How wide the page shows each Window, in CSS pixels. */
const shownWidths = new Map<string, number>();
const input = workerInput(scope);
const audio = workerAudio(scope);
const storage = workerStorage(scope);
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
    const { root, dirs } = data;
    let executor: AppOptions["executor"];
    try {
      executor =
        typeof data.executor === "object" ? await importExecutor(data.executor) : data.executor;
    } catch (e) {
      // The address is at fault, not the Game: the page reports this message as it is.
      post({ kind: "start-failed", error: (e as Error).message, badExecutor: true });
      return;
    }
    const appTargets = new Map<string, PresentationTarget>();
    const context = data.canvas?.getContext("webgpu");
    if (context) appTargets.set("main", wrapTarget(context, "main"));
    let writable = false;
    const app = createApp({
      plugins: [
        ...(data.inspect ? [addressedInspectionPlugin] : []),
        addressedDriver,
        ...(dirs === undefined ? [] : [(data.baked ? bakedAssets : projectAssets)(root, dirs)]),
        game,
      ],
      host: {
        ...browserHost(
          globalThis,
          appTargets,
          workerFiles(root, scope),
          uncaught,
          input,
          audio,
          storage,
        ),
        // Known once the App says which files it authors.
        get assignIds() {
          return writable && data.assignIds === true;
        },
      },
      mode: data.mode,
      ...(data.workers && { workers: data.workers }),
      ...(executor && { executor }),
    });
    for (const warning of await blockedByPolicy()) {
      console.warn(warning);
      app.log.write("warn", "host", warning);
    }
    if (dirs !== undefined) {
      const authored = authoredEndings(app.registry);
      writable = await openAssets(root, authored, data.baked === true, scope);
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
      targets.set(data.window, wrapTarget(ctx, data.window));
      port.postMessage({});
      break;
    }
    case "remove-window": {
      const port = event.ports[0];
      if (!port || !targets) return;
      targets.delete(data.window);
      shownWidths.delete(data.window);
      port.postMessage({});
      break;
    }
    case "window-shown":
      shownWidths.set(data.window, data.width);
      break;
    case "open-port": {
      const port = event.ports[0];
      if (!port) return;
      const reply = (message: PortToPage) => port.postMessage(message);
      const notify = data.push ? (notification: string) => reply({ notification }) : undefined;
      const ended = new AbortController();
      const { readOnly } = data;
      const send =
        started && inspect
          ? serveInspection(started, { readOnly, notify, signal: ended.signal })
          : undefined;
      const refused = started ? "The App was mounted without inspect." : "The App has not started.";
      port.addEventListener("message", async ({ data: request }: MessageEvent<PageToPort>) => {
        if ("end" in request) {
          ended.abort();
          port.close();
          return;
        }
        const { seq, message } = request;
        reply(send ? { seq, response: await send(message) } : { seq, refused });
      });
      port.start();
      break;
    }
    case "file-reply":
    case "files-changed":
    case "input-events":
    case "pasted":
    case "audio-state":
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
  return warnings;
}
