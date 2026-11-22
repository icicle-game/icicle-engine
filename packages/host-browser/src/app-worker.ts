/** The App Worker: the App Thread of one mounted App. */
import {
  type AppMode,
  createApp,
  InspectionPlugin,
  type Plugin,
  serveInspection,
} from "@icicle-engine/core";
import { realTimeDriver } from "./driver.ts";
import { browserHost } from "./host.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as MessagePort;

interface Start {
  readonly game: string;
  readonly inspect: boolean;
  readonly mode: AppMode;
  readonly canvas?: OffscreenCanvas;
}

scope.onmessage = async ({ data }: MessageEvent<Start>) => {
  try {
    const game = ((await import(/* @vite-ignore */ data.game)) as { default: Plugin }).default;
    const driver = realTimeDriver(requestAnimationFrame);
    const plugins = data.inspect ? [InspectionPlugin, driver.plugin, game] : [driver.plugin, game];
    const app = createApp({
      plugins,
      host: browserHost(globalThis, data.canvas),
      mode: data.mode,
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
    driver.drive(app);
  } catch (e) {
    scope.postMessage({ error: e instanceof Error ? e.message : String(e) });
  }
};
