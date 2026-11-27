/** Browser commands that play an external agent: a dev server with the Relay, its page, and HTTP calls. */
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
import { type IcicleOptions, icicle } from "@icicle-engine/vite";
import { Client } from "@modelcontextprotocol/client";
import { StdioClientTransport } from "@modelcontextprotocol/client/stdio";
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
    // A cold start every time: nothing pre-bundled yet.
    cacheDir: await mkdtemp(join(tmpdir(), "icicle-vite-")),
  });
  await server.listen();
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const page = await ctx.context.newPage();
  open.set(root, { server, page });
  // The page mounts its Apps one after another, each compiled cold: seconds of CPU time apiece,
  // so it waits for them however long that takes, unless a mount fails.
  let failed: Optional<Error>;
  page.on("pageerror", (e) => {
    failed ??= e;
  });
  await page.goto(`${base}/`);
  for (;;) {
    const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
    if (apps.every((a) => listed.some((l) => l.appId === a))) return base;
    if (failed)
      throw new Error(
        `The page announced ${JSON.stringify(listed)}, not ${apps}: ${failed.message}`,
      );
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

/** What the Relay at `base` lists at `GET /__icicle/apps`. */
export const relayApps: BrowserCommand<[base: string]> = async (_, base) =>
  (await fetch(`${base}/__icicle/apps`)).json();

/**
 * Starts `icicle-mcp --url <url> ...flags` in the relay page's root, as an MCP client would, calls
 * the tools in order, and returns their results.
 */
export const relayMcp: BrowserCommand<
  [url: string, calls: { name: string; arguments: Record<string, unknown> }[], flags?: string[]]
> = async (_, url, calls, flags = []) => {
  const client = new Client({ name: "relay-test", version: "0.0.0" });
  const bin = fileURLToPath(new URL("../packages/mcp/src/bin.ts", import.meta.url));
  const cwd = dirOf("relay-page");
  const args = [bin, "--url", url, ...flags];
  await client.connect(new StdioClientTransport({ command: process.execPath, args, cwd }));
  try {
    const results = [];
    for (const call of calls) results.push(await client.callTool(call));
    return results;
  } finally {
    await client.close();
  }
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

/**
 * Writes a file under `root` from Node, the way an agent or a code editor would, its text in the
 * encoding given (UTF-8 by default); `null` removes it.
 */
export const relayWriteFile: BrowserCommand<
  [root: RelayRoot, path: string, text: Nullable<string>, encoding?: "base64"]
> = (_, root, path, text, encoding) =>
  text === null
    ? rm(join(dirOf(root), path), { recursive: true, force: true })
    : writeFile(join(dirOf(root), path), text, encoding ?? "utf8");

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
