import { once } from "node:events";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { createInterface } from "node:readline";
import { type AnyPlugin, IcicleError, type Optional, type Send } from "@icicle-engine/core";
import { createEndpointFile, localInspectionMiddleware } from "@icicle-engine/node-io";
import { type AppHost, createAppHost } from "./app-host.ts";
import type { AppInputs } from "./headless.ts";

export interface ServeInProcessOptions extends AppInputs {
  /** Answers write and control methods with `icicle.forbidden`. */
  readonly readOnly?: Optional<boolean>;
}

export interface ServeOptions extends Omit<ServeInProcessOptions, "game"> {
  /** The Game or Project `main` runs; only an Editor over HTTP may start without one. */
  readonly game?: Optional<AppInputs["game"]>;
  /**
   * Serves HTTP POST at `http://127.0.0.1:<port>/__icicle/rpc[/<appId>]` instead of stdio, which
   * cannot push notifications and reaches only `main`; port 15710 by default, 0 picks a free one.
   * A Project's server writes the Project's Endpoint File, with every appId, while it serves.
   */
  readonly http?: { readonly port?: number };
  /**
   * Over HTTP, also starts the Editor App `editor` with the Plugin this makes, in play mode; its
   * only way to the other Apps is `connect`, which gives an endpoint of the App `appId`. The App
   * Host is for what the Editor does outside any App, such as opening another Project.
   */
  readonly editor?: Optional<(connect: (appId: string) => Send, appHost: AppHost) => AnyPlugin>;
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
}

/**
 * Starts the Game's App Host and exposes `main`'s Inspection Protocol and the Host Methods directly
 * in-process, without stdio or HTTP streams. Its Driver starts paused; `close()` stops the Drivers
 * and disposes the Apps.
 */
export async function serveInProcess(options: ServeInProcessOptions): Promise<InProcessServing> {
  const appHost = await createAppHost({ ...options, paused: true });
  const dispatch = appHost.connect("main", { readOnly: options.readOnly });
  let closePromise: Optional<Promise<void>>;
  let markClosed!: () => void;
  const closed = new Promise<void>((resolve) => {
    markClosed = resolve;
  });
  const send: Send = (message, signal) => {
    if (closePromise !== undefined) {
      return Promise.reject(new IcicleError("icicle.disconnected", "The served App is closed."));
    }
    return dispatch(message, signal);
  };
  return {
    send,
    closed,
    close() {
      closePromise ??= appHost.close().finally(markClosed);
      return closePromise;
    },
  };
}

/**
 * Starts the Game's App Host and serves its Inspection Protocol over stdio or local HTTP, with the
 * Host Methods `host.apps`, `host.project`, `host.create_app` and `host.dispose_app`. The App it
 * starts with is `main`, whose Driver starts paused: it steps by `app.step`, or in real time after
 * `app.resume`.
 */
export async function serve(options: ServeOptions): Promise<Serving> {
  const { editor, ...rest } = options;
  if (rest.http) {
    let serving: Optional<HttpServing>;
    const appHost = await createAppHost({
      ...rest,
      paused: true,
      onAppsChanged: () => serving?.appsChanged(),
    });
    if (editor) {
      const plugin = editor((appId) => appHost.connect(appId), appHost);
      await appHost
        .create({ appId: "editor", role: "editor", mode: "play", game: plugin })
        .catch(async (e: unknown) => {
          await appHost.close();
          throw e;
        });
    }
    serving = await serveHttp(appHost, {
      ...(rest.http.port !== undefined && { port: rest.http.port }),
      readOnly: rest.readOnly ?? false,
      dispose: () => appHost.close(),
    });
    return serving;
  }

  const { input = process.stdin, output = process.stdout, game } = rest;
  if (game === undefined) {
    throw new IcicleError("icicle.invalid_input", "Name the Game module or Project to serve.");
  }
  const appHost = await createAppHost({ ...rest, game, paused: true });
  const send = appHost.connect("main", {
    readOnly: rest.readOnly,
    notify: (n) => output.write(`${n}\n`),
  });
  const lines = createInterface({ input, crlfDelay: Infinity });
  const closed = (async () => {
    // One message at a time, so responses come back in request order.
    for await (const line of lines) {
      if (line.trim() === "") continue;
      const response = await send(line);
      if (response !== undefined) output.write(`${response}\n`);
    }
    await appHost.close();
  })();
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
  /** Runs once the server has closed, after the Endpoint File is removed. */
  readonly dispose: () => Promise<void>;
}

export interface HttpServing extends Serving {
  readonly url: string;
  /** Rewrites the Endpoint File with the App Host's appIds; call it from onAppsChanged. */
  appsChanged(): void;
}

/**
 * Serves every App of appHost over local HTTP at /__icicle/rpc[/<appId>]; a Project's server
 * writes the Project's Endpoint File, with every appId, while it serves.
 */
export async function serveHttp(
  appHost: AppHost,
  { port = 15710, readOnly = false, dispose }: HttpServeOptions,
): Promise<HttpServing> {
  const sends = new Map<string, Send>();
  const middleware = localInspectionMiddleware({
    apps: () => appHost.apps().map(({ appId, instance }) => ({ appId, instance })),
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
    await dispose();
  });
  await endpoint?.file.write(url, appIds());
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
    async close() {
      server.close();
      server.closeAllConnections();
      await closed;
    },
  };
}
