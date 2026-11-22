import { once } from "node:events";
import { createServer, type IncomingMessage, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { createInterface } from "node:readline";
import {
  type App,
  IcicleError,
  InspectionMethodKind,
  type Send,
  serveInspection,
} from "@icicle-engine/core";
import { type AppInputs, startApp } from "./headless.ts";

export interface ServeOptions extends AppInputs {
  /** Serves HTTP POST at `http://127.0.0.1:<port>/__icicle/rpc` instead of stdio; port 15710 by default, 0 picks a free one. */
  readonly http?: { readonly port?: number };
  /** stdio's input, one JSON-RPC message per line; stdin by default. */
  readonly input?: NodeJS.ReadableStream;
  /** stdio's output, one response per line; stdout by default. */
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
 * Starts the Game's App and serves its Inspection Protocol over stdio or local HTTP. The App
 * only steps when a client asks it to.
 */
export async function serve(options: ServeOptions): Promise<Serving> {
  const app = await startApp(options);
  const send = options.readOnly ? readOnly(app, serveInspection(app)) : serveInspection(app);
  if (options.http) return serveHttp(app, send, options.http.port ?? 15710);

  const { input = process.stdin, output = process.stdout } = options;
  const lines = createInterface({ input, crlfDelay: Infinity });
  const closed = (async () => {
    // One message at a time, so responses come back in request order.
    for await (const line of lines) {
      if (line.trim() === "") continue;
      const response = await send(line);
      if (response !== undefined) output.write(`${response}\n`);
    }
    await app.dispose();
  })();
  return {
    closed,
    async close() {
      lines.close();
      await closed;
    },
  };
}

async function serveHttp(app: App, send: Send, port: number): Promise<Serving> {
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
  const closed = once(server, "close").then(() => app.dispose());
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

/** Answers requests for write and control methods with `icicle.forbidden` instead of sending them. */
function readOnly(app: App, send: Send): Send {
  const forbidden = new Set(
    app.registry
      .entries(InspectionMethodKind)
      .filter((e) => e.value.effect !== "read")
      .map((e) => e.id),
  );
  type Request = { id?: unknown; method?: unknown };
  const blocked = (r: Request) =>
    typeof r === "object" && r !== null && forbidden.has(r.method as string);
  const refuse = ({ id, method }: Request) => {
    const { code, kind, message, hint } = new IcicleError(
      "icicle.forbidden",
      `Method "${method}" changes the App, and this endpoint is read-only.`,
      { hint: "Only read methods may be called; serve without read-only mode to call it." },
    );
    return { jsonrpc: "2.0", id, error: { code, message, data: { kind, hint } } };
  };
  return async (message) => {
    let request: Request | Request[];
    try {
      request = JSON.parse(message);
    } catch {
      return send(message);
    }
    if (!Array.isArray(request)) {
      if (!blocked(request)) return send(message);
      return request.id === undefined ? undefined : JSON.stringify(refuse(request));
    }
    const refused = request.filter(blocked);
    if (refused.length === 0) return send(message);
    const allowed = request.filter((r) => !blocked(r));
    const answered = allowed.length > 0 ? await send(JSON.stringify(allowed)) : undefined;
    const responses = [
      ...(answered ? JSON.parse(answered) : []),
      ...refused.filter((r) => r.id !== undefined).map(refuse),
    ];
    return responses.length > 0 ? JSON.stringify(responses) : undefined;
  };
}
