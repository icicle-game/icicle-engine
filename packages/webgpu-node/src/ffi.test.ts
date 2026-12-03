import { describe, expect, test } from "bun:test";
import { resolveWebGpuLibPath } from "./ffi.ts";

describe("resolveWebGpuLibPath", () => {
  test("prefers explicit override, then existing repo path, then executable sibling, then repo default", () => {
    const libName = "libicicle_webgpu.so";
    const repoPath = `/repo/packages/webgpu-node/native/build/${libName}`;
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
