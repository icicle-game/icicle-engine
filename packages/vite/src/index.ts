import { lstat, mkdir, realpath, writeFile } from "node:fs/promises";
import type { IncomingMessage, ServerResponse } from "node:http";
import { dirname, isAbsolute, relative, resolve, sep } from "node:path";
import type { Plugin } from "vite";

/** The Page Bridge's end of the HMR channel: its client object stays the same while it is connected. */
type PageClient = { send(event: string, payload?: unknown): void };

// Shared memory, and so the Task Pool, needs a cross-origin isolated page.
const isolation = {
  "Cross-Origin-Opener-Policy": "same-origin",
  "Cross-Origin-Embedder-Policy": "require-corp",
};

export interface IcicleOptions {
  /** Lets agents call only `read` methods; the others fail with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /** Milliseconds the Relay waits for an App's answer before failing with `icicle.timeout`; 30 s by default. */
  readonly timeout?: number;
}

/**
 * The icicle dev server plugin: cross-origin isolation headers, and the Relay that lets agents
 * call the page's Apps at `POST /__icicle/rpc[/<appId>]`, list them at `GET /__icicle/apps`, and
 * lets the page write files under the Project root (the Vite root).
 */
export function icicle({ readOnly = false, timeout = 30_000 }: IcicleOptions = {}): Plugin {
  return {
    name: "icicle",
    config: () => ({ server: { headers: isolation }, preview: { headers: isolation } }),
    configureServer(server) {
      const root = server.config.root;
      // appId → the page that has it; Map order is registration order, so the last is the latest.
      const apps = new Map<string, PageClient>();
      const pending = new Map<number, { page: PageClient; done(reply: RpcReply): void }>();
      let next = 0;

      const forget = (page: PageClient) => {
        for (const [appId, owner] of apps) if (owner === page) apps.delete(appId);
      };
      server.ws.on("icicle:apps", ({ apps: ids }: { apps: string[] }, page: PageClient) => {
        forget(page);
        for (const id of ids) {
          apps.delete(id);
          apps.set(id, page);
        }
      });
      server.ws.on("vite:client:disconnect", (_: unknown, page: PageClient) => {
        forget(page);
        for (const [id, p] of pending) {
          if (p.page !== page) continue;
          pending.delete(id);
          p.done({ id, error: "The page closed before it answered." });
        }
      });
      server.ws.on("icicle:rpc", (reply: RpcReply) => {
        pending.get(reply.id)?.done(reply);
        pending.delete(reply.id);
      });
      server.ws.on("icicle:write", async ({ id, path, base64 }: WriteRequest, page: PageClient) => {
        try {
          await writeInside(root, path, Buffer.from(base64, "base64"));
          page.send("icicle:write", { id });
        } catch (e) {
          page.send("icicle:write", { id, error: (e as Error).message });
        }
      });

      server.middlewares.use(async (req, res, next_) => {
        const path = new URL(req.url ?? "/", "http://localhost").pathname;
        const rpc = /^\/__icicle\/rpc(?:\/([^/]+))?$/.exec(path);
        if (!rpc && path !== "/__icicle/apps") return next_();
        if (!isLocal(req))
          return reply(res, 403, { error: "Only local clients may use the Relay." });
        if (!rpc) {
          if (req.method !== "GET") return reply(res, 405, { error: "Use GET." });
          return reply(
            res,
            200,
            [...apps.keys()].map((appId) => ({ appId })),
          );
        }
        if (req.method !== "POST") return reply(res, 405, { error: "POST a JSON-RPC message." });
        const appId = rpc[1] ?? [...apps.keys()].at(-1);
        const page = appId === undefined ? undefined : apps.get(appId);
        if (appId === undefined || !page) {
          const message =
            appId === undefined ? "No page has an App open to the Relay." : `No App "${appId}".`;
          return reply(
            res,
            404,
            rpcError(-32001, "icicle.unknown_name", message, [...apps.keys()]),
          );
        }
        const message = await body(req);
        const id = ++next;
        const answer = await new Promise<RpcReply | undefined>((done) => {
          const timer = setTimeout(() => {
            pending.delete(id);
            done(undefined);
          }, timeout);
          pending.set(id, {
            page,
            done(answer) {
              clearTimeout(timer);
              done(answer);
            },
          });
          page.send("icicle:rpc", { id, appId, message, readOnly });
        });
        if (answer === undefined) {
          const message = `The App "${appId}" did not answer within ${timeout} ms; it may be stuck in a Step.`;
          return reply(res, 504, rpcError(-32010, "icicle.timeout", message, []));
        }
        if (answer.error !== undefined) {
          return reply(res, 502, rpcError(-32010, "icicle.method_failed", answer.error, []));
        }
        if (answer.response === undefined) return reply(res, 204);
        res.setHeader("Content-Type", "application/json");
        res.end(answer.response);
      });
    },
  };
}

interface RpcReply {
  readonly id: number;
  readonly response?: string;
  readonly error?: string;
}

interface WriteRequest {
  readonly id: number;
  /** Relative to the Project root. */
  readonly path: string;
  readonly base64: string;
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

function reply(res: ServerResponse, status: number, json?: unknown): void {
  res.statusCode = status;
  if (json === undefined) return void res.end();
  res.setHeader("Content-Type", "application/json");
  res.end(JSON.stringify(json));
}

function rpcError(code: number, kind: string, message: string, candidates: string[]): object {
  return { jsonrpc: "2.0", id: null, error: { code, message, data: { kind, candidates } } };
}

async function body(req: IncomingMessage): Promise<string> {
  const chunks: Buffer[] = [];
  for await (const chunk of req) chunks.push(chunk as Buffer);
  return Buffer.concat(chunks).toString("utf8");
}

const within = (root: string, path: string) => {
  const r = relative(root, path);
  return r !== ".." && !r.startsWith(`..${sep}`) && !isAbsolute(r);
};

/** Writes `path` (relative to `root`) unless it, or a symlink on the way, leads outside `root`. */
async function writeInside(root: string, path: string, bytes: Uint8Array): Promise<void> {
  const target = resolve(root, path);
  const outside = new Error(`"${path}" is outside the Project root.`);
  if (target === root || !within(root, target)) throw outside;
  // The nearest part of the path that exists, resolved through symlinks, must still be inside.
  let existing = target;
  while (!(await lstat(existing).catch(() => undefined))) existing = dirname(existing);
  const real = await realpath(existing).catch(() => undefined);
  if (real === undefined || !within(await realpath(root), real)) throw outside;
  await mkdir(dirname(target), { recursive: true });
  await writeFile(target, bytes);
}
