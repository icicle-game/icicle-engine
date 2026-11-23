import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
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

test("the Game and Editor resolve the same Core when the Project has its own copy", async () => {
  const external = await mkdtemp(join(tmpdir(), "icicle-editor-project-"));
  try {
    const core = join(external, "node_modules", "@icicle-engine", "core");
    const game = join(external, "game.ts");
    await mkdir(core, { recursive: true });
    await writeFile(join(core, "package.json"), '{"exports":"./index.ts"}');
    await writeFile(join(core, "index.ts"), 'export const ComponentKind = "another copy";');
    await writeFile(game, 'export { ComponentKind } from "@icicle-engine/core";');
    const server = await serveProject(external);
    try {
      const resolver = server.environments.client.pluginContainer;
      const id = "@icicle-engine/core";
      const editor = fileURLToPath(new URL("./page/main.ts", import.meta.url));
      const fromEditor = await resolver.resolveId(id, editor);
      const fromGame = await resolver.resolveId(id, game);
      expect(fromEditor).not.toBeNull();
      expect(fromGame?.id).toBe(fromEditor?.id);
    } finally {
      await server.close();
    }
  } finally {
    await rm(external, { recursive: true, force: true });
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
