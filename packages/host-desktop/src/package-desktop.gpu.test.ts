import { execFile } from "node:child_process";
import { cp, mkdir, mkdtemp, readdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { expect, test } from "vitest";
import { packageDesktop } from "./index.ts";

const template = fileURLToPath(new URL("../../../templates/3d", import.meta.url));

const scratch = () => mkdtemp(join(tmpdir(), "icicle-package-desktop-"));

test("a packaged Project renders with Baked Data, without the repository, an installed runtime or the folder it was packaged into", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "my game");
  await cp(template, projectDir, { recursive: true });
  // Two versions of a package of which the Project names one, a package it does not name, and
  // what builds left.
  const installed = {
    ".": { dependencies: { "@icicle-engine/core": "workspace:^", pad: "1.0.0", core: "1.0.0" } },
    "node_modules/core": { version: "1.0.0" },
    "node_modules/pad": { dependencies: { core: "2.0.0" } },
    "node_modules/pad/node_modules/core": { version: "2.0.0" },
    "node_modules/unused": {},
    ".icicle": {},
    dist: {},
  };
  for (const [path, json] of Object.entries(installed)) {
    await mkdir(join(projectDir, path), { recursive: true });
    await writeFile(join(projectDir, path, "package.json"), JSON.stringify(json));
  }

  const { outputDir, launcher, bakedAssets } = await packageDesktop({
    projectDir,
    outDir: join(dir, "out"),
    name: "my-game",
  });
  expect(bakedAssets).toBeGreaterThan(0);
  expect(await readdir(projectDir)).not.toContain("baked");
  expect(await readdir(join(outputDir, "project"))).not.toContain(".icicle");
  expect(await readdir(join(outputDir, "project"))).not.toContain("dist");
  const bakedManifest = JSON.parse(
    await readFile(join(outputDir, "project", "baked", "manifest.json"), "utf8"),
  );
  expect(Object.keys(bakedManifest.assets).length).toBe(bakedAssets);
  expect((await readdir(join(outputDir, "project", "node_modules"))).sort()).toEqual([
    "core",
    "pad",
  ]);
  const version = (from: string) =>
    createRequire(join(outputDir, "project", from))("core/package.json").version;
  expect(version("src/game.ts")).toBe("1.0.0");
  expect(version("node_modules/pad/package.json")).toBe("2.0.0");
  const webgpuNative = join(outputDir, "engine", "packages", "webgpu-node", "native");
  expect((await readdir(webgpuNative)).filter((f) => f.startsWith("LICENSE")).sort()).toEqual([
    "LICENSE.wgpu-native-APACHE",
    "LICENSE.wgpu-native-MIT",
  ]);
  const expectedAddon =
    process.platform === "win32"
      ? "icicle_webgpu.dll"
      : process.platform === "darwin"
        ? "libicicle_webgpu.dylib"
        : "libicicle_webgpu.so";
  const expectedLib =
    process.platform === "win32"
      ? "wgpu_native.dll"
      : process.platform === "darwin"
        ? "libwgpu_native.dylib"
        : "libwgpu_native.so";
  expect((await readdir(join(webgpuNative, "build"))).sort()).toEqual(
    [expectedAddon, expectedLib].sort(),
  );

  const moved = join(dir, "elsewhere");
  await rename(outputDir, moved);
  await rm(projectDir, { recursive: true });
  const { stdout } = await promisify(execFile)(
    join(moved, launcher.slice(outputDir.length + 1)),
    ["--headless", "--adapter", "software", "--frames", "3", "--dt", "0.1"],
    {
      cwd: dir,
      env: {
        PATH: "/usr/bin:/bin",
        SystemRoot: process.env.SystemRoot,
        ...(process.env.VK_ADD_DRIVER_FILES && {
          VK_ADD_DRIVER_FILES: process.env.VK_ADD_DRIVER_FILES,
        }),
        ...(process.env.VK_DRIVER_FILES && { VK_DRIVER_FILES: process.env.VK_DRIVER_FILES }),
        ...(process.env.VK_ICD_FILENAMES && { VK_ICD_FILENAMES: process.env.VK_ICD_FILENAMES }),
      },
    },
  );
  const result = JSON.parse(stdout);
  expect(result).toMatchObject({ ok: true, host: "desktop", adapter: "software", frames: 3 });
  expect(result.presentedFrames).toBe(3);
}, 120_000);

test("packageDesktop skips baking when bake is false and rejects broken asset references cleanly", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "demo");
  await cp(template, projectDir, { recursive: true });

  const unbaked = await packageDesktop({
    projectDir,
    outDir: join(dir, "out-unbaked"),
    name: "demo",
    bake: false,
  });
  expect(unbaked.bakedAssets).toBe(0);
  expect(await readdir(join(unbaked.outputDir, "project"))).not.toContain("baked");

  const sceneFile = join(projectDir, "assets", "scenes", "main.scene");
  const scene = await readFile(sceneFile, "utf8");
  await writeFile(sceneFile, scene.replace("w97938tygd", "missing000"));

  const failedOut = join(dir, "out-broken");
  await expect(packageDesktop({ projectDir, outDir: failedOut, name: "broken" })).rejects.toThrow(
    /missing000/,
  );
  await expect(readdir(failedOut)).rejects.toThrow();
}, 120_000);

test("a directory that is no Project is not packaged", async () => {
  const dir = await scratch();
  await expect(packageDesktop({ projectDir: dir, outDir: join(dir, "out") })).rejects.toThrow();
  expect(await readdir(dir)).toEqual([]);
});
