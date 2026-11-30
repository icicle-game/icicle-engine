import { execFile } from "node:child_process";
import { readdirSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { isAssetId, projectManifestFile } from "@icicle-engine/core";
import { expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));

/** Every file of the repository outside dot directories, dependencies and builds. */
function files(dir = root): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    if (entry.name.startsWith(".") || ["node_modules", "dist", "baked"].includes(entry.name))
      return [];
    const path = join(dir, entry.name);
    return entry.isDirectory() ? files(path) : [path];
  });
}

const all = files();
const projects = all
  .filter((path) => path.endsWith(`/${projectManifestFile}`))
  .map((path) => relative(root, dirname(path)));

test("every example, Project Template and test Project is checked", () => {
  expect(projects).toEqual(
    expect.arrayContaining([
      "examples/showcase",
      "templates/2d",
      "templates/3d",
      "test/project-page",
    ]),
  );
});

test.concurrent.each(projects)(
  "every file of %s has an Asset Id and every reference one that a file has",
  async (project) => {
    // In a Node process of its own, which takes a Game as the Engine does.
    const bin = join(root, "packages/cli/src/bin.ts");
    const args = [bin, "ids", join(root, project), "--check"];
    expect(await promisify(execFile)(process.execPath, args)).toMatchObject({ stderr: "" });
  },
);

test("no file's name reads as an Asset Id, so a reference by path never does", () => {
  expect(
    all.map((path) => relative(root, path)).filter((path) => path.split("/").some(isAssetId)),
  ).toEqual([]);
});
