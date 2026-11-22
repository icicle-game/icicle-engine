/** The Page Bridge: the page main thread's side of every App Worker on the page. */
import type { AppMode } from "@icicle-engine/core";
import { IcicleError, type Send } from "@icicle-engine/core/protocol-client";

export interface MountOptions {
  /** Names the App among the page's Apps; `main` by default. */
  readonly appId?: string;
  /** Opens the Inspection Protocol to page clients and the Relay; off by default. */
  readonly inspect?: boolean;
  /** `play` by default. */
  readonly mode?: AppMode;
  /** The canvas the App presents to; the App Worker takes over drawing to it. */
  readonly canvas?: HTMLCanvasElement;
}

export interface MountedApp {
  readonly appId: string;
  /** Stops the App Worker, even in the middle of a Step. */
  dispose(): void;
}

const apps = new Map<string, { readonly worker: Worker; readonly inspect: boolean }>();

/** Vite's HMR channel to the dev server, where the Relay is; absent in production builds. */
const hot = (
  import.meta as ImportMeta & {
    hot?: {
      on(event: string, listener: (data: never) => void): void;
      send(event: string, data: unknown): void;
    };
  }
).hot;
/** The Relay's own client of each App. */
const relayClients = new Map<string, Send>();

/** Tells the Relay which Apps on this page it may route to. */
function announce(): void {
  const open = [...apps].filter(([, app]) => app.inspect).map(([appId]) => appId);
  hot?.send("icicle:apps", { apps: open });
}

hot?.on("vite:ws:connect", announce);
hot?.on(
  "icicle:rpc",
  async ({ id, appId, message }: { id: number; appId: string; message: string }) => {
    try {
      const send = relayClients.get(appId) ?? connect(appId);
      relayClients.set(appId, send);
      hot.send("icicle:rpc", { id, response: await send(message) });
    } catch (e) {
      hot.send("icicle:rpc", { id, error: (e as Error).message });
    }
  },
);

/**
 * Starts the Game (a module whose default export is its Plugin) in a new App Worker and steps it
 * every animation frame; resolves once the App has started.
 */
export async function mount(
  game: string | URL,
  { appId = "main", inspect = false, mode = "play", canvas }: MountOptions = {},
): Promise<MountedApp> {
  if (apps.has(appId)) throw new Error(`An App with appId "${appId}" is already mounted.`);
  const worker = new Worker(new URL("./app-worker.ts", import.meta.url), { type: "module" });
  apps.set(appId, { worker, inspect });
  const dispose = () => {
    worker.terminate();
    apps.delete(appId);
    relayClients.delete(appId);
    announce();
  };
  const reply = await new Promise<{ error?: string }>((resolve) => {
    worker.onmessage = ({ data }) => resolve(data);
    worker.onerror = (e) => resolve({ error: e.message || "the App Worker failed to load" });
    const offscreen = canvas?.transferControlToOffscreen();
    worker.postMessage(
      { game: String(game), inspect, mode, canvas: offscreen },
      offscreen ? [offscreen] : [],
    );
  });
  if (reply.error !== undefined) {
    dispose();
    throw new Error(`The Game ${game} failed to start: ${reply.error}`);
  }
  announce();
  return { appId, dispose };
}

export interface ConnectOptions {
  /** Refuses `write` and `control` methods with `icicle.forbidden`. */
  readonly readOnly?: boolean;
}

/** A new client of the App mounted as `appId`, on a port of its own. */
export function connect(appId: string, { readOnly = false }: ConnectOptions = {}): Send {
  const app = apps.get(appId);
  if (!app) {
    throw new IcicleError("icicle.unknown_name", `No App with appId "${appId}" is mounted.`, {
      candidates: [...apps.keys()],
    });
  }
  if (!app.inspect) {
    throw new IcicleError("icicle.forbidden", `The App "${appId}" was mounted without inspect.`, {
      hint: "Mount it with { inspect: true } to open the Inspection Protocol.",
    });
  }
  const { port1, port2 } = new MessageChannel();
  app.worker.postMessage({ readOnly }, [port2]);
  const pending = new Map<number, (response: string | undefined) => void>();
  let next = 0;
  port1.onmessage = ({ data }: MessageEvent<{ seq: number; response?: string }>) => {
    pending.get(data.seq)?.(data.response);
    pending.delete(data.seq);
  };
  return (message) =>
    new Promise((resolve) => {
      const seq = ++next;
      pending.set(seq, resolve);
      port1.postMessage({ seq, message });
    });
}
