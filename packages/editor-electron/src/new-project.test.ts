import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { projectTemplates } from "@icicle-engine/editor/templates";
import { listProjectTemplates } from "@icicle-engine/node-io";
import { expect, onTestFinished, test } from "vitest";
import { createProject } from "./new-project.ts";
import { tree } from "./test/tree.ts";

const templates = new URL("../../../templates/", import.meta.url);
const examples = new URL("../../../examples/", import.meta.url);

/** A new directory to create Projects in, removed when the test ends. */
async function parent() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-new-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("a new Project is a copy of its Project Template, in a directory that may be there but empty", async () => {
  const where = await parent();
  await mkdir(join(where, "cube"));

  const cube = await createProject({ parent: where, name: "  cube  ", template: "3d" });
  expect(cube).toEqual({ dir: join(where, "cube") });
  expect(await tree(join(where, "cube"))).toEqual(
    await tree(fileURLToPath(new URL("3d/", templates))),
  );

  const disc = await createProject({ parent: where, name: "disc", template: "2d" });
  expect(disc).toEqual({ dir: join(where, "disc") });
  expect(await tree(join(where, "disc"))).toEqual(
    await tree(fileURLToPath(new URL("2d/", templates))),
  );
});

test("a template that is not a directory of the templates, or would lead out of them, is refused and creates nothing", async () => {
  const where = await parent();
  const here = fileURLToPath(new URL("3d/", templates));
  for (const template of ["3D", "", "..", "../templates/3d", "3d/../2d", here, `${here}/`]) {
    expect(await createProject({ parent: where, name: "game", template }), template).toEqual({
      error: "bad-template",
    });
  }
  expect(await readdir(where)).toEqual([]);
});

test("a name that would be no folder name on Windows is refused on every platform, and nothing is created", async () => {
  const where = await parent();
  const refused = ["", "   ", ".", "..", "game.", "  game.  ", "a".repeat(65)];
  for (const sign of '<>:"/\\|?*') refused.push(`a${sign}b`);
  for (let c = 0; c < 32; c++) refused.push(`a${String.fromCharCode(c)}b`);
  for (const name of refused) {
    expect(
      await createProject({ parent: where, name, template: "3d" }),
      JSON.stringify(name),
    ).toEqual({
      error: "bad-name",
    });
  }
  expect(await readdir(where)).toEqual([]);

  // The longest name, and any character but those.
  const name = "a".repeat(64);
  expect(await createProject({ parent: where, name, template: "3d" })).toEqual({
    dir: join(where, name),
  });
  expect(await createProject({ parent: where, name: "我的 game.v2", template: "3d" })).toEqual({
    dir: join(where, "我的 game.v2"),
  });
});

test("a location that is not a directory there already is refused, and nothing is made for it", async () => {
  const where = await parent();
  await writeFile(join(where, "file"), "");
  for (const location of ["", "games", join(where, "missing"), join(where, "file")]) {
    expect(
      await createProject({ parent: location, name: "game", template: "3d" }),
      location,
    ).toEqual({ error: "bad-parent" });
  }
  expect(existsSync(join(process.cwd(), "games", "game"))).toBe(false);
  expect(await readdir(where)).toEqual(["file"]);
});

test("a folder of that name that is there and not empty is left as it was", async () => {
  const where = await parent();
  await mkdir(join(where, "game"));
  await writeFile(join(where, "game", "mine.txt"), "mine");

  expect(await createProject({ parent: where, name: "game", template: "3d" })).toEqual({
    error: "exists",
  });
  expect(await tree(join(where, "game"))).toEqual({ "mine.txt": Buffer.from("mine") });
});

test("what keeps the copy from being made is reported as a failure, with the system's message", async () => {
  const where = await parent();
  await writeFile(join(where, "game"), "a file where the folder should go");

  const result = await createProject({ parent: where, name: "game", template: "3d" });
  expect(result).toEqual({ error: "failed", message: expect.stringContaining("EEXIST") });
  expect(await readFile(join(where, "game"), "utf8")).toBe("a file where the folder should go");
});

test("of several reasons at once, the one named is the template's, then the name's, the location's and the folder's", async () => {
  const where = await parent();
  await mkdir(join(where, "game"));
  await writeFile(join(where, "game", "mine.txt"), "mine");
  const game = { name: "game", parent: where };

  expect(await createProject({ ...game, template: "3D" })).toEqual({ error: "bad-template" });
  expect(await createProject({ ...game, template: "3d", name: "." })).toEqual({
    error: "bad-name",
  });
  expect(await createProject({ ...game, template: "3d", parent: "" })).toEqual({
    error: "bad-parent",
  });
  expect(await createProject({ ...game, template: "3d" })).toEqual({ error: "exists" });
});

test("the templates are those of `templates`, and what the Editor or a release build left in one is not copied", async () => {
  const where = await parent();
  const others = await mkdtemp(join(tmpdir(), "icicle-templates-"));
  onTestFinished(() => rm(others, { recursive: true, force: true }));
  const left = [".icicle/tsconfig.json", "dist/game.js", "node_modules/pkg/index.js"];
  for (const file of ["project.iproject", ...left]) {
    await mkdir(dirname(join(others, "tiny", file)), { recursive: true });
    await writeFile(join(others, "tiny", file), file);
  }

  const created = await createProject(
    { parent: where, name: "tiny", template: "tiny" },
    pathToFileURL(`${others}/`),
  );
  expect(created).toEqual({ dir: join(where, "tiny") });
  expect(await tree(join(where, "tiny"))).toEqual({
    "project.iproject": Buffer.from("project.iproject"),
  });
});

test("the start screen's template list matches the available templates and Project examples", async () => {
  const dirs = await listProjectTemplates([fileURLToPath(templates), fileURLToPath(examples)]);
  expect([...projectTemplates].sort()).toEqual(dirs);
});

test("creating a Project from a built-in example strips monorepo scaffolding and writes a standalone tsconfig", async () => {
  const where = await parent();
  const created = await createProject({ parent: where, name: "vfx-demo", template: "particles" });
  expect(created).toEqual({ dir: join(where, "vfx-demo") });
  const files = await readdir(join(where, "vfx-demo"));
  expect(files).toContain("project.iproject");
  expect(files).toContain("src");
  expect(files).toContain("assets");
  expect(files).not.toContain("package.json");
  expect(files).not.toContain("vite.config.ts");
  expect(files).not.toContain("scripts");
  expect(JSON.parse(await readFile(join(where, "vfx-demo", "tsconfig.json"), "utf8"))).toEqual({
    extends: "./.icicle/tsconfig.json",
    include: ["src"],
  });
});

test("a template is copied whole wherever the templates are, such as under a `node_modules` directory of their own", async () => {
  const where = await parent();
  const others = await mkdtemp(join(tmpdir(), "icicle-templates-"));
  onTestFinished(() => rm(others, { recursive: true, force: true }));
  const templates = pathToFileURL(`${others}/node_modules/anywhere/templates/`);
  const tiny = fileURLToPath(new URL("tiny/", templates));
  await mkdir(tiny, { recursive: true });
  await writeFile(join(tiny, "project.iproject"), "format");

  const created = await createProject({ parent: where, name: "tiny", template: "tiny" }, templates);
  expect(created).toEqual({ dir: join(where, "tiny") });
  expect(await tree(join(where, "tiny"))).toEqual({
    "project.iproject": Buffer.from("format"),
  });
});
