import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { resolveConfig } from "vite";
import { expect, test } from "vitest";
import { icicle } from "./index.ts";

test("the dev server serves jolt-physics as it is, not pre-bundled, so it finds its Wasm and pthread script beside itself", async () => {
  const config = await resolveConfig({ configFile: false, plugins: [icicle()] }, "serve");
  expect(config.optimizeDeps.exclude).toContain("jolt-physics");
});

const root = fileURLToPath(new URL(".", import.meta.url));

test("the dev server does not watch .icicle, so writing the Import Cache sets off no file change", async () => {
  const config = await resolveConfig({ root, configFile: false, plugins: [icicle()] }, "serve");
  expect(config.server.watch?.ignored).toContain("**/.icicle/**");
});

test("each Project root keeps its own pre-bundled dependencies under .icicle, so dev servers for two roots in one repository do not replace each other's, and a Project without dependencies gets no node_modules", async () => {
  const config = await resolveConfig({ root, configFile: false, plugins: [icicle()] }, "serve");
  expect(config.cacheDir).toBe(join(root, ".icicle", "vite"));
});

test("a cacheDir the config gives stays as it is", async () => {
  const cacheDir = join(tmpdir(), "icicle-cache");
  const config = await resolveConfig(
    { root, cacheDir, configFile: false, plugins: [icicle()] },
    "serve",
  );
  expect(config.cacheDir).toBe(cacheDir);
});
