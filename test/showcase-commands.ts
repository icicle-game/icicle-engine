/** Browser commands that serve `examples/showcase` and drive it from Node, as an agent outside the browser would. */
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable } from "@icicle-engine/core";
import { bake } from "@icicle-engine/host-node";
import { decode } from "fast-png";
import { build, createServer, preview } from "vite";
import type { BrowserCommand } from "vitest/node";

const repo = fileURLToPath(new URL("..", import.meta.url));
const root = join(repo, "examples/showcase");
const bin = join(repo, "packages/cli/src/bin.ts");

/** `icicle rpc --url <url> <method> [params]` in its own process: its exit code and printed JSON. */
async function rpc(url: string, method: string, params: object = {}) {
  const child = spawn(process.execPath, [bin, "rpc", "--url", url, method, JSON.stringify(params)]);
  let stdout = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  return { code, out: JSON.parse(stdout) as Record<string, unknown> };
}

/** How many distinct colors a PNG has. */
const colors = (png: Uint8Array) => {
  const { data, channels } = decode(png);
  const seen = new Set<string>();
  for (let i = 0; i < data.length; i += channels) seen.add(data.slice(i, i + 3).join());
  return seen.size;
};

/**
 * Starts the showcase's dev server from its own Vite config, as `pnpm --filter
 * @icicle-engine/example-showcase dev` does, opens its page, and once its App runs calls
 * `app.info`, `app.pause`, `world.mutate_components` and, once the App redrew the edit,
 * `render.screenshot` through the Relay.
 * Returns each call's exit code and result, and the colors of the file the screenshot wrote.
 */
export const driveShowcaseDev: BrowserCommand<[]> = async (ctx) => {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-vite-"));
  const server = await createServer({
    root,
    configFile: join(root, "vite.config.ts"),
    cacheDir,
    logLevel: "silent",
    server: { host: "127.0.0.1", port: 0, forwardConsole: false },
  });
  await server.listen();
  const base = String(server.resolvedUrls?.local[0]).replace(/\/$/, "");
  const page = await ctx.context.newPage();
  try {
    await page.goto(`${base}/`);
    await page.waitForFunction(() => document.querySelector("#status")?.textContent, undefined, {
      timeout: 60_000,
    });
    const url = `${base}/__icicle/rpc`;
    // The real-time Driver does not wait for Assets: wait until every MeshRenderer is resident.
    const counter = async (name: string) =>
      ((await rpc(url, "perf.read", { names: [name] })).out.counters as Record<string, number>)[
        name
      ] as number;
    for (let tries = 0; tries < 120 && (await counter("icicle.render.instances")) < 8; tries++) {
      await new Promise((resolve) => setTimeout(resolve, 500));
    }
    const info = await rpc(url, "app.info");
    const pause = await rpc(url, "app.pause");
    const frames = await counter("icicle.render.frames");
    const mutate = await rpc(url, "world.mutate_components", {
      entity: "mascot",
      components: { "icicle.Transform": { translation: [0.2, 0.5, 0.4] } },
    });
    // The paused App redraws the edit at its next frame.
    for (let tries = 0; tries < 100 && (await counter("icicle.render.frames")) <= frames; tries++) {
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
    const shot = await rpc(url, "render.screenshot", { name: "browser" });
    const file = join(root, String(shot.out.path));
    const written = colors(await readFile(file));
    await rm(file);
    return { status: await page.textContent("#status"), info, pause, mutate, shot, written };
  } finally {
    await page.close();
    await server.close();
    await rm(cacheDir, { recursive: true, force: true });
  }
};

/**
 * Builds the showcase with `vite build` and `icicle bake`, as its build script does, serves the
 * output from a plain static server that sends
 * the cross-origin isolation headers, and returns the page's status line, once its App has its
 * Assets resident, and how many colors its canvas shows.
 */
export const runShowcaseBuild: BrowserCommand<[]> = async (ctx) => {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-vite-"));
  const config = {
    root,
    configFile: join(root, "vite.config.ts"),
    cacheDir,
    logLevel: "silent",
    build: { outDir: join(cacheDir, "dist") },
  } as const;
  await build(config);
  const { problems } = await bake(root, { out: config.build.outDir });
  if (problems.length > 0) throw new Error(`The bake failed: ${problems.join(" ")}`);
  const server = await preview({
    ...config,
    // No icicle plugin: only what any static host can send.
    configFile: false,
    preview: {
      host: "127.0.0.1",
      port: 0,
      headers: {
        "Cross-Origin-Opener-Policy": "same-origin",
        "Cross-Origin-Embedder-Policy": "require-corp",
      },
    },
  });
  const page = await ctx.context.newPage();
  try {
    await page.goto(String(server.resolvedUrls?.local[0]));
    await page.bringToFront();
    // The page's status line reports the App's own counts once its Assets are resident.
    await page
      .waitForFunction(
        () => /8 instances/.test(document.querySelector("#status")?.textContent ?? ""),
        undefined,
        {
          timeout: 90_000,
        },
      )
      .catch(() => {});
    const status = await page.textContent("#status");
    let canvas = 0;
    for (let tries = 0; tries < 10 && canvas < 100; tries++) {
      await page.waitForTimeout(1000);
      canvas = colors(await page.locator("#view").screenshot());
    }
    return { status, canvas };
  } finally {
    await page.close();
    await server.close();
    await rm(cacheDir, { recursive: true, force: true });
  }
};
