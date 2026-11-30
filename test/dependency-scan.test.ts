import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, relative } from "node:path";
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
        root,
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

const dirOf = (name: string) => fileURLToPath(new URL(`./${name}`, import.meta.url));

test("a cold dev server pre-bundles what the Games a page mounts by literal URL import", {
  timeout: 30_000,
}, async () => {
  // relay-page mounts game-render.ts, which imports @icicle-engine/render, which imports wesl.
  expect(await prebundled(dirOf("relay-page"))).toContain("wesl");
});

test("a cold dev server pre-bundles what the Project Manifest's Game imports", {
  timeout: 30_000,
}, async () => {
  expect(await prebundled(dirOf("project-page"))).toContain("wesl");
});

test("a cold dev server pre-bundles what the Project Manifest's Game imports when the Project has no page of its own", {
  timeout: 30_000,
}, async () => {
  // Like a Project the Editor opens: its page comes from elsewhere.
  const root = await mkdtemp(join(tmpdir(), "icicle-project-"));
  try {
    const game = relative(join(root, "src"), join(dirOf("project-page"), "src/game-drift.ts"));
    await mkdir(join(root, "src"));
    await writeFile(join(root, "src/game.ts"), `export { default } from "${game}";\n`);
    await writeFile(
      join(root, "project.icicle"),
      'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "assets"\ncode = "src"\n',
    );
    expect(await prebundled(root)).toContain("wesl");
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
