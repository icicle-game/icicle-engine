import { cp, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { definePlugin } from "@icicle-engine/core";
import { openBundledProject } from "@icicle-engine/host-node";
import { describe, expect, test } from "vitest";
import { parseCompiledDesktopArgs, runCompiledDesktop } from "./compiled-runner.ts";
import { defaultDesktopAppName } from "./desktop-driver.ts";
import { desktopNativeArtifacts, resolveNativeAddonPath } from "./native-addon.ts";

const template3d = fileURLToPath(new URL("../../../templates/3d", import.meta.url));

describe("resolveNativeAddonPath", () => {
  test("falls back to executable sibling when repo-relative path does not exist", () => {
    const libName = "libicicle_desktop.so";
    const execPath = "/tmp/my-game/my-game";
    const sibling = `/tmp/my-game/${libName}`;

    expect(
      resolveNativeAddonPath({
        override: "/override/addon.so",
        repoPath: "/repo/addon.so",
        execPath,
        libName,
        exists: () => false,
      }),
    ).toBe("/override/addon.so");

    expect(
      resolveNativeAddonPath({
        repoPath: `/repo/native/build/${libName}`,
        execPath,
        libName,
        exists: (p) => p === `/repo/native/build/Release/${libName}`,
      }),
    ).toBe(`/repo/native/build/Release/${libName}`);

    expect(
      resolveNativeAddonPath({
        repoPath: `/$bunfs/native/build/${libName}`,
        execPath,
        libName,
        exists: (p) => p === sibling,
      }),
    ).toBe(sibling);
  });

  test("desktopNativeArtifacts locates library and licenses and reports missing build", () => {
    const libName = "libicicle_desktop.so";
    const found = desktopNativeArtifacts({
      repoPath: `/repo/native/build/${libName}`,
      licenseDir: "/repo/LICENSES",
      execPath: "/opt/app/app",
      libName,
      exists: (p) => p === `/repo/native/build/Release/${libName}`,
      listDir: () => ["miniaudio-MIT-0.txt", "GLFW-Zlib.txt"],
    });
    expect(found.missing).toEqual([]);
    expect(found.library).toEqual({ name: libName, path: `/repo/native/build/Release/${libName}` });
    expect(found.licenses.map((l) => l.name)).toEqual(["GLFW-Zlib.txt", "miniaudio-MIT-0.txt"]);

    const missing = desktopNativeArtifacts({
      repoPath: `/repo/native/build/${libName}`,
      licenseDir: "/repo/LICENSES",
      execPath: "/opt/app/app",
      libName,
      exists: () => false,
      listDir: () => [],
    });
    expect(missing.library).toBeUndefined();
    expect(missing.missing).toEqual([libName]);
  });
});

describe("defaultDesktopAppName", () => {
  test("isolates desktop storage per game instead of collapsing into one shared directory", () => {
    const pluginA = definePlugin({ name: "studio.gameA", build() {} });
    const pluginB = definePlugin({ name: "studio.gameB", build() {} });
    expect(defaultDesktopAppName({ title: "Custom Title", app: { game: pluginA } })).toBe(
      "Custom Title",
    );
    expect(defaultDesktopAppName({ app: { game: pluginA } })).toBe("studio.gameA");
    expect(defaultDesktopAppName({ app: { game: pluginB } })).toBe("studio.gameB");
    expect(defaultDesktopAppName({ app: { game: "/projects/space-shooter" } })).toBe(
      "space-shooter",
    );
    expect(defaultDesktopAppName({ app: { game: "/projects/demo/game.ts" } })).toBe("game");
    expect(defaultDesktopAppName({ app: { root: "/projects/my-world" } })).toBe("my-world");
    expect(defaultDesktopAppName({ app: {} })).toBe("icicle");
  });
});

describe("parseCompiledDesktopArgs", () => {
  test("parses desktop flags cleanly with hardware adapter default", () => {
    const parsed = parseCompiledDesktopArgs([
      "--headless",
      "--adapter",
      "software",
      "--frames",
      "3",
      "--dt",
      "0.1",
      "--width",
      "800",
      "--height",
      "600",
      "--title",
      "Demo",
      "--upscaler",
      "none",
    ]);
    expect(parsed.window).toEqual({
      headless: true,
      maxFrames: 3,
      fixedDt: 0.1,
      width: 800,
      height: 600,
      title: "Demo",
      upscaler: "none",
    });
    expect(parsed.app.gpu).toBe("software");
  });

  test("defaults --http to port 15710 when passed without a value", () => {
    const parsed = parseCompiledDesktopArgs(["--http", "--read-only"]);
    expect(parsed.http).toEqual({ port: 15710 });
    expect(parsed.readOnly).toBe(true);
    expect(parsed.app.gpu).toBe("hardware");
  });

  test("rejects unexpected positional arguments", () => {
    expect(() => parseCompiledDesktopArgs(["extra-arg"])).toThrow(/Unexpected arguments/);
  });
});

describe("openBundledProject & runCompiledDesktop", () => {
  test("opens a project with a statically bundled plugin even when src/ is absent", async () => {
    const dir = await mkdtemp(join(tmpdir(), "icicle-bundled-project-"));
    await cp(template3d, dir, { recursive: true });
    await rm(join(dir, "src"), { recursive: true, force: true });

    const game = definePlugin({ name: "test.bundled", build() {} });
    const inputs = await openBundledProject(dir, game, { gpu: "software" });
    expect(inputs.game).toBe(game);
    expect(inputs.root).toBe(dir);
    expect(inputs.gpu).toBe("software");
    expect(inputs.mounts?.length).toBeGreaterThan(0);
    expect(typeof inputs.scene).toBe("string");
  });

  test("runCompiledDesktop prints usage on --help and returns exit code 2 on bad flags", async () => {
    const game = definePlugin({ name: "test.help", build() {} });
    let out = "";
    const io = {
      stdout: {
        write: (s: string) => {
          out += s;
        },
      },
      stderr: { write: () => {} },
    };

    expect(await runCompiledDesktop(game, "/nonexistent", ["--help"], io)).toBe(0);
    expect(out).toContain("--headless");

    out = "";
    expect(await runCompiledDesktop(game, "/nonexistent", ["--not-a-flag"], io)).toBe(2);
    const parsed = JSON.parse(out);
    expect(parsed.ok).toBe(false);
    expect(parsed.exitCode).toBe(2);
  });
});
