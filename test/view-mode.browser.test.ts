import { afterAll, beforeAll, expect, test } from "vitest";
import {
  gray,
  type ModeScene,
  modeScene,
  pixel,
  spriteScene,
  viewModeProperties,
  wireframeProperties,
} from "./view-mode-scene.ts";

// Compiling the 3D path's pipelines takes seconds on a CPU adapter, a minute on a busy machine.
const timeout = 180_000;

let scene: ModeScene;
beforeAll(async () => {
  scene = await modeScene(navigator.gpu);
});
afterAll(() => scene.app.dispose());

test("each View Mode of the 3D path shows its debug image on the page's GPU", { timeout }, () =>
  viewModeProperties(scene),
);

test(
  "Wireframe and Lit Wireframe draw every opaque triangle's edges on the page's GPU",
  {
    timeout,
  },
  () => wireframeProperties(scene),
);

test("a 2D View shows Instances in color on black on the page's GPU", { timeout }, async () => {
  const { app, shot } = await spriteScene(navigator.gpu);
  const instances = await shot("instances");
  expect(pixel(instances, 0, 0)).toEqual([0, 0, 0, 255]);
  expect(gray(pixel(instances, 16, 16))).toBe(false);
  await app.dispose();
});
