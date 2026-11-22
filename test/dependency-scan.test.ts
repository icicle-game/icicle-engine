import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { icicle } from "@icicle-engine/vite";
import { optimizeDeps, resolveConfig } from "vite";
import { expect, test } from "vitest";

/** The dependencies a cold dev server for `root` pre-bundles before any page asks for a module. */
async function prebundled(root: string): Promise<string[]> {
  const cacheDir = await mkdtemp(join(tmpdir(), "icicle-deps-"));
  try {
    const config = await resolveConfig(
      {
        root: fileURLToPath(new URL(root, import.meta.url)),
        configFile: false,
        logLevel: "silent",
        cacheDir,
        plugins: [icicle()],
      },
      "serve",
    );
    return Object.keys((await optimizeDeps(config, true)).optimized);
  } finally {
    await rm(cacheDir, { recursive: true, force: true });
  }
}

test("a cold dev server pre-bundles what the Games a page mounts by literal URL import", {
  timeout: 30_000,
}, async () => {
  // relay-page mounts game-render.ts, which imports @icicle-engine/render, which imports wesl.
  expect(await prebundled("./relay-page")).toContain("wesl");
});

test("a cold dev server pre-bundles what the Project Manifest's Game imports", {
  timeout: 30_000,
}, async () => {
  expect(await prebundled("./project-page")).toContain("wesl");
});
