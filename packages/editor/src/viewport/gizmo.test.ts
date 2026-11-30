import { expect, test } from "vitest";
import type { EditorCamera } from "./camera.ts";
import {
  type Affine,
  applyChange,
  dragChange,
  hitGizmo,
  type Lens,
  placeGizmo,
  startDrag,
  type Target,
} from "./gizmo.ts";

const close = (actual: readonly number[], expected: readonly number[], digits = 4) => {
  expect(actual).toHaveLength(expected.length);
  for (const [i, v] of expected.entries()) {
    expect(actual[i], `[${i}] of ${actual}`).toBeCloseTo(v, digits);
  }
};

/** 10 m in front of the origin looking down -Z, 45° tall, on a 1000 x 1000 pixel picture. */
const front: EditorCamera = {
  position: [0, 0, 10],
  yaw: 0,
  pitch: 0,
  distance: 10,
  projection: "perspective",
  fovY: Math.PI / 4,
  near: 0.1,
  far: 100,
  speed: 4,
};
const lens: Lens = { camera: front, width: 1000, height: 1000 };
/** Meters one pixel spans 10 m away: 2 · 10 · tan(22.5°) / 1000. */
const METERS_PER_PIXEL = 0.0082843;

const identity: Affine = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
const rootAt = (x: number, y: number, z: number): Target => ({
  parent: identity,
  local: { translation: [x, y, z], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
});
/** A quarter turn about +Y, which takes +X to -Z. */
const quarterY = [0, Math.SQRT1_2, 0, Math.SQRT1_2] as const;
/** The row-major matrix of `quarterY`. */
const quarterYMatrix: Affine = [0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0, 0];

test("the Move Gizmo's X arrow is under the pointer to the right of its center, and its center square at the center", () => {
  const gizmo = placeGizmo("move", "world", "active", [rootAt(0, 0, 0)]);
  expect(gizmo).toBeDefined();
  if (!gizmo) return;
  expect(hitGizmo(gizmo, lens, 560, 500, 1)).toBe("x");
  expect(hitGizmo(gizmo, lens, 500, 440, 1)).toBe("y");
  expect(hitGizmo(gizmo, lens, 501, 499, 1)).toBe("center");
  // Between the X and Y arrows, a little way out: the XY plane square.
  expect(hitGizmo(gizmo, lens, 527, 473, 1)).toBe("xy");
  expect(hitGizmo(gizmo, lens, 300, 300, 1)).toBeUndefined();
});

test("dragging the X arrow 100 pixels right moves the entity along X by what 100 pixels span at its depth", () => {
  const target = rootAt(0, 0, 0);
  const gizmo = placeGizmo("move", "world", "active", [target]);
  if (!gizmo) throw new Error("No Gizmo");
  const drag = startDrag(gizmo, "x", lens, 560, 500);
  if (!drag) throw new Error("No drag");
  // Vertical motion off the axis changes nothing.
  const change = dragChange(drag, lens, 660, 530, {});
  close(applyChange(change, target).translation, [100 * METERS_PER_PIXEL, 0, 0], 3);
});

test("Move snapping rounds the distance moved along the axis to the step", () => {
  const target = rootAt(0.3, 0, 0);
  const gizmo = placeGizmo("move", "world", "active", [target]);
  if (!gizmo) throw new Error("No Gizmo");
  const drag = startDrag(gizmo, "x", lens, 560, 500);
  if (!drag) throw new Error("No drag");
  // 100 pixels is 0.83 m, which snaps to 1 m: the entity keeps its 0.3 m offset from the grid.
  const change = dragChange(drag, lens, 660, 500, { move: 0.5 });
  close(applyChange(change, target).translation, [1.3, 0, 0]);
});

test("a world move of a child under a rotated parent writes the local translation that lands it there", () => {
  const child: Target = {
    parent: quarterYMatrix,
    local: { translation: [1, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
  };
  // The child sits at world (0, 0, -1); moving it 0.5 m along world X puts it at (0.5, 0, -1),
  // which is local (1, 0, 0.5) under the quarter turn.
  const moved = applyChange({ kind: "move", delta: [0.5, 0, 0], pivot: [0, 0, -1] }, child);
  close(moved.translation, [1, 0, 0.5]);
});

test("in Local space the Move Gizmo's axes are the active entity's world axes, its parent's turn included", () => {
  const child: Target = {
    parent: quarterYMatrix,
    local: { translation: [0, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
  };
  const gizmo = placeGizmo("move", "local", "active", [child]);
  if (!gizmo) throw new Error("No Gizmo");
  // The child's +X is world -Z, straight at the camera: its X arrow is too short to grab, and its
  // Z arrow (world +X) is to the right.
  expect(hitGizmo(gizmo, lens, 560, 500, 1)).toBe("z");
});

test("rotating about Y a quarter turn turns a child of a rotated parent in world space and moves it about the pivot", () => {
  const child: Target = {
    parent: quarterYMatrix,
    local: { translation: [1, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
  };
  // About the world origin, a further quarter turn about +Y takes the child from world (0, 0, -1) to
  // (-1, 0, 0): local (0, 0, -1) under the parent. Its local rotation turns a quarter about +Y.
  const turned = applyChange(
    { kind: "rotate", axis: [0, 1, 0], angle: Math.PI / 2, pivot: [0, 0, 0] },
    child,
  );
  close(turned.translation, [0, 0, -1]);
  close(turned.rotation, [...quarterY]);
});

test("dragging a Rotate ring sweeps the angle the pointer turns about the center, snapped to the angle step", () => {
  const target = rootAt(0, 0, 0);
  const gizmo = placeGizmo("rotate", "world", "active", [target]);
  if (!gizmo) throw new Error("No Gizmo");
  // The Z ring faces the camera: a circle about the center.
  const r = 96;
  expect(hitGizmo(gizmo, lens, 500 + r, 500, 1)).toBe("z");
  const drag = startDrag(gizmo, "z", lens, 500 + r, 500);
  if (!drag) throw new Error("No drag");
  // From the right of the center to above it (screen up is world +Y): a quarter turn counterclockwise about +Z.
  const change = dragChange(drag, lens, 500 + r * 0.3, 500 - r, { angle: 15 });
  expect(change).toMatchObject({ kind: "rotate", axis: [0, 0, 1] });
  // atan2(1, 0.3) is 73.3°, which snaps to 75°.
  expect(change.kind === "rotate" && (change.angle * 180) / Math.PI).toBeCloseTo(75, 5);
});

test("a Rotate ring seen edge-on still turns, by the angle the pointer sweeps about the center on screen", () => {
  const gizmo = placeGizmo("rotate", "world", "active", [rootAt(0, 0, 0)]);
  if (!gizmo) throw new Error("No Gizmo");
  // The camera looks along the Y ring's plane: the ring is a horizontal line through the center.
  expect(hitGizmo(gizmo, lens, 550, 500, 1)).toBe("y");
  const drag = startDrag(gizmo, "y", lens, 550, 500);
  if (!drag) throw new Error("No drag");
  // From the right of the center to above it: a quarter turn on screen.
  const change = dragChange(drag, lens, 500, 450, {});
  expect(change).toMatchObject({ kind: "rotate", axis: [0, 1, 0] });
  expect(change.kind === "rotate" && Math.abs((change.angle * 180) / Math.PI)).toBeCloseTo(90, 5);
});

test("the Rotate Gizmo's outer ring faces the camera and turns about the view axis", () => {
  const gizmo = placeGizmo("rotate", "world", "active", [rootAt(0, 0, 0)]);
  if (!gizmo) throw new Error("No Gizmo");
  // Outside the axis rings, a fifth larger than them.
  const r = 96 * 1.2;
  expect(hitGizmo(gizmo, lens, 500, 500 + r, 1)).toBe("view");
  const drag = startDrag(gizmo, "view", lens, 500, 500 + r);
  if (!drag) throw new Error("No drag");
  // From below the center to its right: a quarter turn counterclockwise about the axis toward the camera.
  const change = dragChange(drag, lens, 500 + r, 500, {});
  if (change.kind !== "rotate") throw new Error("Not a turn");
  close(change.axis, [0, 0, 1]);
  expect((change.angle * 180) / Math.PI).toBeCloseTo(90, 3);
});

test("the Scale Gizmo lies along the entity's own axes and its X cube scales local X, whatever the space", () => {
  /** Straight down onto the XZ plane: screen up is world -Z. */
  const top: Lens = { ...lens, camera: { ...front, position: [0, 10, 0], pitch: -Math.PI / 2 } };
  const turned: Target = {
    parent: identity,
    local: { translation: [0, 0, 0], rotation: [...quarterY], scale: [1, 1, 1] },
  };
  const gizmo = placeGizmo("scale", "world", "active", [turned]);
  if (!gizmo) throw new Error("No Gizmo");
  // Local +X is world -Z: its cube is above the center.
  const cube = 500 - 0.92 * 96;
  expect(hitGizmo(gizmo, top, 500, cube, 1)).toBe("x");
  const drag = startDrag(gizmo, "x", top, 500, cube);
  if (!drag) throw new Error("No drag");
  const scaled = applyChange(dragChange(drag, top, 500, 500 - 2 * 0.92 * 96, {}), turned);
  close(scaled.scale, [2, 1, 1], 3);
  close(scaled.translation, [0, 0, 0]);
});

test("a selection moves together and Center puts the Gizmo at the mean of the entities' positions", () => {
  const a = rootAt(-1, 0, 0);
  const b = rootAt(3, 0, 0);
  expect(placeGizmo("move", "world", "center", [a, b])?.origin).toEqual([1, 0, 0]);
  expect(placeGizmo("move", "world", "active", [a, b])?.origin).toEqual([3, 0, 0]);
  const change = { kind: "move", delta: [0, 1, 0], pivot: [1, 0, 0] } as const;
  close(applyChange(change, a).translation, [-1, 1, 0]);
  close(applyChange(change, b).translation, [3, 1, 0]);
});
