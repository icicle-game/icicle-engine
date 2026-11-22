/** A browser command that serves `physics-page/` as a Project would and reports the page's physics runs. */
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { createServer } from "vite";
import type { BrowserCommand } from "vitest/node";
import type { PhysicsPageRuns } from "./physics-page/main.ts";

const root = fileURLToPath(new URL("./physics-page", import.meta.url));

/** Serves the page from the dev server, opens it, and waits for its runs. */
export const runPhysicsPage: BrowserCommand<[serve: "dev" | "build", isolated: boolean]> = async (
  ctx,
) => {
  const server = await createServer({
    root,
    configFile: false,
    logLevel: "silent",
    plugins: [icicle()],
    server: { host: "127.0.0.1", port: 0 },
  });
  await server.listen();
  const page = await ctx.context.newPage();
  try {
    await page.goto(String(server.resolvedUrls?.local[0]));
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
