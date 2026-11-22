import { once } from "node:events";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { createInterface } from "node:readline";
import { type Send, serveInspection } from "@icicle-engine/core";
import { serveDriver } from "./driver.ts";
import { type AppInputs, startApp } from "./headless.ts";

export interface ServeOptions extends AppInputs {
  /** Serves HTTP POST at `http://127.0.0.1:<port>/__icicle/rpc` instead of stdio, which cannot push notifications; port 15710 by default, 0 picks a free one. */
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
 * Starts the Game's App and serves its Inspection Protocol over stdio or local HTTP. Its Driver
 * starts paused: the App steps by `app.step`, or in real time after `app.resume`.
 */
export async function serve(options: ServeOptions): Promise<Serving> {
  const driver = serveDriver();
  const app = await startApp(options, [driver.plugin]);
  const readOnly = options.readOnly ?? false;
  const dispose = () => {
    driver.stop();
    return app.dispose();
  };
  if (options.http) {
    const send = serveInspection(app, { readOnly });
    return serveHttp(send, options.http.port ?? 15710, dispose);
  }

  const { input = process.stdin, output = process.stdout } = options;
  const send = serveInspection(app, { readOnly, notify: (n) => output.write(`${n}\n`) });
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

async function serveHttp(send: Send, port: number, dispose: () => Promise<void>): Promise<Serving> {
  const server = createServer(async (req, res) => {
    const path = new URL(req.url ?? "/", "http://localhost").pathname;
    if (path !== "/__icicle/rpc") return reply(res, 404, "Not found; POST to /__icicle/rpc.");
    if (!isLocal(req)) return reply(res, 403, "Only local clients may connect.");
    if (req.method !== "POST") return reply(res, 405, "POST a JSON-RPC message.");
    let body = "";
    for await (const chunk of req) body += chunk;
    const response = await send(body);
    if (response === undefined) return reply(res, 204);
    res.setHeader("Content-Type", "application/json");
    res.end(response);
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

function reply(res: ServerResponse, status: number, text?: string): void {
  res.statusCode = status;
  res.end(text);
}

const localNames = new Set(["localhost", "127.0.0.1", "[::1]"]);

/** Rejects other sites' pages and DNS rebinding: both Host and any Origin must name this machine. */
function isLocal(req: IncomingMessage): boolean {
  const local = (url: string) => {
    try {
      const { hostname } = new URL(url);
      return localNames.has(hostname) || hostname.endsWith(".localhost");
    } catch {
      return false;
    }
  };
  const { host, origin } = req.headers;
  return host !== undefined && local(`http://${host}`) && (origin === undefined || local(origin));
}
