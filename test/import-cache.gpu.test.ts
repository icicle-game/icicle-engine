import { spawn } from "node:child_process";
import { mkdtemp, readdir, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable } from "@icicle-engine/core";
import { tomlText } from "@icicle-engine/core";
import { expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));
const bin = join(root, "packages/cli/src/bin.ts");
const project = "examples/showcase";
const cache = join(root, project, ".icicle/cache/imports");

// biome-ignore lint/suspicious/noExplicitAny: the CLI prints untyped JSON.
async function icicle(...args: string[]): Promise<{ code: Nullable<number>; out: any }> {
  const child = spawn(process.execPath, [bin, ...args], { cwd: root });
  let stdout = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  child.stderr.resume();
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  return { code, out: JSON.parse(stdout) };
}

const records = async () =>
  Promise.all(
    (await readdir(cache)).sort().map(async (name) => {
      const file = join(cache, name);
      return { name, bytes: await readFile(file), mtime: (await stat(file)).mtimeMs };
    }),
  );

test("a second icicle run of the showcase loads its imports from the Import Cache, leaving it as it was, to the same World Hash", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-cache-"));
  const script = join(dir, "cached.run.toml");
  const ref = "icicle.mesh:assets/models/props.glb#mesh/Box";
  await writeFile(
    script,
    tomlText({
      format: "icicle.run@1",
      steps: [{ frame: 1, call: "asset.info", params: { ref }, expect: { cached: true } }],
    }),
  );
  const first = await icicle("run", project, "--seed", "7", "--frames", "2");
  expect(first.code).toBe(0);
  const before = await records();
  expect(before.length).toBeGreaterThan(0);

  const second = await icicle("run", project, "--seed", "7", "--frames", "2", "--script", script);
  expect(second.out.errors).toEqual([]);
  expect(second.out.expects).toEqual([{ index: 0, ok: true }]);
  expect(second.out.worldHash).toBe(first.out.worldHash);
  expect(await records()).toEqual(before);
  await rm(dir, { recursive: true });
}, 60_000);
