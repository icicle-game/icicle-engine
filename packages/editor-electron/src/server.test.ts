import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { optimizeDeps, resolveConfig } from "vite";
import { expect, test } from "vitest";
import { editorPage, serveProject } from "./server.ts";

const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));

test("the Project's dev server serves the Editor page cross-origin isolated, with its modules", async () => {
  const server = await serveProject(project);
  try {
    const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
    const page = await fetch(`${base}/__icicle/editor/`);
    expect(page.status).toBe(200);
    expect(page.headers.get("cross-origin-opener-policy")).toBe("same-origin");
    expect(page.headers.get("cross-origin-embedder-policy")).toBe("require-corp");
    expect(await page.text()).toContain('src="./main.ts"');
    const main = await fetch(`${base}/__icicle/editor/main.ts`);
    expect(main.status).toBe(200);
    expect(await main.text()).toContain("startEditor");
  } finally {
    await server.close();
  }
});

test("a cold dev server pre-bundles the Editor page's dependencies, though the page is outside the Project", {
  timeout: 30_000,
}, async () => {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-editor-deps-"));
  try {
    const config = await resolveConfig(
      {
        root: project,
        configFile: false,
        logLevel: "silent",
        cacheDir,
        plugins: [icicle(), editorPage()],
      },
      "serve",
    );
    const { optimized } = await optimizeDeps(config, true);
    expect(Object.keys(optimized)).toEqual(expect.arrayContaining(["preact", "@preact/signals"]));
  } finally {
    await rm(cacheDir, { recursive: true, force: true });
  }
});
