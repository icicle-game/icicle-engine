import { once } from "node:events";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { createInterface } from "node:readline";
import { IcicleError, type Optional, type Send } from "@icicle-engine/core";
import { createEndpointFile, localInspectionMiddleware } from "@icicle-engine/node-io";
import { type AppHost, type AppHostOptions, createAppHost } from "./app-host.ts";
import type { AppInputs, LaunchInputs } from "./headless.ts";

export interface ServeInProcessOptions extends AppInputs {
  /** Answers write and control methods with `icicle.forbidden`. */
  readonly readOnly?: Optional<boolean>;
}

/** Only an Editor over HTTP, as stdio reaches no App but `main`, may start without a `game`. */
export interface ServeOptions
  extends LaunchInputs,
    Pick<AppHostOptions, "editor">,
    Pick<ServeInProcessOptions, "readOnly"> {
  /**
   * Serves HTTP POST at `http://127.0.0.1:<port>/__icicle/rpc[/<appId>]` instead of stdio, which
   * cannot push notifications and reaches only `main`; port 15710 by default, 0 picks a free one.
   * A Project's server writes the Project's Endpoint File, with every appId, while it serves.
   */
  readonly http?: Optional<{ readonly port?: number }>;
  /** stdio's input, one JSON-RPC message per line; stdin by default. */
  readonly input?: NodeJS.ReadableStream;
  /** stdio's output, one response or notification per line; stdout by default. */
  readonly output?: { write(text: string): unknown };
}

export interface Serving {
  /** The HTTP endpoint; absent on stdio and in-process. */
  readonly url?: string;
  /** Resolves once the transport has ended and the Apps are disposed. */
  readonly closed: Promise<void>;
  /** Ends the transport and disposes the Apps. */
  close(): Promise<void>;
}

export interface InProcessServing extends Serving {
  /** Direct in-process JSON-RPC dispatch to `main`, without stdio or HTTP framing. */
  readonly send: Send;
  /** Direct in-process JSON-RPC dispatch to any App id on the App Host. */
  connect(appId: string): Send;
}

/**
 * Starts the Game's App Host and exposes `main`'s Inspection Protocol and the Host Methods directly
 * in-process, without stdio or HTTP streams. Its Driver starts paused; `close()` stops the Drivers
 * and disposes the Apps.
 */
export async function serveInProcess(options: ServeInProcessOptions): Promise<InProcessServing> {
  const appHost = await createAppHost({ ...options, paused: true });
  const connected = new Map<string, Send>();
  let closePromise: Optional<Promise<void>>;
  let markClosed!: () => void;
  const closed = new Promise<void>((resolve) => {
    markClosed = resolve;
  });
  const connect = (appId: string): Send => {
    let dispatch = connected.get(appId);
    if (!dispatch) {
      const raw = appHost.connect(appId, { readOnly: options.readOnly });
      dispatch = (message, signal) => {
        if (closePromise !== undefined) {
          return Promise.reject(
            new IcicleError("icicle.disconnected", "The served App is closed."),
          );
        }
        return raw(message, signal);
      };
      connected.set(appId, dispatch);
    }
    return dispatch;
  };
  const send = connect("main");
  return {
    send,
    connect,
    closed,
    close() {
      closePromise ??= appHost.close().finally(markClosed);
      return closePromise;
    },
  };
}

/**
 * Starts the Game's App Host and serves its Inspection Protocol over stdio or local HTTP, with the
 * Host Methods, such as `host.create_app` and `host.rebuild_app`. The App it
 * starts with is `main`, whose Driver starts paused: it steps by `app.step`, or in real time after
 * `app.resume`.
 */
export async function serve(options: ServeOptions): Promise<Serving> {
  const { input = process.stdin, output = process.stdout, http, readOnly, ...app } = options;
  if (!http && app.game === undefined) {
    throw new IcicleError("icicle.invalid_input", "Name the Game module or Project to serve.");
  }
  let server: Optional<HttpServing>;
  const appHost = await createAppHost({
    ...app,
    readOnly,
    paused: true,
    onAppsChanged: () => server?.appsChanged(),
  });
  if (http) {
    try {
      server = await serveHttp(appHost, { port: http.port, readOnly });
    } catch (e) {
      await appHost.close();
      throw e;
    }
  }
  const served = server ?? serveLines(appHost, input, output, readOnly);
  const closed = served.closed.finally(() => appHost.close());
  return {
    ...(server && { url: server.url }),
    closed,
    async close() {
      await Promise.all([served.close(), closed]);
    },
  };
}

/** Serves `main` as JSON-RPC lines until `input` ends. */
function serveLines(
  appHost: AppHost,
  input: NodeJS.ReadableStream,
  output: { write(text: string): unknown },
  readOnly: Optional<boolean>,
): Serving {
  const ended = new AbortController();
  const send = appHost.connect("main", {
    readOnly,
    notify: (n) => output.write(`${n}\n`),
    signal: ended.signal,
  });
  const lines = createInterface({ input, crlfDelay: Infinity });
  const closed = (async () => {
    // One message at a time, so responses come back in request order.
    for await (const line of lines) {
      if (line.trim() === "") continue;
      const response = await send(line);
      if (response !== undefined) output.write(`${response}\n`);
    }
  })().finally(() => ended.abort());
  return {
    closed,
    async close() {
      lines.close();
      await closed;
    },
  };
}

export interface HttpServeOptions {
  /** 15710 by default; 0 picks a free one. */
  readonly port?: Optional<number>;
  readonly readOnly?: Optional<boolean>;
}

export interface HttpServing extends Serving {
  readonly url: string;
  /** Rewrites the Endpoint File with the App Host's appIds; call it from onAppsChanged. */
  appsChanged(): void;
}

/**
 * Serves every App of appHost over local HTTP at /__icicle/rpc[/<appId>]; a Project's server
 * writes the Project's Endpoint File, with every appId, while it serves. The App Host is the
 * caller's to close, after the server or when this rejects.
 */
export async function serveHttp(
  appHost: AppHost,
  { port = 15710, readOnly = false }: HttpServeOptions,
): Promise<HttpServing> {
  const sends = new Map<string, Send>();
  const middleware = localInspectionMiddleware({
    apps: () => appHost.apps().map(({ appId, instance, role }) => ({ appId, instance, role })),
    async rpc(appId, body) {
      const appIds = appHost.apps().map((a) => a.appId);
      // Without an appId it is main's endpoint, whose Host Methods answer even while main is gone.
      if (appId !== undefined && !appIds.includes(appId)) {
        return {
          kind: "error",
          status: 404,
          code: -32001,
          errorKind: "icicle.unknown_name",
          message: `No App "${appId}".`,
          candidates: appIds,
        };
      }
      const id = appId ?? "main";
      let send = sends.get(id);
      if (!send) {
        send = appHost.connect(id, { readOnly });
        sends.set(id, send);
      }
      return { kind: "response", response: await send(body) };
    },
  });
  const server = createServer((req, res) => {
    void middleware(req, res);
  });
  server.listen(port, "127.0.0.1");
  await once(server, "listening");
  const url = `http://127.0.0.1:${(server.address() as AddressInfo).port}/__icicle/rpc`;
  const fileOf = (root: Optional<string>) =>
    root === undefined ? undefined : { root, file: createEndpointFile(root) };
  let endpoint = fileOf(appHost.project?.root);
  const appIds = () => appHost.apps().map((a) => a.appId);
  const closed = once(server, "close").then(async () => {
    await endpoint?.file.close();
  });
  const close = async () => {
    server.close();
    server.closeAllConnections();
    await closed;
  };
  try {
    await endpoint?.file.write(url, appIds());
  } catch (e) {
    await close();
    throw e;
  }
  return {
    url,
    closed,
    appsChanged() {
      // The Editor opened another Project, or none: the old one's file goes.
      const root = appHost.project?.root;
      if (endpoint?.root !== root) {
        void endpoint?.file.close().catch(() => {});
        endpoint = fileOf(root);
      }
      // A failed rewrite leaves the earlier list, which the next change of Apps writes over.
      void endpoint?.file.write(url, appIds()).catch(() => {});
    },
    close,
  };
}

/**
 * Settles as `closed` does, calling `close` on the first SIGINT or SIGTERM before then; a second
 * signal ends the process at once. A failing `close` rejects it.
 */
export async function untilSignal<T>(closed: Promise<T>, close: () => unknown): Promise<T> {
  const failed = Promise.withResolvers<never>();
  const off = () => process.off("SIGINT", onSignal).off("SIGTERM", onSignal);
  const onSignal = () => {
    off();
    void (async () => close())().catch(failed.reject);
  };
  process.on("SIGINT", onSignal).on("SIGTERM", onSignal);
  try {
    return await Promise.race([closed, failed.promise]);
  } finally {
    off();
  }
}
