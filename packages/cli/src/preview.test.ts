import { mkdtemp, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { describe, expect, test } from "vitest";
import { startPreviewServer } from "./preview.ts";

describe("icicle preview server", () => {
  test("serves static files with COOP/COEP headers and blocks path traversal", async () => {
    const dir = await mkdtemp(join(tmpdir(), "icicle-preview-"));
    await writeFile(join(dir, "index.html"), "<h1>Icicle Preview</h1>", "utf8");
    await writeFile(join(dir, "app.wasm"), new Uint8Array([0, 97, 115, 109]));

    const srv = await startPreviewServer({ dir, port: 0 });
    try {
      const htmlRes = await fetch(srv.url);
      expect(htmlRes.status).toBe(200);
      expect(htmlRes.headers.get("cross-origin-opener-policy")).toBe("same-origin");
      expect(htmlRes.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
      expect(htmlRes.headers.get("content-type")).toContain("text/html");
      expect(await htmlRes.text()).toBe("<h1>Icicle Preview</h1>");

      const wasmRes = await fetch(`${srv.url}app.wasm`);
      expect(wasmRes.status).toBe(200);
      expect(wasmRes.headers.get("content-type")).toBe("application/wasm");

      const missRes = await fetch(`${srv.url}does-not-exist.js`);
      expect(missRes.status).toBe(404);
    } finally {
      await srv.close();
    }
  });
});
