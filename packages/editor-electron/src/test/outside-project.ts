import { cp, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { fileURLToPath } from "node:url";
import { onTestFinished } from "vitest";

/** The repository's test Project. */
export const testProject: string = fileURLToPath(
  new URL("../../../../test/editor-project", import.meta.url),
);

/**
 * A copy of the test Project outside the repository, as a user's Project: no `package.json`, no
 * `node_modules` anywhere above it. Removed when the test ends.
 */
export async function outsideProject(): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), "icicle-outside-project-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  // Without what earlier runs left in the repository's copy.
  const left = new Set([".icicle", "node_modules"]);
  await cp(testProject, dir, { recursive: true, filter: (file) => !left.has(basename(file)) });
  return dir;
}
