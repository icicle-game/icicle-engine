/**
 * Headless acceptance of the `swarm` and `physics-pile` examples, driven through the `icicle` CLI:
 * their checks, Golden Images, and the same World on the Single-Thread and the Parallel Executor.
 */
import { spawn } from "node:child_process";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable } from "@icicle-engine/core";
import { expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));
const bin = join(root, "packages/cli/src/bin.ts");

// biome-ignore lint/suspicious/noExplicitAny: the CLI prints untyped JSON.
async function icicle(...args: string[]): Promise<{ code: Nullable<number>; out: any }> {
  const child = spawn(process.execPath, [bin, ...args], { cwd: root });
  let stdout = "";
  let stderr = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  child.stderr.on("data", (chunk) => (stderr += chunk));
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  if (!stdout.trim()) {
    throw new Error(`icicle exited ${String(code)} with empty stdout. stderr:\n${stderr}`);
  }
  return { code, out: JSON.parse(stdout) };
}

const examples = [
  {
    name: "swarm",
    components: ["swarm.School", "swarm.Creature", "icicle.Sprite", "icicle.Camera"],
    shots: ["60:gather", "90:scatter"],
    // Many overlapping sprites accumulate up to 5/255 rounding across Mesa/LLVM versions.
    tolerance: "0.02,0.005",
  },
  {
    name: "physics-pile",
    components: ["pile.Pile", "pile.Block", "icicle.RigidBody", "icicle.MeshRenderer"],
    shots: ["1:stacked", "120:struck"],
  },
];

for (const { name, components, shots, tolerance } of examples) {
  const project = `examples/${name}`;
  const run = (...flags: string[]) =>
    icicle(
      ...["run", project, "--seed", "7", "--frames", "120", "--script", `${project}/checks.run`],
      ...["--config", 'icicle.render={"width":320,"height":180}', ...flags],
    );

  test(`${name} exposes its schema, passes its checks and matches its Golden Images`, async () => {
    const schema = await icicle("schema", project);
    expect(schema.code).toBe(0);
    expect(Object.keys(schema.out.registry.components)).toEqual(expect.arrayContaining(components));

    const { code, out } = await run(
      ...shots.flatMap((shot) => ["--shot", shot]),
      ...["--golden", `${project}/__golden__`, "--executor", "parallel"],
      ...(tolerance ? ["--tolerance", tolerance] : []),
    );
    expect(out.errors).toEqual([]);
    expect(out.expects.filter((e: { ok: boolean }) => !e.ok)).toEqual([]);
    expect(code).toBe(0);
    expect(out.shots).toHaveLength(shots.length);
    for (const shot of out.shots) {
      expect(shot.likelyBlank).toBe(false);
      // No shader failed to compile.
      expect(shot).not.toHaveProperty("failedPipelines");
      expect(shot.golden.status).toMatch(/^(match|updated)$/);
    }
  }, 120_000);

  test(`${name} reaches the same World Hash after 120 Steps on the Single-Thread Executor and Task Pools of 1 and 4`, async () => {
    const runs = await Promise.all([
      run("--executor", "single"),
      run("--executor", "parallel", "--threads", "1"),
      run("--executor", "parallel", "--threads", "4"),
    ]);
    const hash = runs[0]?.out.worldHash;
    expect(hash).toMatch(/^[0-9a-f]{16}$/);
    expect(runs.map((r) => [r.code, r.out.frames, r.out.worldHash, r.out.errors])).toEqual(
      runs.map(() => [0, 120, hash, []]),
    );
  }, 120_000);
}
