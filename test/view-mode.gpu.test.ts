import { fileURLToPath } from "node:url";
import type { CapabilityTier } from "@icicle-engine/gpu";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { Renderer } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { needT2, unsafeGpu } from "./t2-gpu.ts";
import { gpuAt } from "./tier-gpu.ts";
import {
  gray,
  modeScene,
  pixel,
  spriteScene,
  viewModeProperties,
  wireframeProperties,
} from "./view-mode-scene.ts";

test("each View Mode of the 3D path shows its debug image, as the golden images have it", async () => {
  const scene = await modeScene(navigator.gpu);
  const shots = await viewModeProperties(scene);
  for (const mode of ["unlit", "lighting", "normals", "depth", "instances"] as const) {
    const golden = fileURLToPath(new URL(`golden/view-mode-${mode}.png`, import.meta.url));
    const result = await expectGolden(shots[mode] as RgbaImage, golden);
    expect(result.status, mode).toMatch(/^(match|updated)$/);
  }
  await scene.app.dispose();
});

test("a 2D View shows Instances in color on black and stays lit in a mode its path cannot show", async () => {
  const { app, shot } = await spriteScene(navigator.gpu);
  const lit = await shot("lit");
  const instances = await shot("instances");
  expect(pixel(instances, 0, 0)).toEqual([0, 0, 0, 255]);
  const [left, right] = [pixel(instances, 16, 16), pixel(instances, 48, 16)];
  expect(gray(left)).toBe(false);
  expect(left).not.toEqual(right);
  expect(left).not.toEqual(pixel(lit, 16, 16));
  expect((await shot("normals")).data).toEqual(lit.data);
  expect((await shot("depth")).data).toEqual(lit.data);
  await app.dispose();
});

/** Asserts the wireframe modes on `gpu`, at `tier`, as the golden images have them; returns the scene still open. */
async function wireframes(gpu: GPU, tier: CapabilityTier) {
  const scene = await modeScene(gpu);
  expect(scene.app.world.resource(Renderer)?.session.tier).toBe(tier);
  const shots = await wireframeProperties(scene);
  for (const mode of ["wireframe", "litWireframe"] as const) {
    const golden = fileURLToPath(new URL(`golden/view-mode-${mode}.png`, import.meta.url));
    // Edge coverage comes from fwidth, whose precision varies by GPU by a few levels; a missing edge is far more.
    const result = await expectGolden(shots[mode], golden, { threshold: 16 / 255 });
    expect(result.status, `${mode} at ${tier}`).toMatch(/^(match|updated)$/);
  }
  return scene;
}

for (const tier of ["T0", "T1"] as const) {
  test(`Wireframe and Lit Wireframe draw every opaque triangle's edges at ${tier}, as the golden images have them`, async () => {
    const scene = await wireframes(gpuAt(tier), tier);
    await scene.app.dispose();
  });
}

test("Wireframe and Lit Wireframe draw every opaque triangle's edges at T2, in no more multi-draws than the prepass", async (context) => {
  await needT2(context);
  const scene = await wireframes(unsafeGpu, "T2");
  // The last screenshot left the View in Lit Wireframe.
  scene.app.step(1 / 60);
  const { passes } = await scene.client.call("render.graph_snapshot", {});
  const [prepass, wireframe] = ["prepass", "wireframe"].map((id) =>
    passes.find((p) => p.id.endsWith(`/${id}`)),
  );
  expect(wireframe?.drawBuckets).toEqual(prepass?.drawBuckets);
  expect(wireframe?.draws).toBeGreaterThan(0);
  expect(wireframe?.draws).toBeLessThanOrEqual(prepass?.draws ?? 0);
  await scene.app.dispose();
});
