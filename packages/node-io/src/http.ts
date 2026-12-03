import type { IncomingMessage, ServerResponse } from "node:http";
import type { Optional } from "@icicle-engine/core";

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

export interface ListedApp {
  readonly appId: string;
  readonly instance: string;
  readonly role?: Optional<"game" | "editor">;
}

export type RpcDispatchResult =
  | { readonly kind: "response"; readonly response: Optional<string> }
  | {
      readonly kind: "error";
      readonly status: number;
      readonly code: number;
      readonly errorKind: string;
      readonly message: string;
      readonly candidates?: readonly string[];
    };

export interface LocalInspectionHandler {
  /** Lists currently open Apps and their Instance Ids. */
  apps(): readonly ListedApp[];
  /** Handles one JSON-RPC request body for `appId` (undefined when none was named in the path). */
  rpc(appId: Optional<string>, body: string): Promise<RpcDispatchResult>;
}

export type InspectionMiddleware = (
  req: IncomingMessage,
  res: ServerResponse,
  next?: () => void,
) => Promise<void>;

function replyJson(res: ServerResponse, status: number, value: unknown): void {
  res.statusCode = status;
  res.setHeader("Content-Type", "application/json");
  res.end(JSON.stringify(value));
}

function rpcError(
  code: number,
  kind: string,
  message: string,
  candidates: readonly string[],
): object {
  return { jsonrpc: "2.0", id: null, error: { code, message, data: { kind, candidates } } };
}

/** Collects raw request chunks and decodes UTF-8 once, preserving multi-byte characters across chunks. */
async function readUtf8Body(req: IncomingMessage): Promise<string> {
  const chunks: Buffer[] = [];
  for await (const chunk of req) {
    chunks.push(typeof chunk === "string" ? Buffer.from(chunk, "utf8") : (chunk as Buffer));
  }
  return Buffer.concat(chunks).toString("utf8");
}

/**
 * Local-only HTTP handler for `GET /__icicle/apps` and `POST /__icicle/rpc[/<appId>]`: enforces
 * local Host/Origin, decodes UTF-8 bodies safely across chunks, and answers errors with consistent
 * JSON / JSON-RPC responses. Unmatched paths invoke `next()` when provided or answer 404 JSON.
 */
export function localInspectionMiddleware(handler: LocalInspectionHandler): InspectionMiddleware {
  return async (req, res, next) => {
    const path = new URL(req.url ?? "/", "http://localhost").pathname;
    const rpc = /^\/__icicle\/rpc(?:\/([^/]+))?$/.exec(path);
    if (!rpc && path !== "/__icicle/apps") {
      if (next) return next();
      return replyJson(res, 404, { error: "Not found; POST to /__icicle/rpc." });
    }
    if (!isLocal(req)) return replyJson(res, 403, { error: "Only local clients may connect." });
    if (!rpc) {
      if (req.method !== "GET") return replyJson(res, 405, { error: "Use GET." });
      return replyJson(res, 200, handler.apps());
    }
    if (req.method !== "POST") return replyJson(res, 405, { error: "POST a JSON-RPC message." });
    const body = await readUtf8Body(req);
    const result = await handler.rpc(rpc[1], body);
    if (result.kind === "error") {
      return replyJson(
        res,
        result.status,
        rpcError(result.code, result.errorKind, result.message, result.candidates ?? []),
      );
    }
    if (result.response === undefined) {
      res.statusCode = 204;
      res.end();
      return;
    }
    res.statusCode = 200;
    res.setHeader("Content-Type", "application/json");
    res.end(result.response);
  };
}
