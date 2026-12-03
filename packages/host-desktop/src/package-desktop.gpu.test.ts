import { execFile } from "node:child_process";
import { cp, mkdir, mkdtemp, readdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { expect, test } from "vitest";
import { packageDesktop } from "./index.ts";

const template = fileURLToPath(new URL("../../../templates/3d", import.meta.url));
const physicsPile = fileURLToPath(new URL("../../../examples/physics-pile", import.meta.url));

const scratch = () => mkdtemp(join(tmpdir(), "icicle-package-desktop-"));

const minimalEnv = () => ({
  PATH: "/usr/bin:/bin",
  SystemRoot: process.env.SystemRoot,
  ...(process.env.VK_ADD_DRIVER_FILES && {
    VK_ADD_DRIVER_FILES: process.env.VK_ADD_DRIVER_FILES,
  }),
  ...(process.env.VK_DRIVER_FILES && { VK_DRIVER_FILES: process.env.VK_DRIVER_FILES }),
  ...(process.env.VK_ICD_FILENAMES && { VK_ICD_FILENAMES: process.env.VK_ICD_FILENAMES }),
});

const expectedDesktopLib =
  process.platform === "win32"
    ? "icicle_desktop.dll"
    : process.platform === "darwin"
      ? "libicicle_desktop.dylib"
      : "libicicle_desktop.so";

const expectedWebGpuLib =
  process.platform === "win32"
    ? "icicle_webgpu.dll"
    : process.platform === "darwin"
      ? "libicicle_webgpu.dylib"
      : "libicicle_webgpu.so";

const expectedWgpuLib =
  process.platform === "win32"
    ? "wgpu_native.dll"
    : process.platform === "darwin"
      ? "libwgpu_native.dylib"
      : "libwgpu_native.so";

test("a packaged Project compiles into a standalone executable with Baked Data, without runtime/, engine/, node_modules/, or the source folder", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "my game");
  await cp(template, projectDir, { recursive: true });
  // Two versions of a package imported by the Game, plus leftovers from tools/builds.
  const installed = {
    ".": { dependencies: { "@icicle-engine/core": "workspace:^", pad: "1.0.0", core: "1.0.0" } },
    "node_modules/core": { version: "1.0.0", main: "index.js" },
    "node_modules/pad": { dependencies: { core: "2.0.0" }, main: "index.js" },
    "node_modules/pad/node_modules/core": { version: "2.0.0", main: "index.js" },
    "node_modules/unused": {},
    ".icicle": {},
    dist: {},
  };
  for (const [path, json] of Object.entries(installed)) {
    await mkdir(join(projectDir, path), { recursive: true });
    await writeFile(join(projectDir, path, "package.json"), JSON.stringify(json));
  }
  await writeFile(join(projectDir, "node_modules/core/index.js"), 'export default "1.0.0";\n');
  await writeFile(
    join(projectDir, "node_modules/pad/node_modules/core/index.js"),
    'export default "2.0.0";\n',
  );
  await writeFile(
    join(projectDir, "node_modules/pad/index.js"),
    'import core from "core"; export default core;\n',
  );
  const gameFile = join(projectDir, "src/game.ts");
  const originalGame = await readFile(gameFile, "utf8");
  await writeFile(
    gameFile,
    `import directCore from "core";\nimport nestedCore from "pad";\nif (directCore !== "1.0.0" || nestedCore !== "2.0.0") throw new Error(\`bad versions: \${directCore} / \${nestedCore}\`);\n${originalGame}`,
  );

  const { outputDir, launcher, bakedAssets } = await packageDesktop({
    projectDir,
    outDir: join(dir, "out"),
    name: "my-game",
  });
  const expectedExe = process.platform === "win32" ? "my-game.exe" : "my-game";
  expect(launcher).toBe(join(outputDir, expectedExe));
  expect(bakedAssets).toBeGreaterThan(0);
  expect(await readdir(projectDir)).not.toContain("baked");

  const topLevel = (await readdir(outputDir)).sort();
  expect(topLevel).not.toContain("runtime");
  expect(topLevel).not.toContain("engine");
  expect(topLevel).not.toContain("launch.mjs");
  expect(topLevel).not.toContain("my-game.sh");
  expect(topLevel).not.toContain("my-game.cmd");
  expect(topLevel).toEqual(
    [
      expectedExe,
      expectedDesktopLib,
      expectedWebGpuLib,
      expectedWgpuLib,
      "LICENSES",
      "project",
    ].sort(),
  );

  const licenses = (await readdir(join(outputDir, "LICENSES"))).sort();
  expect(licenses).toContain("LICENSE.wgpu-native-APACHE");
  expect(licenses).toContain("LICENSE.wgpu-native-MIT");
  expect(licenses).toContain("GLFW-Zlib.txt");
  expect(licenses).toContain("miniaudio-MIT-0.txt");

  const projectEntries = (await readdir(join(outputDir, "project"))).sort();
  expect(projectEntries).not.toContain(".icicle");
  expect(projectEntries).not.toContain("dist");
  expect(projectEntries).not.toContain("node_modules");
  expect(projectEntries).not.toContain("src");
  expect(projectEntries).toEqual(["baked", "project.icicle"]);
  const bakedManifest = JSON.parse(
    await readFile(join(outputDir, "project", "baked", "manifest.json"), "utf8"),
  );
  expect(Object.keys(bakedManifest.assets).length).toBe(bakedAssets);

  const moved = join(dir, "elsewhere");
  await rename(outputDir, moved);
  await rm(projectDir, { recursive: true });
  const { stdout } = await promisify(execFile)(
    join(moved, expectedExe),
    ["--headless", "--adapter", "software", "--frames", "3", "--dt", "0.1"],
    { cwd: dir, env: minimalEnv() },
  );
  const result = JSON.parse(stdout);
  expect(result).toMatchObject({ ok: true, host: "desktop", adapter: "software", frames: 3 });
  expect(result.presentedFrames).toBe(3);
}, 120_000);

test("a compiled Project with Jolt physics and bundled text runs standalone", async () => {
  const dir = await scratch();
  const { outputDir, launcher } = await packageDesktop({
    projectDir: physicsPile,
    outDir: join(dir, "out"),
    name: "physics-pile",
  });
  const { stdout } = await promisify(execFile)(
    launcher,
    ["--headless", "--adapter", "software", "--frames", "2", "--dt", "0.05"],
    { cwd: outputDir, env: minimalEnv() },
  );
  const result = JSON.parse(stdout);
  expect(result).toMatchObject({ ok: true, host: "desktop", adapter: "software", frames: 2 });
  expect(result.presentedFrames).toBe(2);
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
  const { stdout } = await promisify(execFile)(
    unbaked.launcher,
    ["--headless", "--adapter", "software", "--frames", "2", "--dt", "0.1"],
    { cwd: unbaked.outputDir, env: minimalEnv() },
  );
  expect(JSON.parse(stdout)).toMatchObject({ ok: true, frames: 2, presentedFrames: 2 });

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
