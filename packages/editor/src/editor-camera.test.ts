import { expect, test } from "vitest";
import {
  cameraFromView,
  type EditorCamera,
  focus,
  orbit,
  pan,
  viewOverride,
  zoom,
} from "./editor-camera.ts";

/** Each number of `actual` within 1e-6 of the one in the same place of `expected`. */
function expectClose(actual: unknown, expected: unknown): void {
  if (typeof expected === "number") {
    expect(actual).toBeCloseTo(expected, 6);
  } else if (Array.isArray(expected)) {
    expect(actual).toHaveLength(expected.length);
    for (const [i, e] of expected.entries()) expectClose((actual as unknown[])[i], e);
  } else if (typeof expected === "object" && expected !== null) {
    expect(Object.keys(actual as object).sort()).toEqual(Object.keys(expected).sort());
    for (const [k, e] of Object.entries(expected)) expectClose((actual as never)[k], e);
  } else {
    expect(actual).toBe(expected);
  }
}

/** A perspective View 5 m up +Z looking down -Z: 45° field of view, near 0.1, far 100. */
const perspectiveView = {
  view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1],
  projection: [
    1.8106601717798212, 0, 0, 0, 0, 2.414213562373095, 0, 0, 0, 0, 0.001001001001001001, -1, 0, 0,
    0.1001001001001001, 0,
  ],
  viewport: [0, 0, 400, 300],
};

/** An orthographic View 3 m up +X looking down -X: 6 m tall, near -1000, far 1000. */
const orthographicView = {
  view: [0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, -3, 1],
  projection: [1 / 4, 0, 0, 0, 0, 1 / 3, 0, 0, 0, 0, 1 / 2000, 0, 0, 0, 0.5, 1],
  viewport: [0, 0, 400, 300],
};

test("the editor camera starts where the View it overrides looks from, with that View's projection", () => {
  expectClose(viewOverride(cameraFromView(perspectiveView)), {
    transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
    projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
  });
  expectClose(viewOverride(cameraFromView(orthographicView)), {
    transform: { translation: [3, 0, 0], rotation: [0, Math.SQRT1_2, 0, Math.SQRT1_2] },
    projection: { kind: "orthographic", height: 6, near: -1000, far: 1000 },
  });
});

const start: EditorCamera = cameraFromView(perspectiveView);

test("orbiting swings the camera around its pivot, 10 m ahead, still looking at it", () => {
  // A quarter turn to the left about +Y: from (0, 0, 5) looking down -Z to (10, 0, -5) looking down -X.
  expectClose(viewOverride(orbit(start, Math.PI / 2, 0)).transform, {
    translation: [10, 0, -5],
    rotation: [0, Math.SQRT1_2, 0, Math.SQRT1_2],
  });
  // An eighth of a turn up: from above, looking down at the pivot.
  const s = Math.sin(Math.PI / 8);
  expectClose(viewOverride(orbit(start, 0, -Math.PI / 4)).transform, {
    translation: [0, 10 * Math.SQRT1_2, -5 + 10 * Math.SQRT1_2],
    rotation: [-s, 0, 0, Math.cos(Math.PI / 8)],
  });
});

test("orbiting stops short of looking straight up or down", () => {
  const { translation } = viewOverride(orbit(start, 0, -Math.PI)).transform;
  expect(translation[1]).toBeGreaterThan(9.99);
  expect(translation[1]).toBeLessThan(10);
});

test("panning moves the scene with the pointer: a pixel is a pixel's worth of meters at the pivot", () => {
  // At 10 m with a 45° field of view over 300 px, a pixel is 2 * 10 * tan(22.5°) / 300 m.
  const metersPerPixel = (20 * Math.tan(Math.PI / 8)) / 300;
  expectClose(viewOverride(pan(start, 30, -60, 300)).transform.translation, [
    -30 * metersPerPixel,
    -60 * metersPerPixel,
    5,
  ]);
  // Orthographic: the View's 6 m over 300 px.
  expectClose(
    viewOverride(pan(cameraFromView(orthographicView), 30, 0, 300)).transform.translation,
    [3, 0, 30 * (6 / 300)],
  );
});

test("zooming scales the distance to the pivot, and an orthographic camera's height with it", () => {
  expectClose(viewOverride(zoom(start, 0.5)).transform.translation, [0, 0, 0]);
  const ortho = viewOverride(zoom(cameraFromView(orthographicView), 2));
  expectClose(ortho.transform.translation, [13, 0, 0]);
  expect(ortho.projection.height).toBeCloseTo(12, 6);
});

test("focusing on a box looks at its center from where the whole box fits the view", () => {
  const box = { min: [1, 1, 1], max: [3, 3, 3] };
  // The box's bounding sphere, radius √3, just fits a 45° field of view.
  const distance = Math.sqrt(3) / Math.sin(Math.PI / 8);
  expectClose(viewOverride(focus(start, box)).transform.translation, [2, 2, 2 + distance]);
  const ortho = viewOverride(focus(cameraFromView(orthographicView), box));
  expectClose(ortho.transform.translation, [12, 2, 2]);
  expect(ortho.projection.height).toBeCloseTo(2 * Math.sqrt(3), 6);
});
