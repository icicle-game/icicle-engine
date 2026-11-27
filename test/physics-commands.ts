/** A browser command that serves `physics-page/` as a Project would and reports the page's physics runs. */
import { fileURLToPath } from "node:url";
import type { Optional } from "@icicle-engine/core";
import { icicle } from "@icicle-engine/vite";
import { build, createServer, preview } from "vite";
import type { BrowserCommand } from "vitest/node";
import type { PhysicsPageRuns } from "./physics-page/main.ts";

const root = fileURLToPath(new URL("./physics-page", import.meta.url));
/** The page's production build into `physics-page/dist`, once per test run. */
let built: Optional<Promise<unknown>>;

/**
 * Starts a server for the page: the dev server, or a preview of the production build, sent with
 * the Content Security Policy `csp` when given.
 */
async function serve(how: "dev" | "build", isolated: boolean, csp?: string) {
  if (how === "dev") {
    const server = await createServer({
      root,
      configFile: false,
      logLevel: "silent",
      plugins: [icicle()],
      server: { host: "127.0.0.1", port: 0 },
    });
    await server.listen();
    return { url: String(server.resolvedUrls?.local[0]), close: () => server.close() };
  }
  built ??= build({ root, configFile: false, logLevel: "silent", plugins: [icicle()] });
  await built;
  const server = await preview({
    root,
    configFile: false,
    logLevel: "silent",
    // Without the icicle plugin, the preview sends no cross-origin isolation headers.
    plugins: isolated ? [icicle()] : [],
    preview: {
      host: "127.0.0.1",
      port: 0,
      ...(csp && { headers: { "Content-Security-Policy": csp } }),
    },
  });
  return { url: String(server.resolvedUrls?.local[0]), close: () => server.close() };
}

/** Serves the page, opens it, and waits for its runs. */
export const runPhysicsPage: BrowserCommand<
  [how: "dev" | "build", isolated: boolean, csp?: string]
> = async (ctx, how, isolated, csp) => {
  const server = await serve(how, isolated, csp);
  const page = await ctx.context.newPage();
  try {
    await page.goto(server.url);
    const runs = await page.waitForFunction(
      () => (globalThis as { physicsRuns?: PhysicsPageRuns | { error: string } }).physicsRuns,
      undefined,
      { timeout: 170_000 },
    );
    const value = (await runs.jsonValue()) as PhysicsPageRuns | { error: string };
    if ("error" in value) throw new Error(`The physics page failed: ${value.error}`);
    return value;
  } finally {
    await page.close();
    await server.close();
  }
};
