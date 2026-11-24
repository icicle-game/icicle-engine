import { expect, test } from "vitest";
import {
  gray,
  modeScene,
  pixel,
  spriteScene,
  viewModeProperties,
  wireframeProperties,
} from "./view-mode-scene.ts";

test("each View Mode of the 3D path shows its debug image on the page's GPU", async () => {
  const scene = await modeScene(navigator.gpu);
  await viewModeProperties(scene);
  await scene.app.dispose();
});

test("Wireframe and Lit Wireframe draw every opaque triangle's edges on the page's GPU", async () => {
  const scene = await modeScene(navigator.gpu);
  await wireframeProperties(scene);
  await scene.app.dispose();
});

test("a 2D View shows Instances in color on black on the page's GPU", async () => {
  const { app, shot } = await spriteScene(navigator.gpu);
  const instances = await shot("instances");
  expect(pixel(instances, 0, 0)).toEqual([0, 0, 0, 255]);
  expect(gray(pixel(instances, 16, 16))).toBe(false);
  await app.dispose();
});
