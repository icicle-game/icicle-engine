import { readFileSync } from "node:fs";
import { createServer } from "node:http";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const dir = dirname(fileURLToPath(import.meta.url));
export function serve(port) {
  const server = createServer((req, res) => {
    const name = new URL(req.url, "http://x").pathname.slice(1) || "page.html";
    try {
      const body = readFileSync(join(dir, name));
      res.writeHead(200, {
        "Content-Type": name.endsWith(".html") ? "text/html" : "text/javascript",
        "Cross-Origin-Opener-Policy": "same-origin",
        "Cross-Origin-Embedder-Policy": "require-corp",
      });
      res.end(body);
    } catch {
      res.writeHead(404);
      res.end();
    }
  });
  return new Promise((r) => server.listen(port, "127.0.0.1", () => r(server)));
}
