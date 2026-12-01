import { spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdir, mkdtemp } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, onTestFinished, test } from "vitest";
import { setup, tempVariable } from "./setup/temp-root.ts";

test("a test run fails when it leaves a temporary directory behind, whatever other processes keep beside the run's own", async () => {
  const shared = await mkdtemp(join(tmpdir(), "icicle-shared-"));
  const before = process.env[tempVariable];
  onTestFinished(() => {
    process.env[tempVariable] = before;
  });
  process.env[tempVariable] = shared;
  const teardown = setup();
  expect(tmpdir().startsWith(join(shared, "icicle-tests-"))).toBe(true);
  await mkdir(join(shared, "icicle-of-another-session"));
  await mkdir(join(tmpdir(), "playwright_profile"));
  teardown();
  await mkdtemp(join(tmpdir(), "icicle-left-"));
  expect(teardown).toThrow(/left temporary directories behind: icicle-left-\w+$/);
});

test.each(["", "process.exit(1);", "throw new Error();"])(
  "the run's temporary directory goes when its process ends, and nothing beside it: %j",
  async (end) => {
    const shared = await mkdtemp(join(tmpdir(), "icicle-shared-"));
    const other = join(shared, "icicle-of-another-session");
    await mkdir(other);
    const run = `
      import { mkdtempSync } from "node:fs";
      import { tmpdir } from "node:os";
      import { join } from "node:path";
      import { setup } from ${JSON.stringify(new URL("./setup/temp-root.ts", import.meta.url).href)};
      setup();
      mkdtempSync(join(tmpdir(), "icicle-left-"));
      console.log(tmpdir());
      ${end}`;
    const { stdout } = spawnSync(process.execPath, ["--input-type=module", "--eval", run], {
      env: { ...process.env, [tempVariable]: shared },
      encoding: "utf8",
    });
    const root = stdout.trim();
    expect(root.startsWith(join(shared, "icicle-tests-"))).toBe(true);
    expect([existsSync(root), existsSync(other)]).toEqual([false, true]);
  },
);
