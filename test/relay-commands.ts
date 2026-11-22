/** Browser commands that play an external agent: a dev server with the Relay, its page, and HTTP calls. */
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { type IcicleOptions, icicle } from "@icicle-engine/vite";
import type { Page } from "playwright";
import { createServer, type ViteDevServer } from "vite";
import type { BrowserCommand } from "vitest/node";

/** The directories under `test/` that a dev server can serve. */
export type RelayRoot = "relay-page" | "relay-project";

const dirOf = (root: RelayRoot) => fileURLToPath(new URL(`./${root}`, import.meta.url));
/** One dev server and page per root, so test files on different roots run side by side. */
const open = new Map<RelayRoot, { server: ViteDevServer; page: Page }>();

/** Serves `root` with the icicle plugin, opens it, and waits until it has announced `apps`. */
export const openRelayPage: BrowserCommand<
  [apps: string[], options?: IcicleOptions, root?: RelayRoot]
> = async (ctx, apps, options, root = "relay-page") => {
  await closeRelayPage(ctx, root);
  const server = await createServer({
    root: dirOf(root),
    configFile: false,
    logLevel: "silent",
    plugins: [icicle(options)],
    server: { host: "127.0.0.1", port: 0 },
    // Its own cache: servers for other roots, side by side, would re-bundle a shared one under it.
    cacheDir: await mkdtemp(join(tmpdir(), "icicle-vite-")),
  });
  await server.listen();
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const page = await ctx.context.newPage();
  open.set(root, { server, page });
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
  await open
    .get("relay-page")
    ?.page.evaluate(
      ({ path, text }) =>
        (
          globalThis as unknown as { writeProjectFile(p: string, t: string): Promise<void> }
        ).writeProjectFile(path, text),
      { path, text },
    );
  const root = dirOf("relay-page");
  try {
    return await readFile(join(root, path), "utf8");
  } finally {
    await rm(join(root, path.split("/")[0] as string), { recursive: true, force: true });
  }
};

/** Writes a file under `root` from Node, the way an agent or a code editor would; `null` removes it. */
export const relayWriteFile: BrowserCommand<
  [root: RelayRoot, path: string, text: string | null]
> = (_, root, path, text) =>
  text === null
    ? rm(join(dirOf(root), path), { recursive: true, force: true })
    : writeFile(join(dirOf(root), path), text);

/** The first bytes of the file at `path` under the relay page's root, which it then removes. */
export const takeRelayFile: BrowserCommand<[path: string, bytes: number]> = async (
  _,
  path,
  bytes,
) => {
  const root = dirOf("relay-page");
  try {
    return [...(await readFile(join(root, path))).subarray(0, bytes)];
  } finally {
    await rm(join(root, path.split("/")[0] as string), { recursive: true, force: true });
  }
};

export const closeRelayPage: BrowserCommand<[root?: RelayRoot]> = async (
  _,
  root = "relay-page",
) => {
  const opened = open.get(root);
  open.delete(root);
  await opened?.page.close();
  await opened?.server.close();
  if (opened) await rm(opened.server.config.cacheDir, { recursive: true, force: true });
};
