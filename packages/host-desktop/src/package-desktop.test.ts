import { mkdir, mkdtemp, readdir, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, test } from "vitest";
import { packageDesktop } from "./package-desktop.ts";

async function collectFiles(root: string, prefix = ""): Promise<string[]> {
  const entries = await readdir(root, { withFileTypes: true });
  const files: string[] = [];
  for (const entry of entries) {
    const rel = prefix ? `${prefix}/${entry.name}` : entry.name;
    const abs = join(root, entry.name);
    if (entry.isDirectory()) {
      files.push(...(await collectFiles(abs, rel)));
    } else {
      files.push(rel);
    }
  }
  return files;
}

describe("standalone Node 24 desktop packaging", () => {
  let dir: string;

  beforeEach(async () => {
    dir = await mkdtemp(join(tmpdir(), "icicle-pkg-desktop-"));
  });

  afterEach(async () => {
    await rm(dir, { recursive: true, force: true });
  });

  test("produces Linux and Windows Node 24 release layouts with zero Electron or Chromium files", async () => {
    const projectDir = join(dir, "sample-project");
    const outDir = join(dir, "dist");
    await mkdir(join(projectDir, "src"), { recursive: true });
    await mkdir(join(projectDir, "assets"), { recursive: true });
    await writeFile(
      join(projectDir, "icicle.project.toml"),
      'format = "icicle.project@1"\nname = "Sample"\ngame = "src/game.ts"\nassets = "assets"\n',
    );
    await writeFile(
      join(projectDir, "src", "game.ts"),
      "export default { name: 'game.sample', build() {} };\n",
    );
    await writeFile(join(projectDir, "assets", "readme.txt"), "asset-data");

    const result = await packageDesktop({
      projectDir,
      outDir,
      name: "sample-game",
      platform: "all",
    });

    expect(result.targets).toHaveLength(2);
    const linux = result.targets.find((t) => t.platform === "linux");
    const win32 = result.targets.find((t) => t.platform === "win32");
    expect(linux).toBeDefined();
    expect(win32).toBeDefined();

    for (const target of result.targets) {
      const files = await collectFiles(target.outputDir);
      expect(files).toContain("sea-config.json");
      expect(files).toContain("manifest.json");
      expect(files).toContain("app/entry.mjs");
      expect(files).toContain("native/vendor-sdk-manifest.json");
      expect(files).toContain("project/icicle.project.toml");
      expect(files).toContain("project/assets/readme.txt");

      const seaConfig = JSON.parse(
        await readFile(join(target.outputDir, "sea-config.json"), "utf8"),
      );
      expect(seaConfig.main).toBe("app/entry.mjs");
      expect(seaConfig.disableExperimentalSEAWarning).toBe(true);

      const vendorManifest = JSON.parse(
        await readFile(join(target.outputDir, "native/vendor-sdk-manifest.json"), "utf8"),
      );
      expect(vendorManifest.platform).toBe(target.platform);
      expect(Array.isArray(vendorManifest.libraries)).toBe(true);
      expect(vendorManifest.libraries.length).toBeGreaterThan(0);

      // Strictly verify zero Electron or Chromium runtime files are packaged.
      const forbidden = files.filter((f) =>
        /(electron|chromium|chrome_100|icudtl\.dat|libffmpeg|v8_context_snapshot)/i.test(f),
      );
      expect(forbidden).toEqual([]);
    }

    expect(await stat(join(linux?.outputDir ?? "", "launch.sh"))).toBeTruthy();
    expect(await stat(join(win32?.outputDir ?? "", "launch.cmd"))).toBeTruthy();
    if (process.platform === "linux") {
      expect(await stat(join(linux?.outputDir ?? "", "native/icicle-desktop.node"))).toBeTruthy();
    }
  });
});
