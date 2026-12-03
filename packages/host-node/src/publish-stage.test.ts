import { cp, mkdir, mkdtemp, readdir, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, test } from "vitest";
import { containsPath, withPublishTarget } from "./publish-stage.ts";

const template3d = fileURLToPath(new URL("../../../templates/3d", import.meta.url));
const scratch = () => mkdtemp(join(tmpdir(), "icicle-publish-stage-"));

describe("withPublishTarget", () => {
  test("containsPath matches equal paths and nested children without prefix false positives", () => {
    expect(containsPath("/a/b", "/a/b")).toBe(true);
    expect(containsPath("/a/b", "/a/b/c")).toBe(true);
    expect(containsPath("/a/b", "/a/bc")).toBe(false);
  });

  test("rejects a non-Project directory without touching outDir", async () => {
    const dir = await scratch();
    const outDir = join(dir, "out");
    await expect(
      withPublishTarget({ projectDir: dir, outDir, suffix: "web" }, async () => "ok"),
    ).rejects.toThrow(/Project Manifest|not a Project/);
    await expect(
      withPublishTarget(
        { projectDir: join(dir, "missing"), outDir, suffix: "web" },
        async () => "ok",
      ),
    ).rejects.toThrow(/not a Project/);
    await expect(readdir(outDir)).rejects.toThrow();
  });

  test("rejects outputDir that contains projectDir", async () => {
    const dir = await scratch();
    const projectDir = join(dir, "demo-web", "sub");
    await cp(template3d, projectDir, { recursive: true });
    await expect(
      withPublishTarget({ projectDir, outDir: dir, suffix: "web", name: "demo" }, async () => "ok"),
    ).rejects.toThrow(/cannot contain the Project/);
  });

  test("rolls back partial output and newly created empty outRoot on failure, preserving pre-existing outRoot", async () => {
    const dir = await scratch();
    const projectDir = join(dir, "game");
    await cp(template3d, projectDir, { recursive: true });

    const newOutRoot = join(dir, "fresh-out");
    await expect(
      withPublishTarget({ projectDir, outDir: newOutRoot, suffix: "web" }, async (stage) => {
        await mkdir(stage.outputDir, { recursive: true });
        await writeFile(join(stage.outputDir, "partial.txt"), "oops");
        throw new Error("boom");
      }),
    ).rejects.toThrow("boom");
    await expect(readdir(newOutRoot)).rejects.toThrow();

    const existingOutRoot = join(dir, "existing-out");
    await mkdir(existingOutRoot, { recursive: true });
    await expect(
      withPublishTarget({ projectDir, outDir: existingOutRoot, suffix: "web" }, async (stage) => {
        await mkdir(stage.outputDir, { recursive: true });
        await writeFile(join(stage.outputDir, "partial.txt"), "oops");
        throw new Error("boom2");
      }),
    ).rejects.toThrow("boom2");
    expect(await readdir(existingOutRoot)).toEqual([]);
  });
});
