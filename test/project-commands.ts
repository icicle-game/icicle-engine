/** A browser command that serves `project-page/`, a Project, and reports its Edit App's run. */
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable } from "@icicle-engine/core";
import { bake } from "@icicle-engine/host-node";
import { icicle } from "@icicle-engine/vite";
import { build, createServer, preview, type ResolvedServerUrls } from "vite";
import type { BrowserCommand } from "vitest/node";
import type { ProjectRun } from "./project-page/main.ts";

const root = fileURLToPath(new URL("./project-page", import.meta.url));

/**
 * Starts a server for the Project, with a cache and build of its own: a cold dev server, or a
 * static server of a production build and its bake with cross-origin isolation headers, and the
 * Content Security Policy `csp` when given.
 */
async function serve(how: "dev" | "build", csp?: string) {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-vite-"));
  const outDir = join(cacheDir, "dist");
  const config = {
    root,
    cacheDir,
    configFile: false,
    logLevel: "silent",
    build: { outDir },
  } as const;
  let server: { resolvedUrls: Nullable<ResolvedServerUrls>; close(): Promise<void> };
  if (how === "dev") {
    const dev = await createServer({
      ...config,
      plugins: [icicle()],
      server: { host: "127.0.0.1", port: 0 },
    });
    server = await dev.listen();
  } else {
    await build({ ...config, plugins: [icicle()] });
    const { problems } = await bake(root, { out: outDir });
    if (problems.length > 0) throw new Error(`The bake failed: ${problems.join(" ")}`);
    // No icicle plugin: a plain static server, sending the headers its host must add.
    server = await preview({
      ...config,
      preview: {
        host: "127.0.0.1",
        port: 0,
        headers: {
          "Cross-Origin-Opener-Policy": "same-origin",
          "Cross-Origin-Embedder-Policy": "require-corp",
          ...(csp && { "Content-Security-Policy": csp }),
        },
      },
    });
  }
  return {
    url: String(server.resolvedUrls?.local[0]),
    async close() {
      await server.close();
      await rm(cacheDir, { recursive: true, force: true });
    },
  };
}

/** Serves the Project, opens its page, and waits for its run. */
export const runProjectPage: BrowserCommand<[how: "dev" | "build", csp?: string]> = async (
  ctx,
  how,
  csp,
) => {
  const server = await serve(how, csp);
  const page = await ctx.context.newPage();
  try {
    await page.goto(server.url);
    const run = await page.waitForFunction(
      () => (globalThis as { projectRun?: ProjectRun | { error: string } }).projectRun,
      undefined,
      // Within the test's own timeout, so a page that never reports fails with this error.
      { timeout: 170_000 },
    );
    const value = (await run.jsonValue()) as ProjectRun | { error: string };
    if ("error" in value) throw new Error(`The project page failed: ${value.error}`);
    return value;
  } finally {
    await page.close();
    await server.close();
  }
};
