/** The App Worker: the App Thread of one mounted App. */
import {
  type App,
  type AppMode,
  type AppOptions,
  addressedDriver,
  addressedInspectionPlugin,
  createApp,
  drive,
  type ExecutorAddress,
  importExecutor,
  importPlugin,
  type Optional,
  serveInspection,
} from "@icicle-engine/core";
import { describe, located } from "./errors.ts";
import { bakedAssets, projectAssets, workerFiles } from "./files.ts";
import { browserHost } from "./host.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as MessagePort;

/** Set once the App has started; until then an error nothing catches fails the start. */
let started: Optional<App>;

/**
 * Writes an error nothing caught to the App's log and tells the page, instead of only the console;
 * false before the App has started.
 */
function uncaught(message: string): boolean {
  if (!started) return false;
  console.error(message);
  started.log.write("error", "host", message);
  scope.postMessage({ lastError: message });
  return true;
}
addEventListener("error", (e) => {
  if (uncaught(located(e, "an error"))) e.preventDefault();
});
addEventListener("unhandledrejection", (e) => {
  if (uncaught(`Unhandled rejection: ${describe(e.reason)}`)) e.preventDefault();
});

interface Start {
  /** An absolute URL, so Task Pool Workers import the same module. */
  readonly game: string;
  readonly inspect: boolean;
  readonly mode: AppMode;
  /** The URL of the Project root, which Host IO paths are relative to. */
  readonly root: string;
  /** The Project's asset root, served as the Asset Source `icicle.project`. */
  readonly assets?: string;
  /** Whether the Project was baked: its `baked/` is served instead of the asset root. */
  readonly baked?: boolean;
  readonly canvas?: OffscreenCanvas;
  readonly workers?: number;
  readonly paused?: boolean;
  /** An address's module is an absolute URL. */
  readonly executor?: "auto" | "single" | "parallel" | ExecutorAddress;
}

type Later =
  | { readonly readOnly: boolean; readonly push: boolean }
  | { readonly addWindow: string; readonly canvas: OffscreenCanvas }
  | { readonly removeWindow: string };

scope.onmessage = async ({ data }: MessageEvent<Start>) => {
  if (!("game" in data)) return;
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
      scope.postMessage({ badExecutor: (e as Error).message });
      return;
    }
    const targets = new Map<string, GPUCanvasContext>();
    const context = data.canvas?.getContext("webgpu");
    if (context) targets.set("main", context);
    const app = createApp({
      plugins: [
        ...(data.inspect ? [addressedInspectionPlugin] : []),
        addressedDriver,
        ...(assets === undefined
          ? []
          : [data.baked ? bakedAssets(root) : projectAssets(root, assets)]),
        game,
      ],
      host: browserHost(globalThis, targets, workerFiles(root), uncaught),
      mode: data.mode,
      ...(data.workers && { workers: data.workers }),
      ...(executor && { executor }),
    });
    for (const warning of await blockedByPolicy()) {
      console.warn(warning);
      app.log.write("warn", "host", warning);
    }
    await app.start();
    // Every later message hands over a port: a client's, whose client may want notifications, or
    // one to answer once the App has taken or dropped a Window's canvas.
    const inspect = data.inspect;
    scope.onmessage = ({ data, ports: [port] }: MessageEvent<Later>) => {
      if (!port) return;
      if ("addWindow" in data) {
        targets.set(data.addWindow, data.canvas.getContext("webgpu") as GPUCanvasContext);
        return port.postMessage({});
      }
      if ("removeWindow" in data) {
        targets.delete(data.removeWindow);
        return port.postMessage({});
      }
      if (!inspect) return;
      const notify = data.push
        ? (notification: string) => port.postMessage({ notification })
        : undefined;
      const send = serveInspection(app, { readOnly: data.readOnly, notify });
      port.onmessage = async ({ data }: MessageEvent<{ seq: number; message: string }>) =>
        port.postMessage({ seq: data.seq, response: await send(data.message) });
    };
    started = app;
    scope.postMessage({
      ok: true,
      executor: app.registryReport().executor.kind,
      instance: app.instance,
    });
    // From now on the page hears of every pause and resume, and why a failed Step paused the App.
    drive(app, requestAnimationFrame, {
      paused: data.paused ?? false,
      onPausedChange: (paused, lastError) =>
        scope.postMessage(lastError === undefined ? { paused } : { paused, lastError }),
    });
  } catch (e) {
    scope.postMessage({ error: describe(e) });
  }
};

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
