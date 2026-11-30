import { expect, test } from "vitest";
import {
  cameraFromPose,
  cameraFromView,
  dolly,
  dollyToward,
  type EditorCamera,
  fly,
  forwardOf,
  frame,
  look,
  orbit,
  pan,
  pivotOf,
  presetView,
  viewOverride,
} from "./camera.ts";

const close = (actual: readonly number[], expected: readonly number[]) => {
  for (const [i, v] of expected.entries()) {
    expect(actual[i], `[${i}] of ${actual}`).toBeCloseTo(v, 5);
  }
};

const front: EditorCamera = {
  position: [0, 0, 10],
  yaw: 0,
  pitch: 0,
  distance: 10,
  projection: "perspective",
  fovY: Math.PI / 3,
  near: 0.1,
  far: 100,
  speed: 4,
};

test("a camera with no yaw or pitch looks down -Z with the identity rotation", () => {
  const { transform, projection } = viewOverride(front);
  expect(transform.translation).toEqual([0, 0, 10]);
  close(transform.rotation, [0, 0, 0, 1]);
  expect(projection).toEqual({ kind: "perspective", fovY: Math.PI / 3, near: 0.1, far: 100 });
  close(forwardOf(front), [0, 0, -1]);
});

test("a quarter turn of yaw looks down -X and turns the rotation about +Y", () => {
  const turned = look(front, Math.PI / 2, 0);
  close(forwardOf(turned), [-1, 0, 0]);
  close(viewOverride(turned).transform.rotation, [0, Math.SQRT1_2, 0, Math.SQRT1_2]);
  expect(turned.position).toEqual(front.position);
});

test("the camera of a View is read back from render.view_info's view and projection matrices", () => {
  // A camera at (0, 2, 5) looking down -Z: the view matrix only translates, column-major.
  const view = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -2, -5, 1];
  const [n, f] = [0.1, 100];
  const y = 1 / Math.tan(Math.PI / 6);
  const projection = [
    y / 1.5,
    0,
    0,
    0,
    0,
    y,
    0,
    0,
    0,
    0,
    n / (f - n),
    -1,
    0,
    0,
    (n * f) / (f - n),
    0,
  ];
  const camera = cameraFromView(view, projection);
  close(camera.position, [0, 2, 5]);
  expect(camera.yaw).toBeCloseTo(0);
  expect(camera.pitch).toBeCloseTo(0);
  expect(camera.fovY).toBeCloseTo(Math.PI / 3);
  expect(camera.near).toBeCloseTo(0.1);
  expect(camera.far).toBeCloseTo(100);
  expect(camera.projection).toBe("perspective");
});

test("a pose's rotation turns into the yaw and pitch that look the same way", () => {
  const s = Math.sin(-Math.PI / 8);
  const c = Math.cos(-Math.PI / 8);
  // Pitched down by 45 degrees about +X.
  const camera = cameraFromPose(front, [1, 2, 3], [s, 0, 0, c]);
  expect(camera.position).toEqual([1, 2, 3]);
  expect(camera.pitch).toBeCloseTo(-Math.PI / 4);
  expect(camera.yaw).toBeCloseTo(0);
});

test("orbiting turns the camera about its pivot at the same distance", () => {
  const orbited = orbit(front, Math.PI / 2, 0);
  close(orbited.position, [10, 0, 0]);
  close(pivotOf(orbited), [0, 0, 0]);
  close(forwardOf(orbited), [-1, 0, 0]);
});

test("orbiting about another pivot keeps the camera's distance to that pivot", () => {
  const orbited = orbit(front, Math.PI, 0, [0, 0, 5]);
  close(orbited.position, [0, 0, 0]);
  expect(orbited.distance).toBeCloseTo(5);
});

test("panning moves the camera and its pivot along its right and up axes", () => {
  const panned = pan(front, 2, 3);
  close(panned.position, [2, 3, 10]);
  close(pivotOf(panned), [2, 3, 0]);
});

test("a dolly moves toward the pivot, and never past it", () => {
  const nearer = dolly(front, 4);
  close(nearer.position, [0, 0, 6]);
  expect(nearer.distance).toBeCloseTo(6);
  expect(dolly(front, 20).distance).toBeCloseTo(0.01);
});

test("flying moves along the view for W and S, its right for A and D, and world up for Q and E", () => {
  const turned = look(front, Math.PI / 2, -Math.PI / 4);
  const moved = fly(turned, [0, 1, 2]);
  const f = forwardOf(turned);
  close(moved.position, [f[0] * 2, 1 + f[1] * 2, 10 + f[2] * 2]);
  close(fly(front, [3, 0, 0]).position, [3, 0, 10]);
});

test("framing a box puts its center ahead at the distance its bounding sphere fills the view", () => {
  const framed = frame(front, { min: [1, 1, 1], max: [3, 3, 3] });
  const distance = Math.sqrt(3) / Math.sin(Math.PI / 6);
  close(pivotOf(framed), [2, 2, 2]);
  close(framed.position, [2, 2, 2 + distance]);
  expect(framed.distance).toBeCloseTo(distance);
});

test("a preset view looks along its axis orthographically about the same pivot", () => {
  const top = presetView(front, "top");
  close(forwardOf(top), [0, -1, 0]);
  close(pivotOf(top), [0, 0, 0]);
  expect(top.projection).toBe("orthographic");
  close(forwardOf(presetView(front, "right")), [-1, 0, 0]);
  close(forwardOf(presetView(front, "back")), [0, 0, 1]);
  close(forwardOf(presetView(front, "bottom")), [0, 1, 0]);
});

test("an orthographic camera shows the height a perspective one shows at its pivot", () => {
  const ortho = { ...front, projection: "orthographic" as const };
  expect(viewOverride(ortho).projection).toEqual({
    kind: "orthographic",
    height: 2 * 10 * Math.tan(Math.PI / 6),
    near: 0.1,
    far: 100,
  });
});

test("a dolly toward a point of the picture moves along the view ray through it, keeping that point under it", () => {
  const wide = { ...front, position: [0, 0, 0] as const, fovY: Math.PI / 2 };
  // At the picture's right edge of a 90° square view, the ray runs 45° right of ahead.
  const toward = dollyToward(wide, 1, 0, 1, Math.SQRT2);
  close(toward.position, [1, 0, -1]);
  expect(toward.distance).toBeCloseTo(9);
  expect([toward.yaw, toward.pitch]).toEqual([0, 0]);
  // Through the middle, it is the plain dolly.
  close(dollyToward(wide, 0, 0, 1, 2).position, dolly(wide, 2).position);

  // Orthographic, it zooms and slides across so the point at the right edge, x = 10, stays there.
  const ortho = { ...wide, projection: "orthographic" as const };
  const zoomed = dollyToward(ortho, 1, 0, 1, 5);
  expect(zoomed.distance).toBeCloseTo(5);
  close(zoomed.position, [5, 0, -5]);
});
