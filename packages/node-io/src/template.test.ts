import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { expect, onTestFinished, test } from "vitest";
import { copyProjectTemplate, listProjectTemplates } from "./index.ts";

async function tempDir() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-node-io-template-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("listProjectTemplates returns sorted subdirectory names and empty array for missing directory", async () => {
  const base = await tempDir();
  await mkdir(join(base, "3d"));
  await mkdir(join(base, "2d"));
  await writeFile(join(base, "README.md"), "ignore");

  expect(await listProjectTemplates(base)).toEqual(["2d", "3d"]);
  expect(await listProjectTemplates(join(base, "missing"))).toEqual([]);
});

test("copyProjectTemplate copies a template creating missing parents and skipping tooling directories", async () => {
  const base = await tempDir();
  const templates = join(base, "node_modules", "pkg", "templates");
  const files = [
    "project.icicle",
    "src/game.ts",
    ".icicle/tsconfig.json",
    "dist/bundle.js",
    "node_modules/dep/index.js",
  ];
  for (const file of files) {
    await mkdir(dirname(join(templates, "tiny", file)), { recursive: true });
    await writeFile(join(templates, "tiny", file), file);
  }

  const dest = join(base, "out", "nested", "my-game");
  const result = await copyProjectTemplate(templates, "tiny", dest);
  expect(result).toEqual({ ok: true, dir: dest });
  expect((await readdir(dest)).sort()).toEqual(["project.icicle", "src"]);
  expect(await readFile(join(dest, "src", "game.ts"), "utf8")).toBe("src/game.ts");
});

test("copyProjectTemplate rejects unknown or escaping template names without creating the target", async () => {
  const base = await tempDir();
  const templates = join(base, "templates");
  await mkdir(join(templates, "3d"), { recursive: true });
  await mkdir(join(templates, "2d"), { recursive: true });
  await writeFile(join(templates, "3d", "project.icicle"), "ok");

  const target = join(base, "new-proj");
  for (const name of ["", ".", "..", "3D", "../templates/3d", "3d/../2d", join(templates, "3d")]) {
    expect(await copyProjectTemplate(templates, name, target), name).toEqual({
      ok: false,
      reason: "bad-template",
      available: ["2d", "3d"],
    });
  }
  await expect(readdir(target)).rejects.toMatchObject({ code: "ENOENT" });
});

test("copyProjectTemplate rejects non-empty targets and allows existing empty directories", async () => {
  const base = await tempDir();
  const templates = join(base, "templates");
  await mkdir(join(templates, "3d"), { recursive: true });
  await writeFile(join(templates, "3d", "project.icicle"), "template");

  const nonEmpty = join(base, "occupied");
  await mkdir(nonEmpty);
  await writeFile(join(nonEmpty, "mine.txt"), "keep");
  expect(await copyProjectTemplate(templates, "3d", nonEmpty)).toEqual({
    ok: false,
    reason: "not-empty",
  });
  expect(await readdir(nonEmpty)).toEqual(["mine.txt"]);
  expect(await readFile(join(nonEmpty, "mine.txt"), "utf8")).toBe("keep");

  const empty = join(base, "empty");
  await mkdir(empty);
  expect(await copyProjectTemplate(templates, "3d", empty)).toEqual({ ok: true, dir: empty });
  expect(await readFile(join(empty, "project.icicle"), "utf8")).toBe("template");
});

test("multi-root template discovery skips non-project packages and turns monorepo examples into standalone Projects", async () => {
  const base = await tempDir();
  const templates = join(base, "templates");
  const examples = join(base, "examples");
  await mkdir(join(templates, "3d"), { recursive: true });
  await writeFile(join(templates, "3d", "project.icicle"), "t3d");
  // Non-project example (has package.json, no project.icicle) is skipped.
  await mkdir(join(examples, "hello"), { recursive: true });
  await writeFile(join(examples, "hello", "package.json"), "{}");
  // Project example (has both package.json and project.icicle) is included and sanitized on copy.
  const exFiles = [
    "project.icicle",
    "index.html",
    "src/game.ts",
    "assets/scenes/main.scene",
    "package.json",
    "vite.config.ts",
    "tsconfig.json",
    "tsconfig.workspace.json",
    "scripts/generate-assets.ts",
    "__golden__/end.png",
    ".tsbuild/info",
    ".icicle/cache/x",
    "dist/out.js",
  ];
  for (const file of exFiles) {
    await mkdir(dirname(join(examples, "particles", file)), { recursive: true });
    await writeFile(join(examples, "particles", file), file);
  }

  expect(await listProjectTemplates([templates, examples])).toEqual(["3d", "particles"]);

  const dest = join(base, "out-particles");
  const copied = await copyProjectTemplate([templates, examples], "particles", dest);
  expect(copied).toEqual({ ok: true, dir: dest });
  expect((await readdir(dest)).sort()).toEqual([
    ".gitattributes",
    ".gitignore",
    ".vscode",
    "assets",
    "index.html",
    "project.icicle",
    "src",
    "tsconfig.json",
  ]);
  expect(JSON.parse(await readFile(join(dest, "tsconfig.json"), "utf8"))).toEqual({
    extends: "./.icicle/tsconfig.json",
    include: ["src"],
  });
  // As a Project Template has them.
  const template = new URL("../../../templates/3d/", import.meta.url);
  for (const file of [".gitattributes", ".gitignore", ".vscode/settings.json"]) {
    expect(await readFile(join(dest, file), "utf8")).toBe(
      await readFile(new URL(file, template), "utf8"),
    );
  }
});
