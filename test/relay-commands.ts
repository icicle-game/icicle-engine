/** Browser commands that play an external agent: a dev server with the Relay, its page, and HTTP calls. */
import { readFile, rm } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { type IcicleOptions, icicle } from "@icicle-engine/vite";
import type { Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { BrowserCommand } from "vitest/node";

const root = fileURLToPath(new URL("./relay-page", import.meta.url));
let server: ViteDevServer | undefined;
let page: Page | undefined;

/** Serves `relay-page/` with the icicle plugin, opens it, and waits until it has announced `apps`. */
export const openRelayPage: BrowserCommand<[apps: string[], options?: IcicleOptions]> = async (
  ctx,
  apps,
  options,
) => {
  await closeRelayPage(ctx);
  server = await createServer({
    root,
    configFile: false,
    logLevel: "silent",
    plugins: [icicle(options)],
    server: { host: "127.0.0.1", port: 0 },
  });
  await server.listen();
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  page = await ctx.context.newPage();
  await page.goto(`${base}/`);
  for (let tries = 0; ; tries++) {
    const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
    if (apps.every((a) => listed.some((l) => l.appId === a))) return base;
    if (tries === 100)
      throw new Error(`The page announced ${JSON.stringify(listed)}, not ${apps}.`);
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
};

/** POSTs one JSON-RPC message from Node, the way an agent outside the browser would. */
export const relayCall: BrowserCommand<[url: string, message: object]> = async (
  _,
  url,
  message,
) => {
  const response = await fetch(url, { method: "POST", body: JSON.stringify(message) });
  return { status: response.status, body: await response.json() };
};

/** Has the page write `text` to `path` under the Project root, and returns what landed on disk. */
export const relayPageWrite: BrowserCommand<[path: string, text: string]> = async (
  _,
  path,
  text,
) => {
  await page?.evaluate(
    ({ path, text }) =>
      (
        globalThis as unknown as { writeProjectFile(p: string, t: string): Promise<void> }
      ).writeProjectFile(path, text),
    { path, text },
  );
  try {
    return await readFile(join(root, path), "utf8");
  } finally {
    await rm(join(root, path.split("/")[0] as string), { recursive: true, force: true });
  }
};

export const closeRelayPage: BrowserCommand<[]> = async () => {
  await page?.close();
  page = undefined;
  await server?.close();
  server = undefined;
};
