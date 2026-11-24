import { expect, test } from "vitest";
import {
  alongAxis,
  gizmoShapes,
  hitAxis,
  localAxes,
  parentDelta,
  translateGizmo,
} from "./gizmo.ts";

/** A perspective View 5 m up +Z looking down -Z over 400×300 pixels: 45° field of view. */
const perspectiveView = {
  view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1],
  projection: [
    1.8106601717798212, 0, 0, 0, 0, 2.414213562373095, 0, 0, 0, 0, 0.001001001001001001, -1, 0, 0,
    0.1001001001001001, 0,
  ],
  viewport: [0, 0, 400, 300],
};

/** An orthographic View 3 m up +X looking down -X over 400×300 pixels, 6 m tall. */
const orthographicView = {
  view: [0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, -3, 1],
  projection: [1 / 4, 0, 0, 0, 0, 1 / 3, 0, 0, 0, 0, 1 / 2000, 0, 0, 0, 0.5, 1],
  viewport: [0, 0, 400, 300],
};

/** Meters one pixel spans 5 m in front of the perspective View: 2 * 5 * tan(22.5°) / 300. */
const pixelAt5m = (10 * Math.tan(Math.PI / 8)) / 300;

const expectCloseAll = (actual: readonly (readonly number[])[], expected: number[][]) => {
  expect(actual).toHaveLength(expected.length);
  for (const [i, row] of expected.entries()) {
    for (const [k, v] of row.entries()) expect(actual[i]?.[k]).toBeCloseTo(v, 6);
  }
};

test("the handles are 80 pixels long on screen however far the Gizmo is", () => {
  const near = 80 * pixelAt5m;
  expectCloseAll(translateGizmo(perspectiveView, [0, 0, 0]).ends, [
    [near, 0, 0],
    [0, near, 0],
    [0, 0, near],
  ]);
  // Twice as far, twice as long.
  const far = 2 * near;
  expectCloseAll(translateGizmo(perspectiveView, [0, 0, -5]).ends, [
    [far, 0, -5],
    [0, far, -5],
    [0, 0, -5 + far],
  ]);
  const ortho = 80 * (6 / 300);
  expectCloseAll(translateGizmo(orthographicView, [1, 2, 3]).ends, [
    [1 + ortho, 2, 3],
    [1, 2 + ortho, 3],
    [1, 2, 3 + ortho],
  ]);
});

/** Off to the side, where no handle points at the perspective View's eye. */
const aside = [3, 3, 0];

test("the Gizmo draws each handle as a line from its origin, red x, green y, blue z, over the scene", () => {
  const gizmo = translateGizmo(perspectiveView, aside);
  const shapes = gizmoShapes(gizmo);
  expect(shapes.map((s) => s.kind === "polyline" && s.points)).toEqual(
    gizmo.ends.map((end) => [aside, end]),
  );
  expect(shapes.map((s) => s.depthTest)).toEqual([false, false, false]);
  const [x, y, z] = shapes.map(({ color: [r, g, b] }) => [r, g, b] as number[]);
  expect(x?.[0]).toBeGreaterThan(Math.max(x?.[1] ?? 1, x?.[2] ?? 1));
  expect(y?.[1]).toBeGreaterThan(Math.max(y?.[0] ?? 1, y?.[2] ?? 1));
  expect(z?.[2]).toBeGreaterThan(Math.max(z?.[0] ?? 1, z?.[1] ?? 1));
});

test("the Gizmo's handles are the axis colors the inspector's fields use, opaque", () => {
  const shapes = gizmoShapes(translateGizmo(perspectiveView, aside));
  expect(shapes.map((s) => s.color.map((c) => Math.round(c * 255)))).toEqual([
    [0xff, 0x5a, 0x5f, 255],
    [0x7e, 0xd3, 0x21, 255],
    [0x4c, 0x9c, 0xff, 255],
  ]);
});

test("a pixel within a few pixels of a handle hits that handle's axis; one away from all of them hits none", () => {
  // The origin is at (200, 150); x runs right to (280, 150), y up to (200, 70).
  const gizmo = translateGizmo(perspectiveView, [0, 0, 0]);
  expect(hitAxis(perspectiveView, gizmo, [240, 153])).toBe(0);
  expect(hitAxis(perspectiveView, gizmo, [198, 100])).toBe(1);
  expect(hitAxis(perspectiveView, gizmo, [260, 100])).toBe(-1);
  // Past the tip of the x handle.
  expect(hitAxis(perspectiveView, gizmo, [300, 150])).toBe(-1);
});

test("a handle pointing at the camera, under 8 pixels long on screen, is neither drawn nor grabbed", () => {
  // Looking down -X, the x handle (last here) is a dot at the origin, (200, 150).
  const gizmo = translateGizmo(
    orthographicView,
    [0, 0, 0],
    [
      [0, 1, 0],
      [0, 0, 1],
      [1, 0, 0],
    ],
  );
  expect(gizmoShapes(gizmo).map((s) => s.points[1])).toEqual(gizmo.ends.slice(0, 2));
  expect(hitAxis(orthographicView, gizmo, [200, 150])).toBe(1);
});

test("the point along an axis under a pixel is where the ray through that pixel passes nearest the axis", () => {
  const gizmo = translateGizmo(perspectiveView, [0, 0, 0]);
  expect(alongAxis(perspectiveView, gizmo, 0, [280, 150])).toBeCloseTo(80 * pixelAt5m, 6);
  expect(alongAxis(perspectiveView, gizmo, 1, [200, 110])).toBeCloseTo(40 * pixelAt5m, 6);
  // Looking down -X, +Z points left on screen.
  const side = translateGizmo(orthographicView, [0, 0, 0]);
  expect(alongAxis(orthographicView, side, 2, [170, 150])).toBeCloseTo(30 * (6 / 300), 6);
});

/** A GlobalTransform turned 90° about +Z and scaled by [2, 0.5, 1], at (7, 8, 9): row-major 3×4. */
const turnedAndStretched = [0, -0.5, 0, 7, 2, 0, 0, 8, 0, 0, 1, 9];

test("an Entity's local axes are its own x, y and z in world space, a meter long whatever its scale", () => {
  expectCloseAll(localAxes(turnedAndStretched), [
    [0, 1, 0],
    [-1, 0, 0],
    [0, 0, 1],
  ]);
});

test("a Gizmo on local axes has its handles along those axes, 80 pixels long", () => {
  const near = 80 * pixelAt5m;
  const gizmo = translateGizmo(perspectiveView, [0, 0, 0], localAxes(turnedAndStretched));
  expectCloseAll(gizmo.ends, [
    [0, near, 0],
    [-near, 0, 0],
    [0, 0, near],
  ]);
  // 40 pixels up the screen is 40 pixels along local x, which points along world y.
  expect(hitAxis(perspectiveView, gizmo, [198, 110])).toBe(0);
  expect(alongAxis(perspectiveView, gizmo, 0, [200, 110])).toBeCloseTo(40 * pixelAt5m, 6);
});

test("a move in world space is the parent-space change of translation that makes it", () => {
  // The parent's matrix maps [0, -2, 0] to [1, 0, 0] and [1.5, 0, 0] to [0, 3, 0].
  expectCloseAll([parentDelta(turnedAndStretched, [1, 0, 0])], [[0, -2, 0]]);
  expectCloseAll([parentDelta(turnedAndStretched, [0, 3, 0])], [[1.5, 0, 0]]);
  // A root's translation is in world space.
  expect(parentDelta(undefined, [1, 2, 3])).toEqual([1, 2, 3]);
});
