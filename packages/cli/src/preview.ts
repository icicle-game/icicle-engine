import { existsSync, statSync } from "node:fs";
import { readFile } from "node:fs/promises";
import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { extname, resolve, sep } from "node:path";
import type { Optional } from "@icicle-engine/core";

const MIME: Readonly<Record<string, string>> = {
  ".html": "text/html; charset=utf-8",
  ".js": "text/javascript; charset=utf-8",
  ".mjs": "text/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".json": "application/json; charset=utf-8",
  ".wasm": "application/wasm",
  ".png": "image/png",
  ".jpg": "image/jpeg",
  ".jpeg": "image/jpeg",
  ".svg": "image/svg+xml",
  ".webp": "image/webp",
  ".wav": "audio/wav",
  ".ogg": "audio/ogg",
  ".mp3": "audio/mpeg",
  ".glb": "model/gltf-binary",
  ".gltf": "model/gltf+json",
  ".bin": "application/octet-stream",
  ".toml": "text/plain; charset=utf-8",
};

export interface PreviewServerOptions {
  /** Directory containing the published web bundle (e.g. `release/web`). */
  readonly dir: string;
  /** Bind address; `127.0.0.1` by default. */
  readonly host?: Optional<string>;
  /** Bind port; `4173` by default, `0` for an ephemeral port. */
  readonly port?: Optional<number>;
}

export interface PreviewServer {
  readonly url: string;
  readonly port: number;
  readonly closed: Promise<void>;
  close(): Promise<void>;
}

/**
 * Serves a published Web bundle over HTTP with `Cross-Origin-Opener-Policy: same-origin` and
 * `Cross-Origin-Embedder-Policy: require-corp` so WebGPU multithreaded workers and SharedArrayBuffer
 * work cleanly in browsers.
 */
export async function startPreviewServer(options: PreviewServerOptions): Promise<PreviewServer> {
  const root = resolve(options.dir);
  if (!existsSync(root) || !statSync(root).isDirectory()) {
    throw new Error(`Preview directory not found: "${root}"`);
  }
  const host = options.host ?? "127.0.0.1";
  const port = options.port ?? 4173;

  let resolveClosed!: () => void;
  const closed = new Promise<void>((r) => {
    resolveClosed = r;
  });

  const server: Server = createServer(async (req, res) => {
    res.setHeader("Cross-Origin-Opener-Policy", "same-origin");
    res.setHeader("Cross-Origin-Embedder-Policy", "require-corp");
    res.setHeader("Cross-Origin-Resource-Policy", "same-origin");

    const rawUrl = (req.url ?? "/").split("?", 1)[0] ?? "/";
    let decoded = "/";
    try {
      decoded = decodeURIComponent(rawUrl);
    } catch {
      res.writeHead(400);
      res.end("Bad Request");
      return;
    }

    const rel = decoded === "/" ? "index.html" : decoded.replace(/^\/+/, "");
    let target = resolve(root, rel);
    if (target !== root && !target.startsWith(`${root}${sep}`)) {
      res.writeHead(403);
      res.end("Forbidden");
      return;
    }
    if (existsSync(target) && statSync(target).isDirectory()) {
      target = resolve(target, "index.html");
    }
    if (!existsSync(target)) {
      res.writeHead(404);
      res.end("Not Found");
      return;
    }
    try {
      const data = await readFile(target);
      const mime = MIME[extname(target).toLowerCase()] ?? "application/octet-stream";
      res.writeHead(200, { "Content-Type": mime, "Content-Length": data.byteLength });
      res.end(data);
    } catch {
      res.writeHead(500);
      res.end("Internal Server Error");
    }
  });

  server.on("close", () => resolveClosed());

  await new Promise<void>((resolveListen, rejectListen) => {
    server.once("error", rejectListen);
    server.listen(port, host, () => {
      server.off("error", rejectListen);
      resolveListen();
    });
  });

  const addr = server.address() as AddressInfo;
  const url = `http://${host}:${addr.port}/`;
  return {
    url,
    port: addr.port,
    closed,
    close: () =>
      new Promise<void>((resolveClose) => {
        server.close(() => resolveClose());
      }),
  };
}
