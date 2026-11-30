import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, expect, test } from "vitest";
import { shotFiles } from "./editor-shot.ts";

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-shot-files-"));
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

test("a shot reads which Hierarchy rows the Project keeps open, and writes the Project nothing", async () => {
  const file = join(dir, ".icicle", "editor", "hierarchy.toml");
  await mkdir(join(dir, ".icicle", "editor"), { recursive: true });
  await writeFile(file, 'expanded = ["room"]\n');
  const { hierarchy } = shotFiles(dir);
  expect(await hierarchy?.read()).toBe('expanded = ["room"]\n');
  await hierarchy?.write('expanded = ["room", "wall"]\n');
  expect(await readFile(file, "utf8")).toBe('expanded = ["room"]\n');
});
