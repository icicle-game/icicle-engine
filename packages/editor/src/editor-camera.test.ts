import { expect, test } from "vitest";
import {
  cameraFromView,
  defaultCamera,
  type EditorCamera,
  focus,
  gridPlane,
  orbit,
  pan,
  presetCamera,
  presets,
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

test("zooming scales a perspective camera's distance to the pivot, an orthographic camera's height alone", () => {
  expectClose(viewOverride(zoom(start, 0.5)).transform.translation, [0, 0, 0]);
  const ortho = viewOverride(zoom(cameraFromView(orthographicView), 2));
  expectClose(ortho.transform.translation, [3, 0, 0]);
  expect(ortho.projection.height).toBeCloseTo(12, 6);
});

test("an orthographic preset looks along its axis at the pivot from 500 m, seeing as much as the perspective camera did", () => {
  // The start camera's pivot is (0, 0, -5); 10 m away, its 45° field of view spans 20 * tan(22.5°).
  const projection = {
    kind: "orthographic",
    height: 20 * Math.tan(Math.PI / 8),
    near: 0.1,
    far: 1000,
  };
  // Top: down -Y, with -Z up the screen.
  expectClose(viewOverride(presetCamera(start, "top")), {
    transform: { translation: [0, 500, -5], rotation: [-Math.SQRT1_2, 0, 0, Math.SQRT1_2] },
    projection,
  });
  // Front: from +Z down -Z.
  expectClose(viewOverride(presetCamera(start, "front")), {
    transform: { translation: [0, 0, 495], rotation: [0, 0, 0, 1] },
    projection,
  });
  // Right: from +X down -X.
  expectClose(viewOverride(presetCamera(start, "right")), {
    transform: { translation: [500, 0, -5], rotation: [0, Math.SQRT1_2, 0, Math.SQRT1_2] },
    projection,
  });
});

test("one orthographic preset to another keeps the pivot and how much it sees", () => {
  const top = zoom(pan(presetCamera(start, "top"), 30, 0, 300), 2);
  const front = presetCamera(top, "front");
  expectClose(front.pivot, top.pivot);
  expect(front.projection.height).toBeCloseTo(top.projection.height as number, 6);
  expectClose(presetCamera(top, "top"), top);
});

test("the perspective preset goes back to the perspective camera left, or else looks at the same pivot the default way", () => {
  const top = presetCamera(start, "top");
  expectClose(presetCamera(top, "perspective", start), start);
  expectClose(presetCamera(start, "perspective"), start);
  const moved = pan(top, 30, 0, 300);
  expectClose(presetCamera(moved, "perspective"), { ...defaultCamera, pivot: moved.pivot });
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

test("the ground grid lies across the preset's view: xz in perspective and from the top, xy from the front, yz from the right, and xy on a 2D Render Path whatever the preset", () => {
  const planes = (path: string) => presets.map((preset) => gridPlane(preset, path));
  expect(planes("icicle.forwardPlus")).toEqual(["xz", "xz", "xy", "yz"]);
  expect(planes("icicle.2d")).toEqual(["xy", "xy", "xy", "xy"]);
});
