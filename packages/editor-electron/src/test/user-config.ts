import { mkdtemp, rm } from "node:fs/promises";
import { homedir, tmpdir } from "node:os";
import { join } from "node:path";
import { afterAll, expect } from "vitest";
import { userConfigDir } from "../user-dir.ts";

// Every Editor a test serves keeps the user's own files in a new directory, never the real user's.
const dir = await mkdtemp(join(tmpdir(), "icicle-config-"));
process.env.ICICLE_CONFIG_DIR = dir;
expect(userConfigDir(process.env, process.platform, homedir()).startsWith(tmpdir())).toBe(true);
afterAll(() => rm(dir, { recursive: true, force: true }));
