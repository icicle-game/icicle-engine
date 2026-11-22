/** The App Worker: the App Thread of one mounted App. */
import { createApp, InspectionPlugin, type Plugin, serveInspection } from "@icicle-engine/core";
import { browserHost } from "./host.ts";

// A dedicated worker's global scope talks to the page like a MessagePort.
const scope = globalThis as unknown as MessagePort;

scope.onmessage = async ({ data }: MessageEvent<{ game: string; inspect: boolean }>) => {
  try {
    const game = ((await import(/* @vite-ignore */ data.game)) as { default: Plugin }).default;
    const plugins = data.inspect ? [InspectionPlugin, game] : [game];
    const app = createApp({ plugins, host: browserHost(globalThis) });
    await app.start();
    // Every later message hands over one client port.
    const serve = data.inspect ? serveInspection(app) : undefined;
    scope.onmessage = ({ ports: [port] }) => {
      if (!(serve && port)) return;
      port.onmessage = async ({ data }: MessageEvent<{ seq: number; message: string }>) =>
        port.postMessage({ seq: data.seq, response: await serve(data.message) });
    };
    scope.postMessage({ ok: true });
    // The real-time Driver: one Step per animation frame, dt from the frame timestamps.
    let last: number | undefined;
    const frame = (now: number) => {
      app.step(last === undefined ? 0 : (now - last) / 1000);
      last = now;
      requestAnimationFrame(frame);
    };
    requestAnimationFrame(frame);
  } catch (e) {
    scope.postMessage({ error: e instanceof Error ? e.message : String(e) });
  }
};
