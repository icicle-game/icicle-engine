import { execFile } from "node:child_process";
import { existsSync } from "node:fs";
import {
  chmod,
  copyFile,
  cp,
  mkdir,
  mkdtemp,
  readdir,
  realpath,
  rm,
  writeFile,
} from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { IcicleError, type Optional, projectManifestFile } from "@icicle-engine/core";
import { bake, engineTsconfig, openProject } from "@icicle-engine/host-node";
import { resolveNativeAddonPath } from "./native-addon.ts";

const execFileAsync = promisify(execFile);

export interface PackageDesktopOptions {
  readonly projectDir: string;
  readonly outDir: string;
  /** The Project directory's name by default. */
  readonly name?: Optional<string>;
  /** Bakes Assets into the packaged Project's `baked/` directory; true by default. */
  readonly bake?: Optional<boolean>;
}

export interface PackagedDesktop {
  /** `<outDir>/<name>-<platform>-<arch>`, which runs wherever it is moved to. */
  readonly outputDir: string;
  /** The compiled standalone desktop executable; takes the flags of `icicle desktop`. */
  readonly launcher: string;
  /** Baked Assets written into the packaged Project; 0 when baking was skipped. */
  readonly bakedAssets: number;
}

const packages = fileURLToPath(new URL("../../", import.meta.url));
/** What a Project holds that the Editor, a package manager or a build left. */
const leftovers = new Set([
  ".git",
  ".icicle",
  "baked",
  "dist",
  "node_modules",
  "package.json",
  "bun.lock",
  "tsconfig.json",
]);

const desktopAddonLibrary =
  process.platform === "win32"
    ? "icicle_desktop.dll"
    : process.platform === "darwin"
      ? "libicicle_desktop.dylib"
      : "libicicle_desktop.so";

const webgpuAddonLibrary =
  process.platform === "win32"
    ? "icicle_webgpu.dll"
    : process.platform === "darwin"
      ? "libicicle_webgpu.dylib"
      : "libicicle_webgpu.so";

const wgpuNativeLibrary =
  process.platform === "win32"
    ? "wgpu_native.dll"
    : process.platform === "darwin"
      ? "libwgpu_native.dylib"
      : "libwgpu_native.so";

/** The directory the package in `dir` imports `name` from; undefined when it is not installed. */
async function installed(name: string, dir: string): Promise<Optional<string>> {
  for (let at = dir; ; at = dirname(at)) {
    const found = join(at, "node_modules", name);
    if (existsSync(found)) return realpath(found);
    if (dirname(at) === at) return undefined;
  }
}

/** Collects runtime WASM modules and bundled fonts to embed into the compiled executable. */
async function collectEmbeddedAssets(): Promise<string[]> {
  const files: string[] = [];
  const addIfPresent = (file: string) => {
    if (existsSync(file)) files.push(file);
  };
  addIfPresent(join(packages, "importers", "wasm", "icicle-import.wasm"));
  addIfPresent(join(packages, "text", "wasm", "icicle-text.wasm"));
  const fontsDir = join(packages, "text", "fonts");
  if (existsSync(fontsDir)) {
    for (const entry of (await readdir(fontsDir)).sort()) {
      if (/\.(ttf|otf)$/i.test(entry)) files.push(join(fontsDir, entry));
    }
  }
  const joltDir = await installed("jolt-physics", join(packages, "physics-jolt"));
  if (joltDir) addIfPresent(join(joltDir, "dist", "jolt-physics.wasm.wasm"));
  return files;
}

/** Copies third-party native library and runtime licenses into `<outputDir>/LICENSES`. */
async function copyLicenses(to: string): Promise<void> {
  await mkdir(to, { recursive: true });
  const webgpuNative = join(packages, "webgpu-node", "native");
  for (const file of await readdir(webgpuNative)) {
    if (file.startsWith("LICENSE")) await copyFile(join(webgpuNative, file), join(to, file));
  }
  const desktopLicenses = join(packages, "host-desktop", "LICENSES");
  if (existsSync(desktopLicenses)) {
    for (const file of await readdir(desktopLicenses)) {
      await copyFile(join(desktopLicenses, file), join(to, file));
    }
  }
  const runtimeHome = dirname(process.execPath);
  const bunLicense = [runtimeHome, dirname(runtimeHome)]
    .map((dir) => join(dir, "LICENSE"))
    .find(existsSync);
  if (bunLicense) await copyFile(bunLicense, join(to, "LICENSE.bun"));
}

/** Compiles the Project's Game entry and engine runtime into a single standalone executable. */
async function compileExecutable(gameEntry: string, outfile: string): Promise<void> {
  const compileDir = await mkdtemp(join(tmpdir(), "icicle-compile-desktop-"));
  try {
    const tsconfigPath = join(compileDir, "tsconfig.json");
    const entryPath = join(compileDir, "entry.ts");
    await writeFile(tsconfigPath, engineTsconfig());
    const gameSpecifier = JSON.stringify(gameEntry.replaceAll("\\", "/"));
    await writeFile(
      entryPath,
      `import { dirname, join } from "node:path";
import { runCompiledDesktop } from "@icicle-engine/host-desktop";
import game from ${gameSpecifier};

process.exitCode = await runCompiledDesktop(
  game,
  join(dirname(process.execPath), "project"),
  process.argv.slice(2),
);
`,
    );
    const assetFlags = (await collectEmbeddedAssets()).flatMap((file) => ["--asset", file]);
    const args = [
      "build",
      "--compile",
      "--compile-executable-path",
      process.execPath,
      "--no-compile-autoload-dotenv",
      "--no-compile-autoload-bunfig",
      "--tsconfig-override",
      tsconfigPath,
      ...assetFlags,
      "--outfile",
      outfile,
      entryPath,
    ];
    try {
      await execFileAsync(process.execPath, args, { maxBuffer: 16 * 1024 * 1024 });
    } catch (e) {
      const err = e as { stderr?: string; stdout?: string; message?: string };
      const detail = (err.stderr || err.stdout || err.message || String(e)).trim();
      throw new IcicleError(
        "icicle.build_failed",
        `Failed to compile desktop executable: ${detail}`,
      );
    }
  } finally {
    await rm(compileDir, { recursive: true, force: true });
  }
}

const containsPath = (parent: string, child: string) =>
  child === parent || child.startsWith(`${parent}${sep}`);

/**
 * Packages the Project for the system this runs on into a self-contained folder with a single
 * compiled standalone executable, its sibling native shared libraries, licenses, and `project/`
 * data (Baked Data by default) — requiring no external Bun runtime, engine source tree, or
 * `node_modules`.
 */
export async function packageDesktop(options: PackageDesktopOptions): Promise<PackagedDesktop> {
  const projectDir = resolve(options.projectDir);
  const opened = await openProject(projectDir, { baked: false });
  if (!opened) {
    throw new IcicleError("icicle.invalid_input", `"${projectDir}" is not a Project.`);
  }
  const gameEntry = resolve(projectDir, await opened.game());
  if (!existsSync(gameEntry)) {
    throw new IcicleError("icicle.invalid_input", `Game entry "${gameEntry}" does not exist.`);
  }
  const desktopLib = resolveNativeAddonPath();
  if (!existsSync(desktopLib)) {
    throw new IcicleError("icicle.bad_state", "The native addon is not built.", {
      hint: "Build it with: bun run --cwd packages/host-desktop build:native",
    });
  }
  const webgpuBuild = join(packages, "webgpu-node", "native", "build");
  for (const file of [webgpuAddonLibrary, wgpuNativeLibrary]) {
    if (!existsSync(join(webgpuBuild, file))) {
      throw new IcicleError(
        "icicle.bad_state",
        `The WebGPU addon artifact "${file}" is not built.`,
        {
          hint: "Build it with: bun run --cwd packages/webgpu-node build:native",
        },
      );
    }
  }

  const name = options.name ?? basename(projectDir);
  const outRoot = resolve(options.outDir);
  const outputDir = resolve(outRoot, `${name}-${process.platform}-${process.arch}`);
  if (containsPath(outputDir, projectDir)) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Output directory "${outputDir}" cannot contain the Project directory.`,
    );
  }
  const projectOut = join(outputDir, "project");
  const launcher = join(outputDir, process.platform === "win32" ? `${name}.exe` : name);
  const hadOutRoot = existsSync(outRoot);
  const shouldBake = options.bake ?? true;
  let bakedAssets = 0;

  try {
    // What an earlier run left there could be in the new package's way.
    await rm(outputDir, { recursive: true, force: true });
    await mkdir(projectOut, { recursive: true });

    if (shouldBake) {
      const result = await bake(projectDir, { out: projectOut });
      if (result.problems.length > 0) {
        throw new IcicleError("icicle.invalid_input", result.problems.join("\n"));
      }
      bakedAssets = result.assets;
      await copyFile(join(projectDir, projectManifestFile), join(projectOut, projectManifestFile));
    } else {
      for (const entry of await readdir(projectDir)) {
        if (leftovers.has(entry)) continue;
        const source = join(projectDir, entry);
        // Skip an output root inside the Project (such as <projectDir>/release) to avoid recursion.
        if (containsPath(source, outputDir)) continue;
        await cp(source, join(projectOut, entry), { recursive: true });
      }
    }

    await copyFile(desktopLib, join(outputDir, desktopAddonLibrary));
    await copyFile(join(webgpuBuild, webgpuAddonLibrary), join(outputDir, webgpuAddonLibrary));
    await copyFile(join(webgpuBuild, wgpuNativeLibrary), join(outputDir, wgpuNativeLibrary));
    await copyLicenses(join(outputDir, "LICENSES"));
    await compileExecutable(gameEntry, launcher);
    if (process.platform !== "win32") await chmod(launcher, 0o755);

    return { outputDir, launcher, bakedAssets };
  } catch (e) {
    await rm(outputDir, { recursive: true, force: true }).catch(() => {});
    if (!hadOutRoot) {
      const remaining = await readdir(outRoot).catch(() => undefined);
      if (remaining?.length === 0) {
        await rm(outRoot, { recursive: true, force: true }).catch(() => {});
      }
    }
    throw e;
  }
}
