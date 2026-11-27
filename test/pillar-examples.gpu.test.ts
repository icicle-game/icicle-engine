/**
 * Headless acceptance suite for the three engine-pillar examples (`virtual-geometry`,
 * `realtime-gi`, and `particles`) driven through the `icicle` CLI.
 */
import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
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

interface ExampleSpec {
  readonly project: string;
  readonly components: readonly string[];
  readonly resources?: Optional<readonly string[]>;
  readonly counters?: Optional<Readonly<Record<string, number>>>;
  readonly screenshots: readonly string[];
}

async function verifyExample(spec: ExampleSpec): Promise<void> {
  const schema = await icicle("schema", `${spec.project}/src/game.ts`);
  expect(schema.code).toBe(0);
  expect(Object.keys(schema.out.registry.components)).toEqual(
    expect.arrayContaining([...spec.components]),
  );
  if (spec.resources) {
    expect(Object.keys(schema.out.registry.resources)).toEqual(
      expect.arrayContaining([...spec.resources]),
    );
  }

  const run = await icicle("run", spec.project, "--script", `${spec.project}/checks.irun`);
  expect(run.out.errors).toEqual([]);
  expect(run.code).toBe(0);
  expect(run.out.worldHash).toMatch(/^[0-9a-f]{16}$/);
  expect(run.out.expects.every((e: { ok: boolean }) => e.ok)).toBe(true);
  if (spec.counters) {
    for (const [name, expected] of Object.entries(spec.counters)) {
      expect(run.out.perf.counters[name]).toBe(expected);
    }
  }

  const shots = await Promise.all(
    spec.screenshots.map((name) => readFile(join(root, spec.project, ".icicle/out", name))),
  );
  expect(new Set(shots.map((b) => b.toString("base64"))).size).toBe(spec.screenshots.length);
}

test("virtual-geometry example exposes its schema and passes headless Visibility Buffer checks", async () => {
  await verifyExample({
    project: "examples/virtual-geometry",
    components: ["vg.Spin", "vg.OrbitCamera", "icicle.Camera", "icicle.MeshRenderer"],
    counters: { "icicle.render.instances": 12 },
    screenshots: ["vg-lit.png", "vg-clusters.png", "vg-lod.png", "vg-triangles.png"],
  });
}, 60_000);

test("realtime-gi example exposes its schema and passes headless DDGI and Global SDF checks", async () => {
  await verifyExample({
    project: "examples/realtime-gi",
    components: ["atrium.Oscillate", "atrium.Spin", "icicle.Camera"],
    resources: ["icicle.GlobalIllumination"],
    screenshots: ["gi-lit.png", "gi-irradiance.png", "gi-probes.png", "gi-global-sdf.png"],
  });
}, 60_000);

test("particles example exposes its schema and passes headless GPU simulation, burst, and SDF collision checks", async () => {
  await verifyExample({
    project: "examples/particles",
    components: [
      "vfx.WindSway",
      "icicle.ParticleSystem",
      "icicle.ParticleForceField",
      "icicle.Camera",
    ],
    counters: { "icicle.particles.emitters": 7, "icicle.particles.draws": 7 },
    screenshots: ["particles-lit.png", "particles-global-sdf.png"],
  });
}, 60_000);
