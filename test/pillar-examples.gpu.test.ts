/**
 * Headless acceptance suite for the three engine-pillar examples (`virtual-geometry`,
 * `realtime-gi`, and `particles`) driven through the `icicle` CLI.
 */
import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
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
  child.stdout.on("data", (chunk) => (stdout += chunk));
  child.stderr.resume();
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  return { code, out: JSON.parse(stdout) };
}

test("virtual-geometry example exposes its schema and passes headless Visibility Buffer checks", async () => {
  const project = "examples/virtual-geometry";
  const schema = await icicle("schema", `${project}/src/game.ts`);
  expect(schema.code).toBe(0);
  expect(Object.keys(schema.out.registry.components)).toEqual(
    expect.arrayContaining(["vg.Spin", "vg.OrbitCamera", "icicle.Camera", "icicle.MeshRenderer"]),
  );

  const run = await icicle("run", project, "--script", `${project}/checks.irun`);
  expect(run.out.errors).toEqual([]);
  expect(run.code).toBe(0);
  expect(run.out.worldHash).toMatch(/^[0-9a-f]{16}$/);
  expect(run.out.expects.every((e: { ok: boolean }) => e.ok)).toBe(true);
  expect(run.out.perf.counters["icicle.render.instances"]).toBe(12);

  // Lit, clusters, lod, and triangles view mode screenshots must all be written and distinct.
  const shots = await Promise.all(
    ["vg-lit.png", "vg-clusters.png", "vg-lod.png", "vg-triangles.png"].map((name) =>
      readFile(join(root, project, ".icicle/out", name)),
    ),
  );
  const uniqueBytes = new Set(shots.map((b) => b.toString("base64")));
  expect(uniqueBytes.size).toBe(4);
}, 60_000);

test("realtime-gi example exposes its schema and passes headless DDGI and Global SDF checks", async () => {
  const project = "examples/realtime-gi";
  const schema = await icicle("schema", `${project}/src/game.ts`);
  expect(schema.code).toBe(0);
  expect(Object.keys(schema.out.registry.components)).toEqual(
    expect.arrayContaining(["atrium.Oscillate", "atrium.Spin", "icicle.Camera"]),
  );
  expect(Object.keys(schema.out.registry.resources)).toEqual(
    expect.arrayContaining(["icicle.GlobalIllumination"]),
  );

  const run = await icicle("run", project, "--script", `${project}/checks.irun`);
  expect(run.out.errors).toEqual([]);
  expect(run.code).toBe(0);
  expect(run.out.worldHash).toMatch(/^[0-9a-f]{16}$/);
  expect(run.out.expects.every((e: { ok: boolean }) => e.ok)).toBe(true);

  const shots = await Promise.all(
    ["gi-lit.png", "gi-irradiance.png", "gi-probes.png", "gi-global-sdf.png"].map((name) =>
      readFile(join(root, project, ".icicle/out", name)),
    ),
  );
  const uniqueBytes = new Set(shots.map((b) => b.toString("base64")));
  expect(uniqueBytes.size).toBe(4);
}, 60_000);

test("particles example exposes its schema and passes headless GPU simulation, burst, and SDF collision checks", async () => {
  const project = "examples/particles";
  const schema = await icicle("schema", `${project}/src/game.ts`);
  expect(schema.code).toBe(0);
  expect(Object.keys(schema.out.registry.components)).toEqual(
    expect.arrayContaining([
      "vfx.WindSway",
      "icicle.ParticleSystem",
      "icicle.ParticleForceField",
      "icicle.Camera",
    ]),
  );

  const run = await icicle("run", project, "--script", `${project}/checks.irun`);
  expect(run.out.errors).toEqual([]);
  expect(run.code).toBe(0);
  expect(run.out.worldHash).toMatch(/^[0-9a-f]{16}$/);
  expect(run.out.expects.every((e: { ok: boolean }) => e.ok)).toBe(true);
  expect(run.out.perf.counters["icicle.particles.emitters"]).toBe(7);
  expect(run.out.perf.counters["icicle.particles.draws"]).toBe(7);

  const shots = await Promise.all(
    ["particles-lit.png", "particles-global-sdf.png"].map((name) =>
      readFile(join(root, project, ".icicle/out", name)),
    ),
  );
  expect(shots[0]?.equals(shots[1] as Buffer)).toBe(false);
}, 60_000);
