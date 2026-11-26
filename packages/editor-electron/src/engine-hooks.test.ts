import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { expect, test } from "vitest";
import { outsideProject, testProject } from "./test/outside-project.ts";

const hooks = fileURLToPath(new URL("./engine-hooks.ts", import.meta.url));
const cli = fileURLToPath(new URL("../../cli/src/bin.ts", import.meta.url));

/** The Run Result of a parallel Headless run of `project` in host Node, with `execArgv` first. */
async function run(project: string, execArgv: string[] = []) {
  const args = [...execArgv, cli, "run", project, "--threads", "4", "--executor", "parallel"];
  const { stdout } = await promisify(execFile)(process.execPath, args);
  return JSON.parse(stdout);
}

test("a Project without node_modules runs headless on the Bundled Engine through the resolve hooks, Task Pool Workers too", {
  timeout: 60_000,
}, async () => {
  const project = await outsideProject();
  const [outside, inside] = await Promise.all([
    run(project, ["--import", hooks]),
    run(testProject),
  ]);
  expect(outside).toMatchObject({ ok: true, errors: [], executor: "parallel", threads: 4 });
  expect(outside.worldHash).toBe(inside.worldHash);
});
