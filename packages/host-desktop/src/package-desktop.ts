import { existsSync } from "node:fs";
import {
  chmod,
  copyFile,
  cp,
  mkdir,
  readdir,
  readFile,
  realpath,
  rm,
  writeFile,
} from "node:fs/promises";
import { basename, dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { IcicleError, type Optional } from "@icicle-engine/core";
import { bake, openProject } from "@icicle-engine/host-node";
import { defaultNativeAddonPath } from "./native-addon.ts";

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
  /** Starts the Project in its native window; takes the flags of `icicle desktop`. */
  readonly launcher: string;
  /** Baked Assets written into the packaged Project; 0 when baking was skipped. */
  readonly bakedAssets: number;
}

const packages = fileURLToPath(new URL("../../", import.meta.url));
/** Engine packages no native window needs. */
const unused = new Set(["host-browser", "mcp", "vite"]);
/** What an engine package holds for its development only. */
const development = new Set([
  ".tsbuild",
  "__golden__",
  "native",
  "node_modules",
  "scripts",
  "test",
  "tsconfig.json",
]);
/** What a Project holds that the Editor, a package manager or a build left. */
const leftovers = new Set([".git", ".icicle", "baked", "dist", "node_modules"]);
const isEngine = (name: string) => name.startsWith("@icicle-engine/");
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

interface PackageJson {
  readonly dependencies?: Record<string, string>;
  readonly optionalDependencies?: Record<string, string>;
  readonly peerDependencies?: Record<string, string>;
}

const packageJson = async (dir: string): Promise<PackageJson> =>
  JSON.parse(await readFile(join(dir, "package.json"), "utf8"));

/** The directory the package in `dir` imports `name` from; undefined when it is not installed. */
async function installed(name: string, dir: string): Promise<Optional<string>> {
  for (let at = dir; ; at = dirname(at)) {
    const found = join(at, "node_modules", name);
    if (existsSync(found)) return realpath(found);
    if (dirname(at) === at) return undefined;
  }
}

/** Copies an installed package, without its own `node_modules`. */
async function copyPackage(from: string, to: string): Promise<void> {
  await cp(from, to, {
    recursive: true,
    filter: (source) => relative(from, source).split(sep)[0] !== "node_modules",
  });
}

/**
 * Copies what the package in `from` depends on, the engine aside, into `node_modules` without
 * links: as near to `root` as another version of it does not stand in the way. `into` is where
 * the package itself is, `root` or below it, and `placed` where every copy came from.
 */
async function copyDependencies(
  from: string,
  into: string,
  root: string,
  placed: Map<string, string>,
): Promise<void> {
  const { dependencies = {}, optionalDependencies, peerDependencies } = await packageJson(from);
  const copied: [from: string, into: string][] = [];
  for (const name of Object.keys({
    ...peerDependencies,
    ...optionalDependencies,
    ...dependencies,
  })) {
    if (isEngine(name)) continue;
    const source = await installed(name, from);
    if (source === undefined) {
      if (!(name in dependencies)) continue;
      throw new IcicleError(
        "icicle.bad_state",
        `"${name}", which ${from} needs, is not installed.`,
      );
    }
    let free: Optional<string>;
    let found: Optional<string>;
    for (let at = into; ; at = dirname(at)) {
      found = placed.get(join(at, "node_modules", name));
      if (found !== undefined) break;
      // The module resolver looks up no node_modules in another.
      if (basename(at) !== "node_modules") free = at;
      if (at === root) break;
    }
    if (found === source) continue;
    if (free === undefined) {
      throw new IcicleError(
        "icicle.bad_state",
        `Two versions of "${name}" are in each other's way.`,
      );
    }
    const target = join(free, "node_modules", name);
    placed.set(target, source);
    await copyPackage(source, target);
    copied.push([source, target]);
  }
  for (const [source, target] of copied) await copyDependencies(source, target, root, placed);
}

/** Copies the engine's packages and the native libraries to `to`. */
async function copyEngine(to: string): Promise<void> {
  const placed = new Map<string, string>();
  for (const name of await readdir(packages)) {
    if (unused.has(name)) continue;
    const from = join(packages, name);
    const into = join(to, "packages", name);
    await cp(from, into, {
      recursive: true,
      filter(source) {
        const parts = relative(from, source).split(sep);
        return !development.has(parts[0] ?? "") && !/\.(test|fixture)\.ts$/.test(source);
      },
    });
    await copyDependencies(from, into, to, placed);
  }
  const addon = join(to, relative(dirname(packages.slice(0, -1)), defaultNativeAddonPath));
  await mkdir(dirname(addon), { recursive: true });
  await copyFile(resolve(process.env.ICICLE_DESKTOP_ADDON || defaultNativeAddonPath), addon);
  // The WebGPU addon, the wgpu-native library it loads from beside it, and their licenses.
  const webgpu = join(packages, "webgpu-node", "native");
  const webgpuInto = join(to, "packages", "webgpu-node", "native");
  await mkdir(join(webgpuInto, "build"), { recursive: true });
  for (const file of [webgpuAddonLibrary, wgpuNativeLibrary]) {
    await copyFile(join(webgpu, "build", file), join(webgpuInto, "build", file));
  }
  for (const file of await readdir(webgpu)) {
    if (file.startsWith("LICENSE")) await copyFile(join(webgpu, file), join(webgpuInto, file));
  }
}

/** Copies the Bun runtime running this, and its license, to `to`. */
async function copyRuntime(to: string): Promise<void> {
  await mkdir(to, { recursive: true });
  const runtime = join(to, basename(process.execPath));
  await copyFile(process.execPath, runtime);
  await chmod(runtime, 0o755);
  const home = dirname(process.execPath);
  const license = [home, dirname(home)].map((dir) => join(dir, "LICENSE")).find(existsSync);
  if (license) await copyFile(license, join(to, "LICENSE"));
}

const containsPath = (parent: string, child: string) =>
  child === parent || child.startsWith(`${parent}${sep}`);

/**
 * Packages the Project for the system this runs on, into a folder that needs nothing outside it:
 * the Project (with Baked Data by default) and its own dependencies, the engine's source, the
 * native libraries, the runtime and a launcher.
 */
export async function packageDesktop(options: PackageDesktopOptions): Promise<PackagedDesktop> {
  const projectDir = resolve(options.projectDir);
  if (!(await openProject(projectDir, { baked: false }))) {
    throw new IcicleError("icicle.invalid_input", `"${projectDir}" is not a Project.`);
  }
  if (!existsSync(process.env.ICICLE_DESKTOP_ADDON || defaultNativeAddonPath)) {
    throw new IcicleError("icicle.bad_state", "The native addon is not built.", {
      hint: "Build it with: bun run --cwd packages/host-desktop build:native",
    });
  }
  for (const file of [webgpuAddonLibrary, wgpuNativeLibrary]) {
    if (!existsSync(join(packages, "webgpu-node", "native", "build", file))) {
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
  const [project, engine, runtime] = ["project", "engine", "runtime"].map((dir) =>
    join(outputDir, dir),
  ) as [string, string, string];
  const hadOutRoot = existsSync(outRoot);
  const shouldBake = options.bake ?? true;
  let bakedAssets = 0;

  try {
    // What an earlier run left there could be in the new package's way.
    for (const dir of [project, engine, runtime]) await rm(dir, { recursive: true, force: true });

    if (shouldBake) {
      const result = await bake(projectDir, { out: project });
      if (result.problems.length > 0) {
        throw new IcicleError("icicle.invalid_input", result.problems.join("\n"));
      }
      bakedAssets = result.assets;
    }

    for (const entry of await readdir(projectDir)) {
      if (leftovers.has(entry)) continue;
      const source = join(projectDir, entry);
      // Skip an output root inside the Project (such as <projectDir>/release) to avoid recursion.
      if (containsPath(source, outputDir)) continue;
      await cp(source, join(project, entry), { recursive: true });
    }
    if (existsSync(join(projectDir, "package.json"))) {
      await copyDependencies(projectDir, project, project, new Map());
    }
    await copyEngine(engine);
    await copyRuntime(runtime);

    // The hooks come first: they resolve the engine's own imports too.
    await writeFile(
      join(outputDir, "launch.mjs"),
      `import { fileURLToPath } from "node:url";

await import("./engine/packages/host-node/src/engine-hooks.ts");
const { main } = await import("./engine/packages/cli/src/cli.ts");
const project = fileURLToPath(new URL("./project", import.meta.url));
process.exitCode = await main(["desktop", project, ...process.argv.slice(2)], process);
`,
    );
    const windows = process.platform === "win32";
    const launcher = join(outputDir, `${name}.${windows ? "cmd" : "sh"}`);
    await writeFile(
      launcher,
      windows
        ? `@"%~dp0runtime\\${basename(process.execPath)}" "%~dp0launch.mjs" %*\r\n`
        : `#!/bin/sh
here=$(dirname "$(readlink -f "$0")")
exec "$here/runtime/${basename(process.execPath)}" "$here/launch.mjs" "$@"
`,
    );
    await chmod(launcher, 0o755);
    return { outputDir, launcher, bakedAssets };
  } catch (e) {
    await rm(outputDir, { recursive: true, force: true }).catch(() => {});
    if (!hadOutRoot) {
      const remaining = await readdir(outRoot).catch(() => undefined);
      if (remaining?.length === 0)
        await rm(outRoot, { recursive: true, force: true }).catch(() => {});
    }
    throw e;
  }
}
