/**
 * `pnpm package:editor [--platform linux|win32|all] [--rev HEAD] [--version <v>]`: builds the
 * Editor's artifacts (both by default) in dist/editor/ from Electron's official prebuilt, with no
 * asar. `resources/app/` holds the engine packages' sources as committed at `--rev` (uncommitted
 * changes stay out) under `packages/`, where Node strips their types, and their third-party
 * production dependencies in a hoisted `node_modules/` with no links, so that a ZIP can hold it
 * too. On Linux `icicle-editor` is a static launcher that starts Electron without Chromium's
 * sandbox; on Windows `icicle-editor.exe` is Electron itself, renamed, with the Editor's icon and
 * version information.
 */
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
  accessSync,
  closeSync,
  constants,
  createReadStream,
  type Dirent,
  existsSync,
  mkdirSync,
  openSync,
  readdirSync,
  readFileSync,
  readSync,
  renameSync,
  rmSync,
  statSync,
  writeFileSync,
} from "node:fs";
import { createRequire } from "node:module";
import { delimiter, dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import { downloadArtifact } from "@electron/get";
import { copyProjectTemplate, listProjectTemplates } from "@icicle-engine/node-io";
import { Data, NtExecutable, NtExecutableResource, Resource } from "resedit";

export type Platform = "linux" | "win32";

const platformNames: Record<Platform, string> = { linux: "Linux", win32: "Windows" };

/** Whether `header`, a file's first bytes, is an x86-64 module for `platform`: ELF or PE32+. */
function isX64Module(header: Uint8Array, platform: Platform): boolean {
  const view = new DataView(header.buffer, header.byteOffset, header.byteLength);
  if (platform === "linux") {
    // ELF magic, 64-bit class, e_machine EM_X86_64.
    return (
      header.length >= 20 &&
      view.getUint32(0) === 0x7f454c46 &&
      header[4] === 2 &&
      view.getUint16(18, true) === 0x3e
    );
  }
  if (header.length < 0x40 || view.getUint16(0) !== 0x4d5a) return false;
  const pe = view.getUint32(0x3c, true);
  // "PE\0\0", machine AMD64, optional header magic PE32+.
  return (
    pe + 26 <= header.length &&
    view.getUint32(pe) === 0x50450000 &&
    view.getUint16(pe + 4, true) === 0x8664 &&
    view.getUint16(pe + 24, true) === 0x20b
  );
}

/** The native bindings Vite runs on: its bundler, its CSS transformer and the Solid compiler. */
const requiredBindings: [name: string, path: RegExp][] = [
  ["rolldown", /(^|\/)rolldown-binding\.[^/]+\.node$/],
  ["lightningcss", /(^|\/)lightningcss\.[^/]+\.node$/],
  ["Solid compiler", /(^|\/)@solidjs\/compiler-[^/]+\/compiler\.[^/]+\.node$/],
];

/**
 * What is wrong with the artifact's native modules, given each `.node` file's path (with `/`) and
 * first bytes: modules not built for `platform` on x86-64, and missing bindings Vite needs.
 */
export function nativeProblems(
  files: readonly { path: string; header: Uint8Array }[],
  platform: Platform,
): string[] {
  const target = `${platformNames[platform]} x86-64`;
  return [
    ...files
      .filter((f) => !isX64Module(f.header, platform))
      .map((f) => `${f.path} is not a ${target} module`),
    ...requiredBindings
      .filter(([, path]) => !files.some((f) => path.test(f.path)))
      .map(([name]) => `no ${name} binding for ${target}`),
  ];
}

/** Engine packages that run only on Node: dawn.node, which they load, fails in Electron. */
const nodeOnlyPackages = ["cli", "mcp", "host-node"];

type Manifest = {
  name?: string;
  dependencies?: Record<string, string>;
  peerDependencies?: Record<string, string>;
};

/**
 * The directories under `packages/` the artifact ships, from each one's package.json: all but the
 * Node-only ones. Throws when a shipped package depends on a Node-only one.
 */
export function bundledPackages(manifests: Record<string, Manifest>): string[] {
  const left = new Set(nodeOnlyPackages.map((dir) => manifests[dir]?.name));
  const bundled = Object.keys(manifests).filter((dir) => !nodeOnlyPackages.includes(dir));
  for (const dir of bundled) {
    const { dependencies, peerDependencies } = manifests[dir] as Manifest;
    const missing = Object.keys({ ...dependencies, ...peerDependencies }).find((d) => left.has(d));
    if (missing) throw new Error(`${dir} depends on ${missing}, which the Editor does not ship`);
  }
  return bundled;
}

/** What the build machine lacks, all of it: it must be Linux x86-64 with these tools. */
export function buildHostProblems(host: {
  platform: string;
  arch: string;
  onPath: (tool: string) => boolean;
  /** Whether `cc -static` finds glibc's static library. */
  staticLibc: boolean;
}): string[] {
  const { platform, arch } = host;
  return [
    ...(platform === "linux" && arch === "x64"
      ? []
      : [`the build machine is ${platform}-${arch}, not Linux x86-64`]),
    ...["git", "pnpm", "cc", "unzip", "tar", "xz", "zip"]
      .filter((tool) => !host.onPath(tool))
      .map((tool) => `${tool} is not on PATH`),
    ...(host.staticLibc ? [] : ["cc has no static glibc (libc6-dev)"]),
  ];
}

/**
 * The four-part version Windows shows for `version`: its first three numbers and a zero, or
 * 0.0.0.0 when it does not start with three numbers that fit in 16 bits.
 */
export function windowsFileVersion(version: string): string {
  const numbers = /^(\d+)\.(\d+)\.(\d+)/.exec(version)?.slice(1).map(Number);
  return numbers?.every((n) => n <= 0xffff) ? `${numbers.join(".")}.0` : "0.0.0.0";
}

/**
 * `exe` (Electron's) with the Editor's name, `version` and `icon` (an .ico file's bytes) in its
 * resources, in place of Electron's own.
 */
export function stampExe(
  exe: ArrayBuffer | ArrayBufferView,
  version: string,
  icon: ArrayBufferView,
): ArrayBuffer {
  // Electron's signature would not hold for the changed file, so it goes.
  const executable = NtExecutable.from(exe, { ignoreCert: true });
  const resources = NtExecutableResource.from(executable);
  const [group] = Resource.IconGroupEntry.fromEntries(resources.entries);
  Resource.IconGroupEntry.replaceIconsForResource(
    resources.entries,
    group?.id ?? 1,
    group?.lang ?? 1033,
    Data.IconFile.from(icon).icons.map((item) => item.data),
  );
  const info =
    Resource.VersionInfo.fromEntries(resources.entries)[0] ??
    Resource.VersionInfo.create({ lang: 1033, fixedInfo: {}, strings: [] });
  // Electron's strings (its company, copyright, Squirrel flag) go; one en-US table names the Editor.
  for (const language of info.getAllLanguagesForStringValues()) {
    info.removeAllStringValues(language);
  }
  const fileVersion = windowsFileVersion(version);
  info.setFileVersion(fileVersion, 1033);
  info.setProductVersion(fileVersion, 1033);
  info.setStringValues(
    { lang: 1033, codepage: 1200 },
    {
      ProductName: "icicle editor",
      FileDescription: "icicle editor",
      InternalName: "icicle-editor",
      OriginalFilename: "icicle-editor.exe",
      ProductVersion: version,
    },
  );
  info.outputToResourceEntries(resources.entries);
  resources.outputResource(executable);
  return executable.generate();
}

/**
 * What is wrong with a zip of the artifact `name`, given its entries' paths and its
 * `resources/app/package.json`: entries outside the one top directory, and a main it lacks.
 */
export function zipProblems(
  entries: readonly string[],
  name: string,
  manifest: { main?: string },
): string[] {
  const top = `${name}/`;
  const { main } = manifest;
  return [
    ...entries.filter((e) => !e.startsWith(top)).map((e) => `${e} is outside ${top}`),
    ...(main === undefined
      ? ["resources/app/package.json names no main"]
      : entries.includes(`${top}resources/app/${main}`)
        ? []
        : [`resources/app/package.json names main ${main}, which the zip lacks`]),
  ];
}

/** The only Chromium UI languages the Editor ships: the ones it is translated into. */
const keptLocales = ["en-US.pak", "zh-CN.pak"];
const repo = fileURLToPath(new URL("../../../", import.meta.url));

function fail(lines: string[]): never {
  console.error(lines.join("\n"));
  process.exit(1);
}

function run(command: string, args: string[], cwd = repo, env = process.env): void {
  execFileSync(command, args, { cwd, env, stdio: "inherit" });
}

/** `command`'s standard output, run in the repository. */
function output(command: string, args: string[]): string {
  return execFileSync(command, args, {
    cwd: repo,
    encoding: "utf8",
    // A zip's listing runs to megabytes.
    maxBuffer: 2 ** 28,
    stdio: ["ignore", "pipe", "inherit"],
  }).trim();
}

function onPath(tool: string): boolean {
  return (process.env.PATH ?? "").split(delimiter).some((dir) => {
    try {
      accessSync(join(dir, tool), constants.X_OK);
      return true;
    } catch {
      return false;
    }
  });
}

/** Every entry under `root`, with its path relative to `root`; links are listed, not followed. */
function walk(root: string, dir = root): { entry: Dirent; path: string; relative: string }[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    const self = { entry, path, relative: relative(root, path) };
    return entry.isDirectory() ? [self, ...walk(root, path)] : [self];
  });
}

function mib(bytes: number): string {
  return `${(bytes / 2 ** 20).toFixed(1)} MiB`;
}

async function sha256(file: string): Promise<string> {
  const hash = createHash("sha256");
  for await (const chunk of createReadStream(file)) hash.update(chunk as Buffer);
  return hash.digest("hex");
}

/** Builds the artifact for `platform` from `rev` in `dist`; returns its archive's file name. */
async function build(
  platform: Platform,
  rev: string,
  version: string,
  dist: string,
): Promise<string> {
  const windows = platform === "win32";
  const name = `icicle-editor-${version}-${windows ? "win" : "linux"}-x64`;
  const out = join(dist, name);
  const app = join(out, "resources", "app");
  rmSync(out, { recursive: true, force: true });
  mkdirSync(app, { recursive: true });

  // Electron's prebuilt, the version the Editor is developed on, without what the Editor never uses.
  const electron = createRequire(import.meta.url)("electron/package.json") as { version: string };
  const zip = await downloadArtifact({
    version: electron.version,
    platform,
    arch: "x64",
    artifactName: "electron",
  });
  run("unzip", ["-q", zip, "-d", out]);
  rmSync(join(out, "resources", "default_app.asar"));
  for (const locale of readdirSync(join(out, "locales"))) {
    if (!keptLocales.includes(locale)) rmSync(join(out, "locales", locale));
  }
  if (windows) {
    const icon = readFileSync(new URL("../assets/icon.ico", import.meta.url));
    const exe = stampExe(readFileSync(join(out, "electron.exe")), version, icon);
    writeFileSync(join(out, "icicle-editor.exe"), new Uint8Array(exe));
    rmSync(join(out, "electron.exe"));
  } else {
    rmSync(join(out, "chrome-sandbox"));
    renameSync(join(out, "electron"), join(out, "icicle-editor-bin"));
  }

  // The engine's sources at `rev`, and its Project Templates when it has them.
  const dirs = output("git", ["ls-tree", "--name-only", `${rev}:packages`]).split("\n");
  const manifests = Object.fromEntries(
    dirs.map((dir) => [
      dir,
      JSON.parse(output("git", ["show", `${rev}:packages/${dir}/package.json`])),
    ]),
  );
  const packages = bundledPackages(manifests).map((dir) => `packages/${dir}`);
  const templates = output("git", ["ls-tree", "--name-only", rev, "templates"])
    ? ["templates"]
    : [];
  const tarball = join(out, "source.tar");
  const files = ["package.json", "pnpm-workspace.yaml", "pnpm-lock.yaml", "tsconfig.base.json"];
  run("git", ["archive", "-o", tarball, rev, ...files, ...packages, ...templates]);
  run("tar", ["-xf", tarball, "-C", app]);
  rmSync(tarball);

  // Their production dependencies, for the target platform, hoisted.
  const filters = packages.flatMap((dir) => ["--filter", `./${dir}`]);
  run(
    "pnpm",
    [
      ...["install", "--prod", "--frozen-lockfile", "--prefer-offline", "--node-linker=hoisted"],
      ...[`--os=${platform}`, "--cpu=x64", ...(windows ? [] : ["--libc=glibc"]), ...filters],
    ],
    app,
    { ...process.env, ELECTRON_SKIP_BINARY_DOWNLOAD: "1" },
  );
  // No links (the Bundled Engine's resolvers need none, and a ZIP holds none), no package manager.
  for (const { entry, path } of walk(app)) {
    if (entry.isSymbolicLink() || (entry.isDirectory() && entry.name === ".bin")) {
      rmSync(path, { recursive: true, force: true });
      // A scope or node_modules directory that held only links to engine packages goes too.
      for (
        let dir = entry.parentPath;
        dir !== app && existsSync(dir) && readdirSync(dir).length === 0;
      ) {
        rmSync(dir, { recursive: true });
        dir = dirname(dir);
      }
    }
  }
  const pnpmFiles = readdirSync(join(app, "node_modules")).filter((f) => f.startsWith("."));
  for (const file of [
    ...pnpmFiles.map((f) => join("node_modules", f)),
    "pnpm-workspace.yaml",
    "pnpm-lock.yaml",
  ]) {
    rmSync(join(app, file), { recursive: true, force: true });
  }
  // Ship Project examples (those with a Project Manifest) alongside templates/, stripped to
  // standalone Projects after pnpm install so they do not enter the frozen workspace lock check.
  if (output("git", ["ls-tree", "--name-only", rev, "examples"])) {
    const staged = join(out, ".examples-stage");
    const examplesTar = join(out, "examples.tar");
    mkdirSync(staged, { recursive: true });
    run("git", ["archive", "-o", examplesTar, rev, "examples"]);
    run("tar", ["-xf", examplesTar, "-C", staged]);
    rmSync(examplesTar);
    const stagedExamples = join(staged, "examples");
    for (const example of await listProjectTemplates(stagedExamples)) {
      const target = join(app, "templates", example);
      if (!existsSync(target)) {
        const copied = await copyProjectTemplate(stagedExamples, example, target);
        if (!copied.ok) fail([`Could not stage example template "${example}": ${copied.reason}`]);
      }
    }
    rmSync(staged, { recursive: true, force: true });
  }
  const main = "packages/editor-electron/src/electron-main.ts";
  const manifest = { name: "icicle-editor", productName: "icicle editor", version, private: true };
  writeFileSync(
    join(app, "package.json"),
    `${JSON.stringify({ ...manifest, type: "module", main }, null, 2)}\n`,
  );

  const links = walk(out).filter((f) => f.entry.isSymbolicLink());
  const natives = walk(app)
    .filter((f) => f.entry.isFile() && f.entry.name.endsWith(".node"))
    .map((f) => {
      const header = new Uint8Array(4096);
      const fd = openSync(f.path, "r");
      const length = readSync(fd, header);
      closeSync(fd);
      return { path: f.relative, header: header.subarray(0, length) };
    });
  const wrong = [
    ...links.map((f) => `${f.relative} is a link`),
    ...nativeProblems(natives, platform),
  ];
  if (wrong.length > 0) fail([`${name} cannot ship:`, ...wrong]);

  if (windows) {
    const archive = `${name}.zip`;
    rmSync(join(dist, archive), { force: true });
    run("zip", ["-qrX", archive, name], dist);
    const entries = output("unzip", ["-Z1", join(dist, archive)]).split("\n");
    const zipped = JSON.parse(
      output("unzip", ["-p", join(dist, archive), `${name}/resources/app/package.json`]),
    );
    const problems = zipProblems(entries, name, zipped);
    if (problems.length > 0) fail([`${archive} cannot ship:`, ...problems]);
    return archive;
  }
  const launcher = fileURLToPath(new URL("./launcher.c", import.meta.url));
  run("cc", ["-O2", "-s", "-static", "-o", join(out, "icicle-editor"), launcher]);
  const archive = `${name}.tar.xz`;
  run("tar", ["-cJf", archive, name], dist, { ...process.env, XZ_OPT: "-T0" });
  return archive;
}

const platformChoices: Record<string, Platform[]> = {
  linux: ["linux"],
  win32: ["win32"],
  all: ["linux", "win32"],
};

async function main(): Promise<void> {
  const { values } = parseArgs({
    options: {
      platform: { type: "string", default: "all" },
      rev: { type: "string", default: "HEAD" },
      version: { type: "string" },
    },
  });
  const platforms = platformChoices[values.platform];
  if (!platforms) fail([`--platform ${values.platform}: it must be linux, win32 or all`]);
  const staticLibc = onPath("cc") && output("cc", ["-print-file-name=libc.a"]).startsWith("/");
  const problems = buildHostProblems({
    platform: process.platform,
    arch: process.arch,
    onPath,
    staticLibc,
  });
  if (problems.length > 0) fail(["The build machine cannot build the Editor:", ...problems]);

  const rev = output("git", ["rev-parse", "--verify", `${values.rev}^{commit}`]);
  const version =
    values.version ?? output("git", ["describe", "--tags", "--match", "v[0-9]*", rev]).slice(1);
  const dist = join(repo, "dist", "editor");
  const built: string[] = [];
  for (const platform of platforms) built.push(await build(platform, rev, version, dist));

  const archives = readdirSync(dist).filter(
    (f) => f.startsWith(`icicle-editor-${version}-`) && /\.(tar\.xz|zip)$/.test(f),
  );
  const sums = await Promise.all(
    archives.map(async (f) => `${await sha256(join(dist, f))}  ${f}\n`),
  );
  writeFileSync(join(dist, "SHA256SUMS"), sums.join(""));
  for (const archive of built) {
    const app = join(dist, archive.replace(/\.(tar\.xz|zip)$/, ""), "resources", "app");
    const modules = walk(join(app, "node_modules")).filter((f) => f.entry.isFile());
    const size = modules.reduce((n, f) => n + statSync(f.path).size, 0);
    console.log(`${archive}: ${mib(statSync(join(dist, archive)).size)}`);
    console.log(`  resources/app/node_modules: ${mib(size)}`);
  }
}

if (import.meta.main) await main();
