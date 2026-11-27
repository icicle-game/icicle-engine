import { once } from "node:events";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { createInterface } from "node:readline";
import {
  addressedDriver,
  drive,
  hostMethods,
  IcicleError,
  noProjectManifestHint,
  type Optional,
  projectManifestFile,
  type Send,
  serveHost,
  serveInspection,
  stopDriver,
} from "@icicle-engine/core";
import { createEndpointFile, localInspectionMiddleware } from "@icicle-engine/node-io";
import { type AppInputs, openProject, startApp } from "./headless.ts";

export interface ServeOptions extends AppInputs {
  /**
   * Serves HTTP POST at `http://127.0.0.1:<port>/__icicle/rpc` instead of stdio, which cannot push
   * notifications; port 15710 by default, 0 picks a free one. A Project's server writes the
   * Project's Endpoint File while it serves.
   */
  readonly http?: { readonly port?: number };
  /** stdio's input, one JSON-RPC message per line; stdin by default. */
  readonly input?: NodeJS.ReadableStream;
  /** stdio's output, one response or notification per line; stdout by default. */
  readonly output?: { write(text: string): unknown };
  /** Answers write and control methods with `icicle.forbidden`. */
  readonly readOnly?: boolean;
}

export interface Serving {
  /** The HTTP endpoint; absent on stdio. */
  readonly url?: string;
  /** Resolves once the transport has ended and the App is disposed. */
  readonly closed: Promise<void>;
  /** Ends the transport and disposes the App. */
  close(): Promise<void>;
}

/**
 * Starts the Game's App and serves its Inspection Protocol over stdio or local HTTP, with the Host
 * Methods `host.apps` and `host.project` (its one App is `main`). Its Driver starts paused: the App
 * steps by `app.step`, or in real time after `app.resume`.
 */
export async function serve(options: ServeOptions): Promise<Serving> {
  let lastError: Optional<string>;
  const app = await startApp(options, [addressedDriver], (message) => {
    lastError = message;
  });
  let paused = true;
  const onPausedChange = (now: boolean, reason?: string) => {
    paused = now;
    lastError = reason ?? lastError;
  };
  drive(app, (frame) => setTimeout(() => frame(performance.now()), 1000 / 60), {
    paused,
    onPausedChange,
  });
  const readOnly = options.readOnly ?? false;
  const dispose = () => {
    stopDriver(app);
    return app.dispose();
  };
  const project = typeof options.game === "string" ? await openProject(options.game) : undefined;
  const game = typeof options.game === "string" ? options.game : options.game.name;
  const host = hostMethods({
    apps: () => [
      {
        appId: "main",
        mode: app.mode,
        game: project ? project.manifest.game : game,
        executor: app.registryReport().executor.kind,
        generation: 0,
        instance: app.instance,
        status: paused ? "paused" : "running",
        ...(lastError && { lastError }),
      },
    ],
    project: () => {
      if (project) return project.manifest;
      throw new IcicleError("icicle.bad_state", "The App was served from a Game, not a Project.", {
        hint: `Serve a Project directory, one with ${projectManifestFile}, to have a Project. ${noProjectManifestHint}`,
      });
    },
  });
  if (options.http) {
    const send = serveHost(host, serveInspection(app, { readOnly }), { readOnly });
    const endpoint = project ? createEndpointFile(project.root) : undefined;
    const serving = await serveHttp(send, options.http.port ?? 15710, app.instance, async () => {
      await endpoint?.close();
      await dispose();
    });
    if (endpoint) await endpoint.write(serving.url as string, ["main"]);
    return serving;
  }

  const { input = process.stdin, output = process.stdout } = options;
  const notify = (n: string) => output.write(`${n}\n`);
  const send = serveHost(host, serveInspection(app, { readOnly, notify }), { readOnly });
  const lines = createInterface({ input, crlfDelay: Infinity });
  const closed = (async () => {
    // One message at a time, so responses come back in request order.
    for await (const line of lines) {
      if (line.trim() === "") continue;
      const response = await send(line);
      if (response !== undefined) output.write(`${response}\n`);
    }
    await dispose();
  })();
  return {
    closed,
    async close() {
      lines.close();
      await closed;
    },
  };
}

async function serveHttp(
  send: Send,
  port: number,
  instance: string,
  dispose: () => Promise<void>,
): Promise<Serving> {
  const middleware = localInspectionMiddleware({
    apps: () => [{ appId: "main", instance }],
    async rpc(appId, body) {
      if (appId !== undefined && appId !== "main") {
        return {
          kind: "error",
          status: 404,
          code: -32001,
          errorKind: "icicle.unknown_name",
          message: `No App "${appId}".`,
          candidates: ["main"],
        };
      }
      return { kind: "response", response: await send(body) };
    },
  });
  const server = createServer((req, res) => {
    void middleware(req, res);
  });
  server.listen(port, "127.0.0.1");
  await once(server, "listening");
  const closed = once(server, "close").then(dispose);
  return {
    url: `http://127.0.0.1:${(server.address() as AddressInfo).port}/__icicle/rpc`,
    closed,
    async close() {
      server.close();
      server.closeAllConnections();
      await closed;
    },
  };
}
