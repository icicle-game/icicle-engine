import { expect, test } from "vitest";
import {
  alongAxis,
  applyChange,
  type Change,
  dragChange,
  gizmoFor,
  gizmoOn,
  gizmoShapes,
  hitHandle,
  localAxes,
  parentDelta,
  selectionPivot,
} from "./gizmo.ts";

const translateGizmo = (
  view: typeof perspectiveView,
  origin: number[],
  axes?: readonly (readonly number[])[],
) => gizmoFor("translate", view, origin, axes);
/** The axis whose handle `pixel` grabs, or -1 for none or another kind of handle. */
const hitAxis = (
  view: typeof perspectiveView,
  gizmo: ReturnType<typeof gizmoFor>,
  pixel: number[],
) => {
  const h = hitHandle(view, gizmo, pixel);
  return h?.kind === "axis" ? h.axis : -1;
};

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

/** The shapes that are lines of two points: the axis handles. */
const axisLines = (shapes: ReturnType<typeof gizmoShapes>) =>
  shapes.flatMap((s) => (s.kind === "polyline" && s.points.length === 2 ? [s] : []));

test("the Gizmo draws each handle as a line from its origin, red x, green y, blue z, over the scene", () => {
  const gizmo = translateGizmo(perspectiveView, aside);
  const shapes = axisLines(gizmoShapes(gizmo, perspectiveView));
  expect(shapes.map((s) => s.points)).toEqual(gizmo.ends.map((end) => [aside, end]));
  expect(shapes.map((s) => s.depthTest)).toEqual([false, false, false]);
  const [x, y, z] = shapes.map(({ color: [r, g, b] }) => [r, g, b] as number[]);
  expect(x?.[0]).toBeGreaterThan(Math.max(x?.[1] ?? 1, x?.[2] ?? 1));
  expect(y?.[1]).toBeGreaterThan(Math.max(y?.[0] ?? 1, y?.[2] ?? 1));
  expect(z?.[2]).toBeGreaterThan(Math.max(z?.[0] ?? 1, z?.[1] ?? 1));
});

test("the Gizmo's handles are the axis colors the inspector's fields use, opaque", () => {
  const shapes = axisLines(gizmoShapes(translateGizmo(perspectiveView, aside), perspectiveView));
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
  expect(axisLines(gizmoShapes(gizmo, orthographicView)).map((s) => s.points[1])).toEqual(
    gizmo.ends.slice(0, 2),
  );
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

/** Views 5 m from the origin over 400×300 pixels, like the perspective View, from above and below. */
const topView = {
  ...perspectiveView,
  // Above on +Y looking down: +X right on screen, -Z up, +Y toward the eye.
  view: [1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, -5, 1],
};
const bottomView = {
  ...perspectiveView,
  // Below on -Y looking up: +X right on screen, +Z up, -Y toward the eye.
  view: [1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, -5, 1],
};
/** The window pixel `degrees` counterclockwise round the views' center (200, 150), `radius` out. */
const round = (degrees: number, radius = 80) => [
  200 + radius * Math.cos((degrees * Math.PI) / 180),
  150 - radius * Math.sin((degrees * Math.PI) / 180),
];
const close = (v: unknown): unknown =>
  typeof v === "number" ? expect.closeTo(v, 6) : Array.isArray(v) ? v.map(close) : v;
const expectChange = (actual: unknown, expected: Record<string, unknown>) =>
  expect(actual).toEqual(
    Object.fromEntries(Object.entries(expected).map(([k, v]) => [k, close(v)])),
  );
const colorsOf = (shapes: ReturnType<typeof gizmoShapes>) =>
  shapes.map((s) => s.color.map((c) => Math.round(c * 255)));

test("the rotate Gizmo draws a ring round each axis, in its color, and a gray one 1.1 times as wide facing the camera", () => {
  const shapes = gizmoShapes(gizmoFor("rotate", topView, [0, 0, 0]), topView);
  const L = 80 * pixelAt5m;
  const arcs = shapes.flatMap((s) => (s.kind === "arc" ? [s] : []));
  expect(arcs).toHaveLength(shapes.length);
  const [x, y, z, view] = arcs;
  // Each ring spans the other two axes.
  expectCloseAll(
    [x?.x, x?.y, y?.x, y?.y, z?.x, z?.y].map((v) => v ?? []),
    [
      [0, L, 0],
      [0, 0, L],
      [0, 0, L],
      [L, 0, 0],
      [L, 0, 0],
      [0, L, 0],
    ],
  );
  // Facing the camera: along its right and up.
  expectCloseAll(
    [view?.x ?? [], view?.y ?? []],
    [
      [1.1 * L, 0, 0],
      [0, 0, -1.1 * L],
    ],
  );
  expect(arcs.every((a) => a.center.every((v) => v === 0))).toBe(true);
  expect(colorsOf(shapes)).toEqual([
    [0xff, 0x5a, 0x5f, 255],
    [0x7e, 0xd3, 0x21, 255],
    [0x4c, 0x9c, 0xff, 255],
    [0xb3, 0xb3, 0xb3, 255],
  ]);
  expect(shapes.every((s) => s.depthTest === false)).toBe(true);
});

test("a pixel within a few pixels of a ring grabs it, the view ring outside the others", () => {
  const g = gizmoFor("rotate", topView, [0, 0, 0]);
  // From above, the y ring is a circle 80 pixels round the center and the view ring one of 88.
  expect(hitHandle(topView, g, round(45, 81))).toEqual({ kind: "ring", axis: 1 });
  expect(hitHandle(topView, g, round(45, 90))).toEqual({ kind: "viewRing" });
  // The x ring is edge on: a line up and down the screen through the center.
  expect(hitHandle(topView, g, [202, 120])).toEqual({ kind: "ring", axis: 0 });
  expect(hitHandle(topView, g, round(45, 40))).toBeUndefined();
  expect(hitHandle(topView, g, round(45, 100))).toBeUndefined();
});

test("dragging a ring a quarter turn counterclockwise on screen turns a quarter turn about its axis where that axis faces the camera, the other way where it faces away", () => {
  const ring = { kind: "ring", axis: 1 } as const;
  const above = gizmoFor("rotate", topView, [0, 0, 0]);
  expectChange(dragChange(topView, above, ring, round(45), round(135)), {
    kind: "rotate",
    axis: [0, 1, 0],
    radians: Math.PI / 2,
  });
  const below = gizmoFor("rotate", bottomView, [0, 0, 0]);
  expectChange(dragChange(bottomView, below, ring, round(45), round(135)), {
    kind: "rotate",
    axis: [0, 1, 0],
    radians: -Math.PI / 2,
  });
  // The view ring turns about the way to the camera.
  expectChange(dragChange(topView, above, { kind: "viewRing" }, round(-10, 88), round(80, 88)), {
    kind: "rotate",
    axis: [0, 1, 0],
    radians: Math.PI / 2,
  });
});

const still = { translation: [1, 2, 3], rotation: [0, 0, 0, 1], scale: [1, 1, 1] };
const s = Math.SQRT1_2;

test("a turn about a world axis comes after the rotation a root had", () => {
  // A quarter turn about z, then one about world x: the Entity's x, which pointed along y, points along z.
  expectChange(
    applyChange({ ...still, rotation: [0, 0, s, s] }, undefined, {
      kind: "rotate",
      axis: [1, 0, 0],
      radians: Math.PI / 2,
    }),
    { rotation: [0.5, -0.5, 0.5, 0.5] },
  );
});

test("under a parent turned a quarter turn about y, a turn about world x is one about the parent's z", () => {
  const parent = [0, 0, 1, 4, 0, 1, 0, 5, -1, 0, 0, 6];
  expectChange(
    applyChange(still, parent, { kind: "rotate", axis: [1, 0, 0], radians: Math.PI / 2 }),
    { rotation: [0, 0, s, s] },
  );
});

/** The closed polylines among the shapes: squares and boxes. */
const closedShapes = (shapes: ReturnType<typeof gizmoShapes>) =>
  shapes.flatMap((s) => (s.kind === "polyline" && s.closed ? [s] : []));

test("the scale Gizmo draws each axis with a box at its tip, and a gray box at its center", () => {
  const g = gizmoFor("scale", perspectiveView, [0, 0, 0]);
  const shapes = gizmoShapes(g, perspectiveView);
  // Looking down -Z, the z axis points at the camera and shows nothing.
  expect(axisLines(shapes).map((l) => l.points)).toEqual(
    g.ends.slice(0, 2).map((end) => [[0, 0, 0], end]),
  );
  const boxes = closedShapes(shapes);
  expect(boxes).toHaveLength(3);
  // The x box: 10 pixels wide round the x tip at (280, 150).
  expectCloseAll(boxes[0]?.points ?? [], [
    [75 * pixelAt5m, -5 * pixelAt5m, 0],
    [85 * pixelAt5m, -5 * pixelAt5m, 0],
    [85 * pixelAt5m, 5 * pixelAt5m, 0],
    [75 * pixelAt5m, 5 * pixelAt5m, 0],
  ]);
  // The center box: 14 pixels wide, gray.
  const center = boxes[2]?.points.map((p) => p[0] ?? 0) ?? [];
  expect(Math.max(...center)).toBeCloseTo(7 * pixelAt5m, 6);
  expect(colorsOf(boxes)).toEqual([
    [0xff, 0x5a, 0x5f, 255],
    [0x7e, 0xd3, 0x21, 255],
    [0xb3, 0xb3, 0xb3, 255],
  ]);
});

test("a pixel grabs the scale Gizmo's center box first, then an axis's tip box, then its line", () => {
  const g = gizmoFor("scale", perspectiveView, [0, 0, 0]);
  expect(hitHandle(perspectiveView, g, [203, 146])).toEqual({ kind: "uniform" });
  // Beside the x tip: off its line by more than 6 pixels, but within its box and 2 pixels more.
  expect(hitHandle(perspectiveView, g, [286, 157])).toEqual({ kind: "axis", axis: 0 });
  expect(hitHandle(perspectiveView, g, [240, 154])).toEqual({ kind: "axis", axis: 0 });
  expect(hitHandle(perspectiveView, g, [240, 160])).toBeUndefined();
});

test("dragging a scale axis one handle length doubles that axis; the center box scales all three, up and right to grow; never below 0.01", () => {
  const g = gizmoFor("scale", perspectiveView, [0, 0, 0]);
  const axis = { kind: "axis", axis: 0 } as const;
  expectChange(dragChange(perspectiveView, g, axis, [280, 150], [360, 150]), {
    kind: "scale",
    factors: [2, 1, 1],
  });
  expectChange(dragChange(perspectiveView, g, { kind: "uniform" }, [200, 150], [240, 110]), {
    kind: "scale",
    factors: [2, 2, 2],
  });
  expectChange(dragChange(perspectiveView, g, { kind: "uniform" }, [200, 150], [0, 150]), {
    kind: "scale",
    factors: [0.01, 0.01, 0.01],
  });
  expectChange(
    applyChange({ ...still, scale: [2, 3, 4] }, undefined, {
      kind: "scale",
      factors: [2, 1, 0.5],
    }),
    { scale: [4, 3, 2] },
  );
});

/** A GlobalTransform turned 90° about +Z at (7, 8, 9): row-major 3×4. */
const turned = [0, -1, 0, 7, 1, 0, 0, 8, 0, 0, 1, 9];
const turnedAxes = [
  [0, 1, 0],
  [-1, 0, 0],
  [0, 0, 1],
];

test("the scale Gizmo runs along the Entity's own axes whether the Gizmo axes are world or local; the others follow the setting", () => {
  for (const axes of ["world", "local"] as const) {
    expectCloseAll(gizmoOn("scale", perspectiveView, turned, axes).axes, turnedAxes);
  }
  expectCloseAll(gizmoOn("rotate", perspectiveView, turned, "local").axes, turnedAxes);
  expect(gizmoOn("translate", perspectiveView, turned, "world").axes).toEqual([
    [1, 0, 0],
    [0, 1, 0],
    [0, 0, 1],
  ]);
  expect(gizmoOn("rotate", perspectiveView, turned, "local").origin).toEqual([7, 8, 9]);
});

test("the translate Gizmo draws a square for each plane between two axes, in the color of the third, but not one edge on to the camera", () => {
  const g = gizmoFor("translate", perspectiveView, [0, 0, 0]);
  const squares = closedShapes(gizmoShapes(g, perspectiveView));
  // Looking down -Z, only the xy plane faces the camera.
  expect(squares).toHaveLength(1);
  const L = 80 * pixelAt5m;
  expectCloseAll(squares[0]?.points ?? [], [
    [0.2 * L, 0.2 * L, 0],
    [0.45 * L, 0.2 * L, 0],
    [0.45 * L, 0.45 * L, 0],
    [0.2 * L, 0.45 * L, 0],
  ]);
  expect(colorsOf(squares)).toEqual([[0x4c, 0x9c, 0xff, 255]]);
  // Inside the xy square, 16 to 36 pixels right of and above the center; the xz one is never grabbed.
  expect(hitHandle(perspectiveView, g, [226, 124])).toEqual({ kind: "plane", normal: 2 });
  expect(hitHandle(perspectiveView, g, [226, 176])).toBeUndefined();
});

test("dragging a plane square moves along the plane as far as the pointer went on it; an axis, along the axis", () => {
  const g = gizmoFor("translate", topView, [0, 0, 0]);
  // From above, the xz square is 16 to 36 pixels right of the center and as far below it.
  expect(hitHandle(topView, g, [226, 176])).toEqual({ kind: "plane", normal: 1 });
  expectChange(dragChange(topView, g, { kind: "plane", normal: 1 }, [226, 176], [246, 136]), {
    kind: "translate",
    delta: [20 * pixelAt5m, 0, -40 * pixelAt5m],
  });
  const front = gizmoFor("translate", perspectiveView, [0, 0, 0]);
  const x = { kind: "axis", axis: 0 } as const;
  expectChange(dragChange(perspectiveView, front, x, [280, 150], [320, 150]), {
    kind: "translate",
    delta: [40 * pixelAt5m, 0, 0],
  });
  expectChange(applyChange(still, undefined, { kind: "translate", delta: [1, 0, -1] }), {
    translation: [2, 2, 2],
  });
});

test("the handle under the pointer is drawn lighter: its color mixed 60% with white", () => {
  const g = gizmoFor("translate", perspectiveView, aside);
  const colors = (hot?: Parameters<typeof gizmoShapes>[2]) =>
    colorsOf(axisLines(gizmoShapes(g, perspectiveView, hot)));
  expect(colors({ kind: "axis", axis: 0 })).toEqual([
    [255, 189, 191, 255],
    [0x7e, 0xd3, 0x21, 255],
    [0x4c, 0x9c, 0xff, 255],
  ]);
  expect(colors({ kind: "plane", normal: 0 })).toEqual(colors());
});

test("a snapped drag goes whole steps from where it began: 2.6 m to 3, 22° to 15°, a factor of 1.37 to 1.4, each plane axis alone", () => {
  const steps = { translate: 1, rotate: 15, scale: 0.1 };
  const front = gizmoFor("translate", perspectiveView, [0, 0, 0]);
  const x = { kind: "axis", axis: 0 } as const;
  const along = (meters: number) => [200 + meters / pixelAt5m, 150];
  expectChange(dragChange(perspectiveView, front, x, [200, 150], along(2.6), steps), {
    kind: "translate",
    delta: [3, 0, 0],
  });
  // From above, +X is right on screen and -Z up.
  const g = gizmoFor("translate", topView, [0, 0, 0]);
  const plane = { kind: "plane", normal: 1 } as const;
  const to = [200 + 1.4 / pixelAt5m, 150 - 0.6 / pixelAt5m];
  expectChange(dragChange(topView, g, plane, [200, 150], to, steps), {
    kind: "translate",
    delta: [1, 0, -1],
  });

  const above = gizmoFor("rotate", topView, [0, 0, 0]);
  expectChange(dragChange(topView, above, { kind: "ring", axis: 1 }, round(45), round(67), steps), {
    kind: "rotate",
    axis: [0, 1, 0],
    radians: Math.PI / 12,
  });

  const scale = gizmoFor("scale", perspectiveView, [0, 0, 0]);
  const grown = [280 + 0.37 * 80, 150];
  expectChange(dragChange(perspectiveView, scale, x, [280, 150], grown, steps), {
    kind: "scale",
    factors: [1.4, 1, 1],
  });
  const uniform = { kind: "uniform" } as const;
  expectChange(dragChange(perspectiveView, scale, uniform, [280, 150], grown, steps), {
    kind: "scale",
    factors: [1.4, 1.4, 1.4],
  });
});

test("several Entities share one Gizmo at the mean of their world positions, along the Active Entity's own axes", () => {
  const at = (x: number, y: number, z: number) => [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z];
  const pivot = selectionPivot([at(1, 0, 0), at(3, 4, 0), turned]);
  expect(pivot).toEqual([11 / 3, 4, 3]);
  const g = gizmoOn("rotate", perspectiveView, turned, "local", pivot);
  expect(g.origin).toEqual(pivot);
  expectCloseAll(g.axes, turnedAxes);
});

test("turned about a pivot, an Entity turns and moves round it; under a parent the move is in the parent's space", () => {
  const quarter = { kind: "rotate", axis: [0, 0, 1], radians: Math.PI / 2 } satisfies Change;
  // 2 m along x from the pivot goes to 2 m along y.
  expectChange(applyChange({ ...still, translation: [3, 0, 0] }, undefined, quarter, [2, 0, 0]), {
    translation: [1, 2, 0],
    rotation: [0, 0, s, s],
  });
  // 2 m along y goes to 2 m along -x, a move of (-2, -2, 0): (-1, -2, 0) under a parent twice as wide.
  const parent = [2, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
  expectChange(applyChange(still, parent, quarter, [0, 2, 0]), {
    translation: [0, 0, 3],
    rotation: [0, 0, s, s],
  });
});
