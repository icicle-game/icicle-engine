import { expect, test } from "vitest";
import type { EditorCamera } from "../viewport/camera.ts";
import { groundPoint } from "./drop-point.ts";

const camera: EditorCamera = {
  position: [0, 10, 10],
  // Looking down 45 degrees toward -Z.
  yaw: 0,
  pitch: -Math.PI / 4,
  distance: 10,
  projection: "perspective",
  fovY: Math.PI / 2,
  near: 0.1,
  far: 1000,
  speed: 5,
};
const close = (p: readonly number[]) => p.map((v) => Math.round(v * 1000) / 1000 + 0);

test("a drop with nothing under it lands where the view ray through it meets the ground", () => {
  expect(close(groundPoint(camera, 0, 0, 1))).toEqual([0, 0, 0]);
  // The left edge of a square picture is 45 degrees left of the center ray.
  expect(
    close(groundPoint({ ...camera, pitch: -Math.PI / 2, position: [0, 4, 0] }, -1, 0, 1)),
  ).toEqual([-4, 0, 0]);
});

test("an orthographic drop moves the ray's origin, not its direction", () => {
  const top = {
    ...camera,
    projection: "orthographic" as const,
    pitch: -Math.PI / 2,
    position: [0, 4, 0] as const,
  };
  // The view shows 2 * 10 * tan(45°) = 20 m top to bottom; the top edge is 10 m away.
  expect(close(groundPoint(top, 0, 1, 1))).toEqual([0, 0, -10]);
});

test("a ray that never meets the ground lands 10 m ahead", () => {
  const level = { ...camera, pitch: 0, position: [0, 2, 0] as const };
  expect(close(groundPoint(level, 0, 0, 1))).toEqual([0, 2, -10]);
});
