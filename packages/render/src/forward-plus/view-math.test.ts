import { expect, test } from "vitest";
import { projectionMatrix } from "../extract/camera.ts";
import { fitCascade, fromAffine, frustumPlanes, invert, multiply, project } from "./view-math.ts";

// A camera at z = 5 looking down -Z, 90 degree field of view, near 1, far 100.
const projection = projectionMatrix(
  {
    kind: "perspective",
    fovY: Math.PI / 2,
    near: 1,
    far: 100,
    scaling: "pixelsPerUnit",
    pixelsPerUnit: 100,
    height: 10,
    matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
  },
  100,
  100,
);
const worldFromView = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 5];
const clipFromWorld = multiply(projection, invert(fromAffine(worldFromView)));

const outside = (planes: number[], [x, y, z]: number[], radius: number) =>
  [0, 1, 2, 3, 4, 5].some((p) => {
    const [a, b, c, d] = planes.slice(4 * p, 4 * p + 4) as [number, number, number, number];
    return a * (x as number) + b * (y as number) + c * (z as number) + d < -radius;
  });

test("frustum planes keep spheres in view and reject those behind, beside or past the far plane", () => {
  const planes = frustumPlanes(clipFromWorld);

  expect(outside(planes, [0, 0, 0], 0.5)).toBe(false);
  expect(outside(planes, [0, 0, 8], 0.5)).toBe(true);
  expect(outside(planes, [20, 0, 0], 0.5)).toBe(true);
  // 1.5 m beside the edge at 5 m away, but 2 m wide: it reaches into view.
  expect(outside(planes, [6.5, 0, 0], 2)).toBe(false);
  expect(outside(planes, [0, 0, -200], 0.5)).toBe(true);
});

test("a cascade covers the frustum up to its distance, with depth growing toward the light", () => {
  const cascade = fitCascade(clipFromWorld, [0, 1, 0], { distance: 10, casters: 20, size: 100 });
  const { clipFromWorld: light } = cascade;

  const [x, y, ground] = project(light, [0, 0, -4]);
  const [, , above] = project(light, [0, 0.5, -4]);
  const [, , caster] = project(light, [0, 20, -4]);

  expect(Math.abs(x)).toBeLessThan(1);
  expect(Math.abs(y)).toBeLessThan(1);
  expect(ground).toBeGreaterThan(0);
  expect(above).toBeCloseTo(ground + 0.5 * cascade.depthPerMeter, 6);
  expect(caster).toBeLessThanOrEqual(1);
  // The far corners 10 m along the frustum's edge rays fit inside.
  expect(Math.max(...project(light, [-5.77, -5.77, -0.77]).slice(0, 2).map(Math.abs))).toBeLessThan(
    1,
  );
  expect(cascade.texel).toBeGreaterThan(0.05);
});
