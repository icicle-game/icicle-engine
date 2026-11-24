import { readFileSync } from "node:fs";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import solid from "@solidjs/vite-plugin";
import {
  createServer,
  normalizePath,
  optimizeDeps,
  type Plugin,
  resolveConfig,
  type ViteDevServer,
} from "vite";
import { afterEach, expect, test } from "vitest";

// The Editor page's modules sit outside the Project, as packages/editor does.
const project = fileURLToPath(new URL("../../../test/editor-project", import.meta.url));
const spikeSrc = normalizePath(fileURLToPath(new URL(".", import.meta.url)));
const game = `${normalizePath(project)}/src/game-project.ts`;
const servers: ViteDevServer[] = [];
afterEach(async () => {
  await Promise.all(servers.splice(0).map((s) => s.close()));
});

async function serve(plugins: (Plugin | Plugin[])[]): Promise<ViteDevServer> {
  const server = await createServer({
    root: project,
    configFile: false,
    logLevel: "silent",
    plugins: [icicle(), ...plugins],
    server: { middlewareMode: true, fs: { allow: [project, spikeSrc] } },
  });
  servers.push(server);
  return server;
}

/** The Solid plugin as the Editor's dev server would add it: on the Editor's own files only. */
const scoped = () =>
  solid({ include: [`${spikeSrc}**/*.tsx`], performanceTracks: false, refresh: false });

test("the scoped Solid plugin compiles the Editor's TSX to Solid DOM code", async () => {
  const server = await serve([scoped()]);
  const out = await server.transformRequest(`/@fs${spikeSrc}counter.tsx`);
  expect(out?.code).toContain("/node_modules/.vite/deps/@solidjs_web.js");
  expect(out?.code).toContain("_$template(");
  expect(out?.code).not.toMatch(/jsxDEV|jsx\(/);
});

test("the scoped Solid plugin leaves the Game module's output unchanged", async () => {
  const plain = await serve([]);
  const without = (await plain.transformRequest(`/@fs${game}`))?.code;
  const solidServer = await serve([scoped()]);
  const withSolid = (await solidServer.transformRequest(`/@fs${game}`))?.code;
  expect(withSolid).toBe(without);
});

test("by default the plugin injects its performance tracks into every page the server serves", async () => {
  const html = readFileSync(`${project}/host.html`, "utf8");
  const unscoped = await serve([solid()]);
  const injected = await unscoped.transformIndexHtml("/host.html", html);
  expect(injected).toContain("solid-performance-tracks");
  const off = await serve([scoped()]);
  expect(await off.transformIndexHtml("/host.html", html)).not.toContain(
    "solid-performance-tracks",
  );
});

test("the plugin adds the `solid` resolve condition to every environment", async () => {
  const server = await serve([scoped()]);
  expect(server.environments.client.config.resolve.conditions).toContain("solid");
});

test("a cold dev server pre-bundles solid-js and @solidjs/web found through a page outside the Project", {
  timeout: 30_000,
}, async () => {
  const cacheDir = await mkdtemp(join(tmpdir(), "solid-spike-deps-"));
  try {
    const config = await resolveConfig(
      {
        root: project,
        configFile: false,
        logLevel: "silent",
        cacheDir,
        plugins: [icicle(), scoped()],
        optimizeDeps: { entries: [`${spikeSrc}page/index.html`] },
        server: { fs: { allow: [project, spikeSrc] } },
      },
      "serve",
    );
    const { optimized } = await optimizeDeps(config, true);
    expect(Object.keys(optimized)).toEqual(expect.arrayContaining(["solid-js", "@solidjs/web"]));
  } finally {
    await rm(cacheDir, { recursive: true, force: true });
  }
});
