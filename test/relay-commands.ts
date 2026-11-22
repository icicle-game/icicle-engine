/** Browser commands that play an external agent: a dev server with the Relay, its page, and HTTP calls. */
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { createServer, type ViteDevServer } from "vite";
import type { BrowserCommand } from "vitest/node";

let server: ViteDevServer | undefined;

/** Serves `relay-page/` with the icicle plugin, opens it, and waits until it has announced `apps`. */
export const openRelayPage: BrowserCommand<[apps: string[]]> = async (ctx, apps) => {
  server = await createServer({
    root: fileURLToPath(new URL("./relay-page", import.meta.url)),
    configFile: false,
    logLevel: "silent",
    plugins: [icicle()],
    server: { host: "127.0.0.1", port: 0 },
  });
  await server.listen();
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const page = await ctx.context.newPage();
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

export const closeRelayPage: BrowserCommand<[]> = async () => {
  await server?.close();
  server = undefined;
};
