import { execFileSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { cp, mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, dirname, join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { enUS } from "@icicle-engine/editor/messages";
import { decode } from "fast-png";
import type { Page } from "playwright";
import { NtExecutable, NtExecutableResource, Resource } from "resedit";
import { beforeAll, describe, expect, onTestFinished, test } from "vitest";
import { electronTestArgs } from "../src/electron-test-args.ts";
import { editorUi } from "../src/test/editor-ui.ts";
import { launchEditor } from "../src/test/launch-editor.ts";
import { outsideProject } from "../src/test/outside-project.ts";
import {
  nativeProblems,
  type Platform,
  windowsFileVersion,
  zipProblems,
} from "./package-editor.ts";

const repo = fileURLToPath(new URL("../../../", import.meta.url));
const dist = join(repo, "dist", "editor");

/**
 * The newest Linux artifact unpacked in dist/editor/ and the Windows one of the same version, with
 * its zip.
 */
function builtArtifacts(): { version: string; linux: string; windows: string; zip: string } {
  const linuxDirs = existsSync(dist)
    ? readdirSync(dist).filter((f) => /^icicle-editor-.+-linux-x64$/.test(f))
    : [];
  const newest = linuxDirs.sort(
    (a, b) => statSync(join(dist, b)).mtimeMs - statSync(join(dist, a)).mtimeMs,
  )[0];
  const version = newest?.slice("icicle-editor-".length, -"-linux-x64".length) ?? "";
  const windows = join(dist, `icicle-editor-${version}-win-x64`);
  const built = {
    version,
    linux: join(dist, newest ?? "none"),
    windows,
    zip: `${windows}.zip`,
  };
  if (!newest || !existsSync(join(built.linux, "icicle-editor")) || !existsSync(built.zip)) {
    throw new Error(`There is no packaged Editor in ${dist}: run \`pnpm package:editor\` first.`);
  }
  return built;
}

let artifacts: ReturnType<typeof builtArtifacts>;
beforeAll(() => {
  artifacts = builtArtifacts();
});

/** Every entry under `root`, by its path relative to `root` with `/`; links are not followed. */
function entries(root: string) {
  return readdirSync(root, { recursive: true, withFileTypes: true }).map((entry) => ({
    entry,
    path: relative(root, join(entry.parentPath, entry.name)).split(sep).join("/"),
  }));
}

const app = (artifact: string) => join(artifact, "resources", "app");

/** The packages under the app's `node_modules` that are built for one operating system. */
function platformPackages(artifact: string): string[] {
  return entries(app(artifact))
    .filter(({ entry, path }) => entry.name === "package.json" && /(^|\/)node_modules\//.test(path))
    .filter(({ entry }) => {
      const manifest = JSON.parse(readFileSync(join(entry.parentPath, entry.name), "utf8"));
      return Array.isArray(manifest.os);
    })
    .map(({ path }) => dirname(path));
}

/** The app's files, but for those of its packages built for one operating system. */
function portableFiles(artifact: string): string[] {
  const left = platformPackages(artifact).map((dir) => `${dir}/`);
  return entries(app(artifact))
    .filter(({ entry, path }) => entry.isFile() && !left.some((dir) => path.startsWith(dir)))
    .map(({ path }) => path)
    .sort();
}

/** The `.node` files under `artifact`'s app, with their first bytes. */
function nativeModules(artifact: string) {
  return entries(app(artifact))
    .filter(({ entry }) => entry.isFile() && entry.name.endsWith(".node"))
    .map(({ path }) => ({
      path,
      header: new Uint8Array(readFileSync(join(app(artifact), path)).subarray(0, 4096)),
    }));
}

const links = (artifact: string) =>
  entries(artifact)
    .filter(({ entry }) => entry.isSymbolicLink())
    .map(({ path }) => path);

/** Whether `file` is an x86-64 ELF executable with no program interpreter: statically linked. */
function isStaticX64Elf(file: Buffer): boolean {
  if (file.readUInt32BE(0) !== 0x7f454c46 || file[4] !== 2 || file.readUInt16LE(18) !== 0x3e) {
    return false;
  }
  const programHeaders = Number(file.readBigUInt64LE(32));
  const size = file.readUInt16LE(54);
  const count = file.readUInt16LE(56);
  for (let i = 0; i < count; i++) {
    // PT_INTERP: the dynamic loader a dynamically linked program names.
    if (file.readUInt32LE(programHeaders + i * size) === 3) return false;
  }
  return true;
}

describe("structure", () => {
  test("the Linux and Windows artifacts ship the same app, but for packages built for one operating system", () => {
    const linux = portableFiles(artifacts.linux);
    expect(linux).toContain("packages/editor-electron/src/electron-main.ts");
    expect(portableFiles(artifacts.windows)).toEqual(linux);
    for (const [artifact, os] of [
      [artifacts.linux, "linux"],
      [artifacts.windows, "win32"],
    ] as const) {
      const native = platformPackages(artifact);
      expect(native.length).toBeGreaterThan(0);
      expect(native.filter((dir) => !dir.includes(os))).toEqual([]);
    }
  });

  for (const [platform, artifact] of [
    ["linux", () => artifacts.linux],
    ["win32", () => artifacts.windows],
  ] as const satisfies [Platform, () => string][]) {
    test(`the ${platform} artifact has no links, only its platform's x86-64 modules, and two locales`, () => {
      const dir = artifact();
      expect(links(dir)).toEqual([]);
      expect(nativeProblems(nativeModules(dir), platform)).toEqual([]);
      expect(readdirSync(join(dir, "locales")).sort()).toEqual(["en-US.pak", "zh-CN.pak"]);
      for (const left of [
        "resources/default_app.asar",
        "resources/app/node_modules/electron",
        "resources/app/node_modules/webgpu",
        "resources/app/node_modules/.pnpm",
        "resources/app/packages/cli",
        "resources/app/packages/host-node",
        "resources/app/packages/mcp",
      ]) {
        expect(existsSync(join(dir, left)), left).toBe(false);
      }
      for (const font of ["inter", "jetbrains-mono", "noto-sans-sc"]) {
        const fontPackage = `resources/app/node_modules/@fontsource-variable/${font}/index.css`;
        expect(existsSync(join(dir, fontPackage)), fontPackage).toBe(true);
      }
    });

    test(`the ${platform} artifact ships the Project Templates, and the WebGPU types a Project's IDE needs`, () => {
      for (const template of [
        "3d",
        "2d",
        "virtual-geometry",
        "realtime-gi",
        "particles",
        "showcase",
      ]) {
        const manifest = `templates/${template}/project.iproject`;
        expect(existsSync(join(app(artifact()), manifest)), manifest).toBe(true);
        const pkg = `templates/${template}/package.json`;
        expect(existsSync(join(app(artifact()), pkg)), pkg).toBe(false);
      }
      expect(
        existsSync(join(app(artifact()), "node_modules/@webgpu/types/package.json")),
        "node_modules/@webgpu/types/package.json",
      ).toBe(true);
    });
  }

  test("on Linux, icicle-editor is a static launcher beside Electron, with no chrome-sandbox", () => {
    expect(isStaticX64Elf(readFileSync(join(artifacts.linux, "icicle-editor")))).toBe(true);
    expect(existsSync(join(artifacts.linux, "icicle-editor-bin"))).toBe(true);
    expect(existsSync(join(artifacts.linux, "chrome-sandbox"))).toBe(false);
  });

  test("on Windows, icicle-editor.exe carries the Editor's name, version and icon", () => {
    expect(existsSync(join(artifacts.windows, "electron.exe"))).toBe(false);
    const exe = NtExecutable.from(readFileSync(join(artifacts.windows, "icicle-editor.exe")), {
      ignoreCert: true,
    });
    const resources = NtExecutableResource.from(exe).entries;
    const [info] = Resource.VersionInfo.fromEntries(resources);
    expect(info?.getStringValues({ lang: 1033, codepage: 1200 })).toMatchObject({
      ProductName: "icicle editor",
      OriginalFilename: "icicle-editor.exe",
      FileVersion: windowsFileVersion(artifacts.version),
      ProductVersion: artifacts.version,
    });
    expect(Resource.IconGroupEntry.fromEntries(resources)).toHaveLength(1);
  });

  test("the Windows zip holds one top directory, no links, and the app's main", () => {
    const name = basename(artifacts.windows);
    const zip = (...args: string[]) =>
      execFileSync("unzip", args, { encoding: "utf8", maxBuffer: 2 ** 28 });
    const listed = zip("-Z1", artifacts.zip).trim().split("\n");
    const manifest = JSON.parse(zip("-p", artifacts.zip, `${name}/resources/app/package.json`));
    expect(zipProblems(listed, name, manifest)).toEqual([]);
    expect(manifest.main).toBe("packages/editor-electron/src/electron-main.ts");
    // zipinfo's long listing starts a link's line with its mode, "l".
    const linked = zip("-Z", artifacts.zip)
      .split("\n")
      .filter((line) => line.startsWith("l"));
    expect(linked).toEqual([]);
  });
});

/** Opens `project` (the start screen without one) in the Linux artifact's `icicle-editor`. */
async function launchArtifact(options: { project?: string; pageQuery?: string } = {}) {
  const launched = await launchEditor({
    ...options,
    executable: join(artifacts.linux, "icicle-editor"),
    // The launcher must add it: without it, on a machine whose kernel or AppArmor keeps
    // unprivileged user namespaces from Chromium's sandbox, Electron exits before any JS runs.
    args: electronTestArgs().filter((arg) => arg !== "--no-sandbox"),
  });
  onTestFinished(() => launched.editor.close());
  return launched;
}

/** Saves a window screenshot in dist/editor/screenshots/ and gives back its pixels. */
async function screenshot(page: Page, name: string) {
  const png = await page.screenshot();
  await mkdir(join(dist, "screenshots"), { recursive: true });
  await writeFile(join(dist, "screenshots", name), png);
  return decode(png);
}

/** Whether an image has more than one color. */
function varied({ data, channels }: ReturnType<typeof decode>): boolean {
  for (let i = channels; i < data.length; i += channels) {
    for (let c = 0; c < 3; c++) if (data[i + c] !== data[c]) return true;
  }
  return false;
}

/** POSTs one JSON-RPC call to the Relay at `base`, as an agent outside the Editor would. */
async function relayCall(base: string, app: string, method: string, params: object = {}) {
  const response = await fetch(`${base}/__icicle/rpc/${app}`, {
    method: "POST",
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
  });
  const { result, error } = (await response.json()) as { result?: unknown; error?: unknown };
  if (error) throw new Error(JSON.stringify(error));
  return result as Record<string, unknown>;
}

const announced = async (base: string) => {
  const listed = (await (await fetch(`${base}/__icicle/apps`)).json()) as { appId: string }[];
  return listed.map((l) => l.appId);
};

describe("running on Linux", () => {
  test("without a Project, the window shows the start screen", async () => {
    const { page } = await launchArtifact({ pageQuery: "locale=en-US" });
    await expect
      .poll(() => page.getByRole("button", { name: enUS.start.openProject }).isVisible())
      .toBe(true);
    expect(varied(await screenshot(page, "linux-start.png"))).toBe(true);
  });

  test("creating a 2D Project from the start screen opens it with a non-blank window", async () => {
    const where = await mkdtemp(join(tmpdir(), "icicle-artifact-new-2d-"));
    onTestFinished(() => rm(where, { recursive: true, force: true }));
    const { page } = await launchArtifact({ pageQuery: "locale=en-US" });
    await page.getByRole("button", { name: enUS.start.newProject }).click();
    await page.getByRole("radio", { name: /^2D/ }).click();
    await page.getByLabel(enUS.start.location).fill(where);
    await page.getByLabel(enUS.start.name).fill("demo2d");
    await page.getByRole("button", { name: enUS.start.create }).click();

    const ui = editorUi(page);
    await expect
      .poll(() => ui.tab(enUS.viewport.title).isVisible(), { timeout: 60_000 })
      .toBe(true);
    const base = new URL(page.url()).origin;
    await expect.poll(() => announced(base), { timeout: 60_000 }).toContain("edit");
    await expect
      .poll(
        async () =>
          (
            await relayCall(base, "edit", "render.screenshot", {
              path: ".icicle/out/new-2d.png",
            })
          ).likelyBlank,
        { timeout: 60_000 },
      )
      .toBe(false);
    expect(varied(await screenshot(page, "linux-new-2d.png"))).toBe(true);
  }, 120_000);

  test("creating a Particles example Project from the start screen opens and renders non-blank", async () => {
    const where = await mkdtemp(join(tmpdir(), "icicle-artifact-new-particles-"));
    onTestFinished(() => rm(where, { recursive: true, force: true }));
    const { page } = await launchArtifact({ pageQuery: "locale=en-US" });
    await page.getByRole("button", { name: enUS.start.newProject }).click();
    await page.getByRole("radio", { name: new RegExp(`^${enUS.start.templateParticles}`) }).click();
    await page.getByLabel(enUS.start.location).fill(where);
    await page.getByLabel(enUS.start.name).fill("vfx-demo");
    await page.getByRole("button", { name: enUS.start.create }).click();

    const ui = editorUi(page);
    await expect
      .poll(() => ui.tab(enUS.viewport.title).isVisible(), { timeout: 60_000 })
      .toBe(true);
    const base = new URL(page.url()).origin;
    await expect.poll(() => announced(base), { timeout: 60_000 }).toContain("edit");
    await expect
      .poll(
        async () =>
          (
            await relayCall(base, "edit", "render.screenshot", {
              path: ".icicle/out/new-particles.png",
            })
          ).likelyBlank,
        { timeout: 60_000 },
      )
      .toBe(false);
    expect(varied(await screenshot(page, "linux-new-particles.png"))).toBe(true);
  }, 120_000);

  test("a Project outside the repository opens in the Editor, whose viewport shows its Game", async () => {
    const project = await outsideProject();
    const endpointFile = join(project, ".icicle", "endpoint.json");
    const { editor, page, base } = await launchArtifact({ project, pageQuery: "locale=en-US" });
    await expect.poll(() => announced(base), { timeout: 60_000 }).toContain("edit");
    const ui = editorUi(page);
    await expect.poll(() => ui.tab(enUS.viewport.title).isVisible()).toBe(true);

    // The Game paints the left half of its View magenta.
    const leftQuarter = async () => {
      const box = await ui.viewportCanvas().boundingBox();
      const scale = await page.evaluate(() => devicePixelRatio);
      const shot = await screenshot(page, "linux-editor-project.png");
      if (!box) return [];
      const x = Math.floor((box.x + box.width / 4) * scale);
      const y = Math.floor((box.y + box.height / 2) * scale);
      const at = shot.channels * (y * shot.width + x);
      return [...shot.data.slice(at, at + 3)];
    };
    await expect.poll(leftQuarter).toEqual([255, 0, 255]);
    const shot = await relayCall(base, "edit", "render.screenshot", {
      path: ".icicle/out/editor.png",
    });
    expect(shot).toMatchObject({ likelyBlank: false });

    expect(existsSync(endpointFile)).toBe(true);
    await editor.close();
    expect(existsSync(endpointFile)).toBe(false);
  });

  test("the showcase, copied outside the repository with its own tsconfig.json, opens and renders", async () => {
    const project = await mkdtemp(join(tmpdir(), "icicle-showcase-"));
    onTestFinished(() => rm(project, { recursive: true, force: true }));
    const showcase = join(repo, "examples", "showcase");
    const left = new Set(["package.json", "vite.config.ts", "node_modules", ".icicle", "dist"]);
    await cp(showcase, project, {
      recursive: true,
      filter: (file) => dirname(file) !== showcase || !left.has(basename(file)),
    });

    const { editor, page, base } = await launchArtifact({ project, pageQuery: "locale=en-US" });
    const log: string[] = [];
    const child = editor.process();
    for (const stream of [child.stdout, child.stderr]) stream?.on("data", (d) => log.push(`${d}`));
    await expect.poll(() => announced(base), { timeout: 60_000 }).toContain("edit");
    const ui = editorUi(page);
    await expect
      .poll(ui.appShown, { timeout: 60_000 })
      .toEqual({ mode: "edit", status: "running" });

    // Its first frames come before its Assets have loaded.
    let shot: Record<string, unknown> = {};
    await expect
      .poll(
        async () => {
          shot = await relayCall(base, "edit", "render.screenshot", {
            path: ".icicle/out/editor.png",
          });
          return shot.likelyBlank;
        },
        { timeout: 60_000 },
      )
      .toBe(false);
    expect(shot.failedPipelines).toBeUndefined();
    expect(varied(await screenshot(page, "linux-showcase.png"))).toBe(true);
    // Vite found no dependency mid-session, which would have reloaded the page and its Workers.
    expect(log.join("")).not.toContain("new dependencies optimized");
  }, 180_000);

  test("in Chinese, the page has the bundled Noto Sans SC and Inter", async () => {
    const { page } = await launchArtifact({ pageQuery: "locale=zh-CN" });
    for (const [family, text] of [
      ["Noto Sans SC Variable", "打开项目"],
      ["Inter Variable", "icicle"],
    ]) {
      const font = `16px "${family}"`;
      const loaded = await page.evaluate(
        async ([font, text]) => (await document.fonts.load(font, text)).length,
        [font, text] as const,
      );
      expect(loaded, family).toBeGreaterThan(0);
      expect(
        await page.evaluate(([font, text]) => document.fonts.check(font, text), [
          font,
          text,
        ] as const),
      ).toBe(true);
    }
  });
});
