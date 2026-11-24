import { expect, test } from "vitest";
import { dropPoint } from "./drop-point.ts";
import { gridPlane } from "./editor-camera.ts";

const projection = [
  1.8106601717798212, 0, 0, 0, 0, 2.414213562373095, 0, 0, 0, 0, 0.001001001001001001, -1, 0, 0,
  0.1001001001001001, 0,
];
/** A perspective View 5 m up +Y looking straight down over 400×300 pixels: 45° field of view. */
const downView = {
  view: [1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, -5, 1],
  projection,
  viewport: [0, 0, 400, 300],
};
/** The same View 5 m up +Z looking down -Z, level with the ground. */
const levelView = { ...downView, view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1] };
/** An orthographic View 3 m up +X looking down -X, 6 m tall. */
const sideView = {
  view: [0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, -3, 1],
  projection: [1 / 4, 0, 0, 0, 0, 1 / 3, 0, 0, 0, 0, 1 / 2000, 0, 0, 0, 0.5, 1],
  viewport: [0, 0, 400, 300],
};

const expectClose = (actual: readonly number[], expected: number[]) => {
  for (const [i, v] of expected.entries()) expect(actual[i]).toBeCloseTo(v, 5);
};

test("a surface hit is where the Asset lands", () => {
  expect(dropPoint(downView, [200, 150], [1, 2, 3], "xz", 10)).toEqual([1, 2, 3]);
});

test("with no hit, looking down at the xz plane, it lands where the pixel's ray meets the plane", () => {
  expectClose(dropPoint(downView, [200, 150], undefined, "xz", 10), [0, 0, 0]);
  // A quarter of the width right of center: 5 m × tan(22.5°) × 4/3 × 1/2 along x.
  expectClose(dropPoint(downView, [300, 150], undefined, "xz", 10), [1.380712, 0, 0]);
  expectClose(dropPoint(sideView, [200, 75], undefined, "yz", 10), [0, 1.5, 0]);
});

test("a ray along the plane lands at the pivot's distance along it", () => {
  expectClose(dropPoint(levelView, [200, 150], undefined, "xz", 7), [0, 0, -2]);
});

test("a ray meeting the plane behind the eye lands at the pivot's distance", () => {
  // 5 m under the ground, looking further down.
  const underView = { ...downView, view: [1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 5, 1] };
  expectClose(dropPoint(underView, [200, 150], undefined, "xz", 4), [0, -9, 0]);
});

test("the plane is the ground grid's: it follows the camera preset, and a 2D View always uses xy", () => {
  expect(gridPlane("perspective", "icicle.forwardPlus")).toBe("xz");
  expect(gridPlane("top", "icicle.forwardPlus")).toBe("xz");
  expect(gridPlane("front", "icicle.forwardPlus")).toBe("xy");
  expect(gridPlane("right", "icicle.forwardPlus")).toBe("yz");
  expect(gridPlane("perspective", "icicle.2d")).toBe("xy");
  expect(gridPlane("right", "icicle.2d")).toBe("xy");
  expectClose(
    dropPoint(levelView, [200, 150], undefined, gridPlane("top", "icicle.2d"), 7),
    [0, 0, 0],
  );
});
