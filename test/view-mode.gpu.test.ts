import { fileURLToPath } from "node:url";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { expect, test } from "vitest";
import { gray, modeScene, pixel, spriteScene, viewModeProperties } from "./view-mode-scene.ts";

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
