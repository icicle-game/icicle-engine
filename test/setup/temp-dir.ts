/** Gives a test file a temporary directory of its own, removed after its last test and hook. */
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { afterAll, beforeAll, expect } from "vitest";
import { tempVariable } from "./temp-root.ts";

const root = tmpdir();
let dir: string;
// In a hook: a file whose tests are all skipped runs neither this one nor the one that removes it.
beforeAll(() => {
  dir = mkdtempSync(join(root, `icicle-${basename(expect.getState().testPath ?? "test")}-`));
  process.env[tempVariable] = dir;
});
afterAll(() => {
  process.env[tempVariable] = root;
  rmSync(dir, { recursive: true, force: true, maxRetries: 10 });
});
