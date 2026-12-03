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
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { IcicleError, type Optional, projectManifestFile } from "@icicle-engine/core";
import {
  containsPath,
  engineTsconfig,
  webGpuNativeArtifacts,
  withPublishTarget,
} from "@icicle-engine/host-node";
import { bundledTextAssetUrls } from "@icicle-engine/text";
import { desktopNativeArtifacts } from "./native-addon.ts";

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

/** The directory the package in `dir` imports `name` from; undefined when it is not installed. */
async function installed(name: string, dir: string): Promise<Optional<string>> {
  for (let at = dir; ; at = dirname(at)) {
    const found = join(at, "node_modules", name);
    if (existsSync(found)) return realpath(found);
    if (dirname(at) === at) return undefined;
  }
}

/**
 * Collects runtime WASM modules and Bundled Fonts to embed into the compiled executable.
 * Raw-asset import (`icicle-import.wasm`) is embedded only when `--no-bake` is requested.
 */
async function collectEmbeddedAssets(includeImporters: boolean): Promise<string[]> {
  const files: string[] = [];
  const addIfPresent = (file: string) => {
    if (existsSync(file)) files.push(file);
  };
  if (includeImporters) {
    addIfPresent(join(packages, "importers", "wasm", "icicle-import.wasm"));
  }
  for (const url of bundledTextAssetUrls()) {
    addIfPresent(fileURLToPath(url));
  }
  const joltDir = await installed("jolt-physics", join(packages, "physics-jolt"));
  if (joltDir) addIfPresent(join(joltDir, "dist", "jolt-physics.wasm.wasm"));
  return files;
}

/** Copies third-party native library and runtime licenses into `<outputDir>/LICENSES`. */
async function copyLicenses(
  to: string,
  licenses: readonly { readonly name: string; readonly path: string }[],
): Promise<void> {
  await mkdir(to, { recursive: true });
  for (const { name, path } of licenses) {
    await copyFile(path, join(to, name));
  }
  const runtimeHome = dirname(process.execPath);
  const bunLicense = [runtimeHome, dirname(runtimeHome)]
    .map((dir) => join(dir, "LICENSE"))
    .find(existsSync);
  if (bunLicense) await copyFile(bunLicense, join(to, "LICENSE.bun"));
}

/** Compiles the Project's Game entry and engine runtime into a single standalone executable. */
async function compileExecutable(
  gameEntry: string,
  outfile: string,
  includeImporters: boolean,
): Promise<void> {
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
    const assetFlags = (await collectEmbeddedAssets(includeImporters)).flatMap((file) => [
      "--asset",
      file,
    ]);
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

/**
 * Packages the Project for the system this runs on into a self-contained folder with a single
 * compiled standalone executable, its sibling native shared libraries, licenses, and `project/`
 * data (Baked Data by default) — requiring no external Bun runtime, engine source tree, or
 * `node_modules`.
 */
export async function packageDesktop(options: PackageDesktopOptions): Promise<PackagedDesktop> {
  const desktopArtifacts = desktopNativeArtifacts();
  if (!desktopArtifacts.library) {
    throw new IcicleError("icicle.bad_state", "The native addon is not built.", {
      hint: "Build it with: bun run --cwd packages/host-desktop build:native",
    });
  }
  const webgpuArtifacts = webGpuNativeArtifacts();
  if (webgpuArtifacts.missing.length > 0) {
    throw new IcicleError(
      "icicle.bad_state",
      `The WebGPU addon artifact "${webgpuArtifacts.missing[0]}" is not built.`,
      {
        hint: "Build it with: bun run --cwd packages/webgpu-node build:native",
      },
    );
  }

  return withPublishTarget(
    {
      projectDir: options.projectDir,
      outDir: options.outDir,
      suffix: `${process.platform}-${process.arch}`,
      name: options.name,
      bake: options.bake,
    },
    async (stage) => {
      const gameEntry = resolve(stage.projectDir, await stage.opened.game());
      if (!existsSync(gameEntry)) {
        throw new IcicleError("icicle.invalid_input", `Game entry "${gameEntry}" does not exist.`);
      }
      const projectOut = join(stage.outputDir, "project");
      const launcher = join(
        stage.outputDir,
        process.platform === "win32" ? `${stage.name}.exe` : stage.name,
      );
      let bakedAssets = 0;

      // What an earlier run left there could be in the new package's way.
      await rm(stage.outputDir, { recursive: true, force: true });
      await mkdir(projectOut, { recursive: true });

      if (stage.shouldBake) {
        bakedAssets = await stage.bakeInto(projectOut);
        await copyFile(
          join(stage.projectDir, projectManifestFile),
          join(projectOut, projectManifestFile),
        );
      } else {
        for (const entry of await readdir(stage.projectDir)) {
          if (leftovers.has(entry)) continue;
          const source = join(stage.projectDir, entry);
          // Skip an output root inside the Project (such as <projectDir>/release) to avoid recursion.
          if (containsPath(source, stage.outputDir)) continue;
          await cp(source, join(projectOut, entry), { recursive: true });
        }
      }

      const desktopLib = desktopArtifacts.library;
      if (desktopLib) {
        await copyFile(desktopLib.path, join(stage.outputDir, desktopLib.name));
      }
      for (const lib of webgpuArtifacts.libraries) {
        await copyFile(lib.path, join(stage.outputDir, lib.name));
      }
      await copyLicenses(join(stage.outputDir, "LICENSES"), [
        ...webgpuArtifacts.licenses,
        ...desktopArtifacts.licenses,
      ]);
      await compileExecutable(gameEntry, launcher, !stage.shouldBake);
      if (process.platform !== "win32") await chmod(launcher, 0o755);

      return { outputDir: stage.outputDir, launcher, bakedAssets };
    },
  );
}
