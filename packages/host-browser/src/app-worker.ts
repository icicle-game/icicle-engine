/** The App Worker: the App Thread of one mounted App. */
import {
  type AppMode,
  addressedDriver,
  addressedInspectionPlugin,
  createApp,
  drive,
  importPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { projectAssets, workerFiles } from "./files.ts";
import { browserHost } from "./host.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as MessagePort;

interface Start {
  /** An absolute URL, so Task Pool Workers import the same module. */
  readonly game: string;
  readonly inspect: boolean;
  readonly mode: AppMode;
  /** The URL of the Project root, which Host IO paths are relative to. */
  readonly root: string;
  /** The Project's asset root, served as the Asset Source `icicle.project`. */
  readonly assets?: string;
  readonly canvas?: OffscreenCanvas;
  readonly workers?: number;
  readonly paused?: boolean;
}

scope.onmessage = async ({ data }: MessageEvent<Start>) => {
  if (!("game" in data)) return;
  try {
    // Every root by address, so the Parallel Executor's Task Pool Workers can rebuild the App.
    const game = await importPlugin({ module: data.game });
    const { root, assets } = data;
    const app = createApp({
      plugins: [
        ...(data.inspect ? [addressedInspectionPlugin] : []),
        addressedDriver,
        ...(assets === undefined ? [] : [projectAssets(root, assets)]),
        game,
      ],
      host: browserHost(globalThis, data.canvas, workerFiles(root)),
      mode: data.mode,
      ...(data.workers && { workers: data.workers }),
    });
    await app.start();
    // Every later message hands over one client port, whose client may want notifications.
    const inspect = data.inspect;
    scope.onmessage = ({
      data,
      ports: [port],
    }: MessageEvent<{ readOnly: boolean; push: boolean }>) => {
      if (!(inspect && port)) return;
      const notify = data.push
        ? (notification: string) => port.postMessage({ notification })
        : undefined;
      const send = serveInspection(app, { readOnly: data.readOnly, notify });
      port.onmessage = async ({ data }: MessageEvent<{ seq: number; message: string }>) =>
        port.postMessage({ seq: data.seq, response: await send(data.message) });
    };
    scope.postMessage({ ok: true });
    // From now on the page hears of every pause and resume.
    drive(app, requestAnimationFrame, {
      paused: data.paused ?? false,
      onPausedChange: (paused) => scope.postMessage({ paused }),
    });
  } catch (e) {
    scope.postMessage({ error: describe(e) });
  }
};

/** The error's message, and the file, line and column it was thrown at when its stack tells. */
function describe(e: unknown): string {
  if (!(e instanceof Error)) return String(e);
  const at = /(?:https?|blob|file):\/\/\S+?:\d+:\d+/.exec(e.stack ?? "")?.[0];
  return at === undefined || e.message.includes(at) ? e.message : `${e.message} (at ${at})`;
}
