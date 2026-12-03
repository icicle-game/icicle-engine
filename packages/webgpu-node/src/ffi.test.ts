import { describe, expect, test } from "bun:test";
import { resolveWebGpuLibPath, webGpuNativeArtifacts } from "./ffi.ts";

describe("resolveWebGpuLibPath", () => {
  test("prefers override, then repo path, then Release/ multi-config, then executable sibling, then repo default", () => {
    const libName = "libicicle_webgpu.so";
    const repoPath = `/repo/packages/webgpu-node/native/build/${libName}`;
    const releasePath = `/repo/packages/webgpu-node/native/build/Release/${libName}`;
    const execPath = "/opt/my-game/my-game";
    const siblingPath = `/opt/my-game/${libName}`;

    expect(
      resolveWebGpuLibPath({
        override: "/custom/libicicle_webgpu.so",
        repoPath,
        execPath,
        libName,
        exists: () => false,
      }),
    ).toBe("/custom/libicicle_webgpu.so");

    expect(
      resolveWebGpuLibPath({
        repoPath,
        execPath,
        libName,
        exists: (p) => p === repoPath || p === siblingPath,
      }),
    ).toBe(repoPath);

    // Windows MSVC multi-config build writes under native/build/Release/.
    expect(
      resolveWebGpuLibPath({
        repoPath,
        execPath,
        libName,
        exists: (p) => p === releasePath,
      }),
    ).toBe(releasePath);

    // Compiled executable ($bunfs): repoPath does not exist, sibling beside executable does.
    expect(
      resolveWebGpuLibPath({
        repoPath: `/$bunfs/native/build/${libName}`,
        execPath,
        libName,
        exists: (p) => p === siblingPath,
      }),
    ).toBe(siblingPath);

    // Neither exists: returns repoPath for clear diagnostic message.
    expect(
      resolveWebGpuLibPath({
        repoPath,
        execPath,
        libName,
        exists: () => false,
      }),
    ).toBe(repoPath);
  });
});

describe("webGpuNativeArtifacts", () => {
  test("collects built libraries (including Release/) and LICENSE files, reporting missing artifacts", () => {
    const buildDir = "/repo/packages/webgpu-node/native/build";
    const licenseDir = "/repo/packages/webgpu-node/native";
    const full = webGpuNativeArtifacts({
      buildDir,
      licenseDir,
      execPath: "/opt/app/app",
      exists: (p) => p.startsWith(`${buildDir}/Release/`),
      listDir: () => ["README.md", "LICENSE.wgpu-native-MIT", "LICENSE.wgpu-native-APACHE"],
    });
    expect(full.missing).toEqual([]);
    expect(full.libraries.length).toBe(2);
    expect(full.libraries.every((l) => l.path.includes("/Release/"))).toBe(true);
    expect(full.licenses.map((l) => l.name)).toEqual([
      "LICENSE.wgpu-native-APACHE",
      "LICENSE.wgpu-native-MIT",
    ]);

    const partial = webGpuNativeArtifacts({
      buildDir,
      licenseDir,
      execPath: "/opt/app/app",
      exists: () => false,
      listDir: () => [],
    });
    expect(partial.libraries).toEqual([]);
    expect(partial.missing.length).toBe(2);
  });
});
