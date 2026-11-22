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
  /** Task Pool Workers, when the App picks the Parallel Executor; max(1, cores − 2) by default. */
  readonly workers?: number;
  /** Starts the Driver paused: the App then steps only by `app.step` until `app.resume`. */
  readonly paused?: boolean;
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
/** The Relay's own client of each App; read-only when the Relay is. */
const relayClients = new Map<string, { readonly readOnly: boolean; readonly send: Send }>();

interface RelayRequest {
  readonly id: number;
  readonly appId: string;
  readonly message: string;
  readonly readOnly?: boolean;
}

/** Tells the Relay which Apps on this page it may route to. */
function announce(): void {
  const open = [...apps].filter(([, app]) => app.inspect).map(([appId]) => appId);
  hot?.send("icicle:apps", { apps: open });
}

hot?.on("vite:ws:connect", announce);
hot?.on("icicle:rpc", async ({ id, appId, message, readOnly = false }: RelayRequest) => {
  try {
    let client = relayClients.get(appId);
    if (client?.readOnly !== readOnly) {
      client = { readOnly, send: connect(appId, { readOnly }) };
      relayClients.set(appId, client);
    }
    hot.send("icicle:rpc", { id, response: await client.send(message) });
  } catch (e) {
    hot.send("icicle:rpc", { id, error: (e as Error).message });
  }
});

const writes = new Map<number, (error: string | undefined) => void>();
let nextWrite = 0;
hot?.on("icicle:write", ({ id, error }: { id: number; error?: string }) => {
  writes.get(id)?.(error);
  writes.delete(id);
});

/** Writes `data` to `path`, relative to the Project root, through the dev server's Relay. */
export async function writeProjectFile(path: string, data: Uint8Array | string): Promise<void> {
  if (!hot)
    throw new Error(`Cannot write "${path}": only a page on the dev server can write files.`);
  const bytes = typeof data === "string" ? new TextEncoder().encode(data) : data;
  let binary = "";
  // In chunks, so a large file does not overflow the argument list.
  for (let i = 0; i < bytes.length; i += 0x8000) {
    binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  }
  const id = ++nextWrite;
  const error = await new Promise<string | undefined>((done) => {
    writes.set(id, done);
    hot.send("icicle:write", { id, path, base64: btoa(binary) });
  });
  if (error !== undefined) throw new Error(error);
}

/**
 * Starts the Game (a module whose default export is its Plugin) in a new App Worker and steps it
 * every animation frame; resolves once the App has started.
 */
export async function mount(
  game: string | URL,
  { appId = "main", inspect = false, mode = "play", canvas, workers, paused }: MountOptions = {},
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
      {
        game: new URL(game, location.href).href,
        inspect,
        mode,
        canvas: offscreen,
        workers,
        paused,
      },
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
  /** Receives the App's JSON-RPC notifications; without it, the client cannot `rpc.subscribe`. */
  readonly notify?: ((message: string) => void) | undefined;
}

/** A new client of the App mounted as `appId`, on a port of its own. */
export function connect(appId: string, { readOnly = false, notify }: ConnectOptions = {}): Send {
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
  app.worker.postMessage({ readOnly, push: notify !== undefined }, [port2]);
  const pending = new Map<number, (response: string | undefined) => void>();
  let next = 0;
  port1.onmessage = ({
    data,
  }: MessageEvent<{ seq: number; response?: string } | { notification: string }>) => {
    if ("notification" in data) return notify?.(data.notification);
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
