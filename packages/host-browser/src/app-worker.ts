/** The App Worker: the App Thread of one mounted App. */
import {
  type AppMode,
  addressedInspectionPlugin,
  createApp,
  importPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { addressedDriver, drive } from "./driver.ts";
import { browserHost } from "./host.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as MessagePort;

interface Start {
  /** An absolute URL, so Task Pool Workers import the same module. */
  readonly game: string;
  readonly inspect: boolean;
  readonly mode: AppMode;
  readonly canvas?: OffscreenCanvas;
  readonly workers?: number;
  readonly paused?: boolean;
}

scope.onmessage = async ({ data }: MessageEvent<Start>) => {
  try {
    // Every root by address, so the Parallel Executor's Task Pool Workers can rebuild the App.
    const game = await importPlugin({ module: data.game });
    const app = createApp({
      plugins: [...(data.inspect ? [addressedInspectionPlugin] : []), addressedDriver, game],
      host: browserHost(globalThis, data.canvas),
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
    drive(app, requestAnimationFrame, { paused: data.paused ?? false });
  } catch (e) {
    scope.postMessage({ error: e instanceof Error ? e.message : String(e) });
  }
};
