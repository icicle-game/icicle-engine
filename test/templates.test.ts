import { readdir, readFile } from "node:fs/promises";
import { expect, test } from "vitest";

const templates = new URL("../templates/", import.meta.url);

test("the Project Templates share their manifest, .gitignore, .gitattributes, editor settings and tsconfig.json byte for byte", async () => {
  const ids = await readdir(templates);
  expect(ids.sort()).toEqual(["2d", "3d"]);
  for (const file of [
    "project.icicle",
    ".gitignore",
    ".gitattributes",
    ".vscode/settings.json",
    "tsconfig.json",
  ]) {
    const [first, ...rest] = await Promise.all(
      ids.map((id) => readFile(new URL(`${id}/${file}`, templates), "utf8")),
    );
    expect(first).not.toBe("");
    for (const other of rest) expect(other, file).toBe(first);
  }
});
