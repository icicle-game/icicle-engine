import { afterAll, beforeAll } from "bun:test";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import "./bun-test-compat.ts";
import { tempVariable } from "./temp-root.ts";

process.env.ICICLE_CHECK_BOUNDARIES = "1";

const root = tmpdir();
let dir = "";
beforeAll(() => {
  dir = mkdtempSync(join(root, "icicle-test-"));
  process.env[tempVariable] = dir;
});
afterAll(() => {
  if (!dir) return;
  process.env[tempVariable] = root;
  rmSync(dir, { recursive: true, force: true, maxRetries: 10 });
  dir = "";
});
