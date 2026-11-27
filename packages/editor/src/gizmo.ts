/**
 * The Gizmo's geometry for its three modes: its handles, what a pixel grabs, and the change a drag
 * of one makes.
 */

import type { Optional } from "@icicle-engine/core/protocol-client";
import type { ViewInfo } from "./editor-camera.ts";
import { type SnapSteps, snapped } from "./snap.ts";
import { color } from "./theme/tokens.ts";

type Vec3 = readonly number[];

/** What the Gizmo does: nothing (Select), move, rotate or scale. */
export type GizmoMode = "none" | "translate" | "rotate" | "scale";

/** Whether the Gizmo's handles run along the world's axes or the Selection's own. */
export type GizmoAxes = "world" | "local";

/** A line shape of `render.debug_draw`, in world space. */
export type DebugShape =
  | {
      readonly kind: "polyline";
      readonly points: Vec3[];
      readonly closed?: boolean;
      readonly color: number[];
      readonly depthTest: boolean;
    }
  | {
      readonly kind: "arc";
      readonly center: Vec3;
      readonly x: Vec3;
      readonly y: Vec3;
      readonly color: number[];
      readonly depthTest: boolean;
    };

/** What a pointer grabbed: an axis, a plane by its normal axis, a ring, the view ring, or the uniform-scale box. */
export type Handle =
  | { readonly kind: "axis"; readonly axis: number }
  | { readonly kind: "plane"; readonly normal: number }
  | { readonly kind: "ring"; readonly axis: number }
  | { readonly kind: "viewRing" }
  | { readonly kind: "uniform" };

/** A drag as a change: a world-space move in meters, a turn about a unit world axis, or factors per local axis. */
export type Change =
  | { readonly kind: "translate"; readonly delta: number[] }
  | { readonly kind: "rotate"; readonly axis: number[]; readonly radians: number }
  | { readonly kind: "scale"; readonly factors: number[] };

export interface Transform {
  readonly translation: number[];
  /** A quaternion, `[x, y, z, w]`. */
  readonly rotation: number[];
  readonly scale: number[];
}

/** A Gizmo at `origin` whose handles run along the unit world-space `axes` for x, y and z. */
export interface Gizmo {
  readonly mode: Exclude<GizmoMode, "none">;
  readonly origin: Vec3;
  readonly axes: readonly Vec3[];
  /** Meters a window pixel spans at the origin's depth. */
  readonly meters: number;
  /** Where each axis handle ends, `handlePixels` from the origin on screen. */
  readonly ends: readonly Vec3[];
  /** Whether each axis handle is long enough on screen to draw and grab: not one pointing at the camera. */
  readonly shown: readonly boolean[];
}

/** How long a handle looks on screen, and how near a pixel must be to grab it, in pixels. */
const handlePixels = 80;
const grabPixels = 6;
const shortestPixels = 8;
/** Half the width of the scale Gizmo's tip boxes and of its center box, in pixels. */
const tipBox = 5;
const centerBox = 7;
// Debug Draw writes colors to the target as they are, which on the canvas is as displayed: sRGB.
const [xColor, yColor, zColor, grayColor] = (["axis.x", "axis.y", "axis.z", "axis.w"] as const).map(
  (axis) => [...[1, 3, 5].map((i) => Number.parseInt(color[axis].slice(i, i + 2), 16) / 255), 1],
) as number[][];
const colors = [xColor, yColor, zColor] as number[][];

const dot = (a: Vec3, b: Vec3) => a.reduce((s, v, i) => s + v * (b[i] as number), 0);
const sub = (a: Vec3, b: Vec3) => a.map((v, i) => v - (b[i] as number));
const add = (a: Vec3, b: Vec3) => a.map((v, i) => v + (b[i] as number));
const scaled = (a: Vec3, s: number) => a.map((v) => v * s);
const normalized = (a: Vec3) => scaled(a, 1 / (Math.hypot(...a) || 1));
const unit = (axis: number) => [0, 1, 2].map((i) => Number(i === axis));
const worldAxes = [0, 1, 2].map(unit);
/** The other two axes of `axis`, in the order whose cross product is it. */
const others = (axis: number) => [(axis + 1) % 3, (axis + 2) % 3] as const;
const same = (a: Optional<Handle>, b: Optional<Handle>) => JSON.stringify(a) === JSON.stringify(b);

/** The column-major 4×4 `m` times `v`. */
const times = (m: readonly number[], v: Vec3) =>
  [0, 1, 2, 3].map((r) => v.reduce((s, x, c) => s + (m[4 * c + r] as number) * x, 0));

/** The window pixel a world point lands on, and its clip w. */
function project({ view, projection, viewport: [vx, vy, vw, vh] }: ViewInfo, p: Vec3) {
  const [x, y, , w] = times(projection, times(view, [...p, 1])) as number[];
  return {
    pixel: [
      (vx as number) + (((x as number) / (w as number) + 1) / 2) * (vw as number),
      (vy as number) + ((1 - (y as number) / (w as number)) / 2) * (vh as number),
    ],
    w: w as number,
  };
}
const pixelOf = (view: ViewInfo, p: Vec3) => project(view, p).pixel;

/** The camera's right, up and backward directions in world space, and where its eye is. */
function cameraOf({ view: v }: ViewInfo) {
  const row = (r: number) => [v[r], v[4 + r], v[8 + r]] as number[];
  const [right, up, back] = [row(0), row(1), row(2)];
  const t = [v[12], v[13], v[14]] as number[];
  const eye = scaled(
    add(add(scaled(right, t[0] ?? 0), scaled(up, t[1] ?? 0)), scaled(back, t[2] ?? 0)),
    -1,
  );
  return { right, up, back, eye };
}

/** The unit world-space direction from `p` to the camera: to its eye, or straight back for an orthographic View. */
function toCamera(view: ViewInfo, p: Vec3): number[] {
  const { back, eye } = cameraOf(view);
  return view.projection[15] === 0 ? normalized(sub(eye, p)) : back;
}

/** The world-space ray through a window pixel: where it starts and which way it goes. */
export function ray(
  { view: v, projection: p, viewport: [vx, vy, vw, vh] }: ViewInfo,
  [px, py]: Vec3,
): { start: number[]; direction: number[] } {
  const nx = (((px as number) - (vx as number)) / (vw as number)) * 2 - 1;
  const ny = 1 - (((py as number) - (vy as number)) / (vh as number)) * 2;
  const [sx, sy] = [nx / (p[0] as number), ny / (p[5] as number)];
  // In view space: from the eye for a perspective View, from the view plane for an orthographic one.
  const [start, direction] =
    p[15] === 0
      ? [
          [0, 0, 0],
          [sx, sy, -1],
        ]
      : [
          [sx, sy, 0],
          [0, 0, -1],
        ];
  // The view matrix is rigid, so its inverse is the transposed rotation after undoing translation.
  const t = [v[12], v[13], v[14]] as number[];
  const toWorld = (d: Vec3) =>
    [0, 1, 2].map((c) => dot([v[4 * c], v[4 * c + 1], v[4 * c + 2]] as number[], d));
  return { start: toWorld(sub(start, t)), direction: toWorld(direction) };
}

/** The unit world-space directions of the x, y and z axes of a row-major 3×4 GlobalTransform `matrix`. */
export function localAxes(matrix: readonly number[]): Vec3[] {
  return [0, 1, 2].map((c) => {
    const column = [matrix[c], matrix[4 + c], matrix[8 + c]] as number[];
    const length = Math.hypot(...column);
    // An axis scaled to nothing has no direction; the world's stands in for it.
    return length ? column.map((v) => v / length) : unit(c);
  });
}

/**
 * The change of an Entity's translation that moves it `delta` in world space, under a parent with
 * the row-major 3×4 GlobalTransform `parent`, or none for a root. A parent scaled to nothing gives none.
 */
export function parentDelta(parent: Optional<readonly number[]>, delta: Vec3): number[] {
  if (!parent) return [...delta];
  const [a = 0, b = 0, c = 0, , d = 0, e = 0, f = 0, , g = 0, h = 0, i = 0] = parent;
  const [x = 0, y = 0, z = 0] = delta;
  // Cramer's rule on the parent's 3×3 linear part.
  const det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
  const s = det === 0 ? 0 : 1 / det;
  return [
    s * (x * (e * i - f * h) - b * (y * i - f * z) + c * (y * h - e * z)),
    s * (a * (y * i - f * z) - x * (d * i - f * g) + c * (d * z - y * g)),
    s * (a * (e * z - y * h) - b * (d * z - y * g) + x * (d * h - e * g)),
  ];
}

/** A Gizmo in `mode` at `origin` whose axis handles along `axes` look `handlePixels` long in `view`. */
export function gizmoFor(
  mode: Exclude<GizmoMode, "none">,
  view: ViewInfo,
  origin: Vec3,
  axes: readonly Vec3[] = worldAxes,
): Gizmo {
  // Meters a pixel spans at the origin's depth: clip w is that depth, or 1 for an orthographic View.
  const meters =
    (2 * project(view, origin).w) / ((view.projection[5] as number) * (view.viewport[3] as number));
  const ends = axes.map((axis) => add(origin, scaled(axis, handlePixels * meters)));
  const at = pixelOf(view, origin);
  const shown = ends.map((end) => Math.hypot(...sub(pixelOf(view, end), at)) >= shortestPixels);
  return { mode, origin, axes, meters, ends, shown };
}

/**
 * The Gizmo in `mode` on an Entity with the row-major 3×4 GlobalTransform `matrix`: at `origin`,
 * its position unless given, along its own axes where `axes` says local, and always for scale.
 */
export function gizmoOn(
  mode: Exclude<GizmoMode, "none">,
  view: ViewInfo,
  matrix: readonly number[],
  axes: GizmoAxes,
  origin: Vec3 = positionOf(matrix),
): Gizmo {
  return gizmoFor(
    mode,
    view,
    origin,
    mode === "scale" || axes === "local" ? localAxes(matrix) : undefined,
  );
}

/** The world position a GlobalTransform matrix puts its Entity at. */
const positionOf = (matrix: readonly number[]) => [matrix[3], matrix[7], matrix[11]] as number[];

/** Where several selected Entities' Gizmo goes: the mean of their world positions. */
export function selectionPivot(matrices: readonly (readonly number[])[]): number[] {
  const sum = matrices.map(positionOf).reduce(add, [0, 0, 0]);
  return scaled(sum, 1 / (matrices.length || 1));
}

/** The corners of a translate Gizmo's square for the plane with the normal axis `normal`. */
function square({ origin, axes, meters }: Gizmo, normal: number): Vec3[] {
  const [a, b] = others(normal).map((i) => axes[i] as Vec3) as [Vec3, Vec3];
  const L = handlePixels * meters;
  return [
    [0.2, 0.2],
    [0.45, 0.2],
    [0.45, 0.45],
    [0.2, 0.45],
  ].map(([s = 0, t = 0]) => add(add(origin, scaled(a, s * L)), scaled(b, t * L)));
}

/** Whether the plane with the normal axis `normal` faces the camera enough to draw and grab. */
const planeShown = (view: ViewInfo, g: Gizmo, normal: number) =>
  Math.abs(dot(g.axes[normal] as Vec3, toCamera(view, g.origin))) >= 0.15;

/** A box facing the camera round `center`, `half` pixels at the Gizmo's origin from center to side. */
function box(view: ViewInfo, g: Gizmo, center: Vec3, half: number): Vec3[] {
  const { right, up } = cameraOf(view);
  const [r, u] = [scaled(right, half * g.meters), scaled(up, half * g.meters)];
  return [
    sub(sub(center, r), u),
    sub(add(center, r), u),
    add(add(center, r), u),
    add(sub(center, r), u),
  ];
}

/** A ring's arc: round axis `axis`, or for none the view ring facing the camera. */
function ring(view: ViewInfo, g: Gizmo, axis?: number) {
  const L = handlePixels * g.meters;
  if (axis === undefined) {
    const { right, up } = cameraOf(view);
    return { center: g.origin, x: scaled(right, 1.1 * L), y: scaled(up, 1.1 * L) };
  }
  const [a, b] = others(axis).map((i) => scaled(g.axes[i] as Vec3, L));
  return { center: g.origin, x: a as Vec3, y: b as Vec3 };
}

/** The Gizmo's handles to draw in `view`, `hot` lighter: the one under the pointer or dragged. */
export function gizmoShapes(g: Gizmo, view: ViewInfo, hot?: Handle): DebugShape[] {
  const tint = (c: number[], handle: Handle) =>
    same(handle, hot) ? c.map((v, i) => (i < 3 ? v + (1 - v) * 0.6 : v)) : c;
  const line = (points: Vec3[], c: number[], handle: Handle, closed = false): DebugShape => ({
    kind: "polyline",
    points,
    ...(closed && { closed }),
    color: tint(c, handle),
    depthTest: false,
  });
  const axisLines = () =>
    g.ends.flatMap((end, axis) =>
      g.shown[axis]
        ? [line([g.origin, end], colors[axis] as number[], { kind: "axis", axis })]
        : [],
    );
  if (g.mode === "translate") {
    return [
      ...axisLines(),
      ...[0, 1, 2].flatMap((normal) =>
        planeShown(view, g, normal)
          ? [line(square(g, normal), colors[normal] as number[], { kind: "plane", normal }, true)]
          : [],
      ),
    ];
  }
  if (g.mode === "rotate") {
    const arc = (c: number[], handle: Handle, axis?: number): DebugShape => ({
      kind: "arc",
      ...ring(view, g, axis),
      color: tint(c, handle),
      depthTest: false,
    });
    return [
      ...[0, 1, 2].map((axis) => arc(colors[axis] as number[], { kind: "ring", axis }, axis)),
      arc(grayColor as number[], { kind: "viewRing" }),
    ];
  }
  return [
    ...axisLines(),
    ...g.ends.flatMap((end, axis) =>
      g.shown[axis]
        ? [line(box(view, g, end, tipBox), colors[axis] as number[], { kind: "axis", axis }, true)]
        : [],
    ),
    line(box(view, g, g.origin, centerBox), grayColor as number[], { kind: "uniform" }, true),
  ];
}

/** How far `p` is from the segment from `a` to `b`, all window pixels. */
function segmentDistance(p: Vec3, a: Vec3, b: Vec3): number {
  const ab = sub(b, a);
  const ap = sub(p, a);
  const t = Math.max(0, Math.min(1, dot(ap, ab) / (dot(ab, ab) || 1)));
  return Math.hypot(...sub(ap, scaled(ab, t)));
}

/** Whether `p` is inside the convex polygon `corners`, all window pixels. */
function inside(p: Vec3, corners: Vec3[]): boolean {
  const sides = corners.map((a, i) => {
    const b = corners[(i + 1) % corners.length] as Vec3;
    return Math.sign(
      ((b[0] as number) - (a[0] as number)) * ((p[1] as number) - (a[1] as number)) -
        ((b[1] as number) - (a[1] as number)) * ((p[0] as number) - (a[0] as number)),
    );
  });
  return sides.every((s) => s >= 0) || sides.every((s) => s <= 0);
}

/** The handle nearest `pixel` within `grabPixels` of it, among `candidates` drawn as window-pixel polylines. */
function nearest(pixel: Vec3, candidates: [Handle, Vec3[]][]): Optional<Handle> {
  let hit: Optional<Handle>;
  let best = grabPixels;
  for (const [handle, points] of candidates) {
    for (let i = 1; i < points.length; i++) {
      const d = segmentDistance(pixel, points[i - 1] as Vec3, points[i] as Vec3);
      if (d <= best) [hit, best] = [handle, d];
    }
  }
  return hit;
}

/** The handle `pixel` grabs, if any. */
export function hitHandle(view: ViewInfo, g: Gizmo, pixel: Vec3): Optional<Handle> {
  const at = pixelOf(view, g.origin);
  const axisLines = g.ends.flatMap((end, axis): [Handle, Vec3[]][] =>
    g.shown[axis] ? [[{ kind: "axis", axis }, [at, pixelOf(view, end)]]] : [],
  );
  const within = (center: Vec3, half: number) =>
    sub(pixel, center).every((v) => Math.abs(v) <= half + 2);
  if (g.mode === "translate") {
    const onAxis = nearest(pixel, axisLines);
    if (onAxis) return onAxis;
    const normal = [0, 1, 2].find(
      (n) =>
        planeShown(view, g, n) &&
        inside(
          pixel,
          square(g, n).map((p) => pixelOf(view, p)),
        ),
    );
    return normal === undefined ? undefined : { kind: "plane", normal };
  }
  if (g.mode === "rotate") {
    const sampled = (axis?: number): Vec3[] => {
      const { center, x, y } = ring(view, g, axis);
      return Array.from({ length: 65 }, (_, i) => {
        const t = (2 * Math.PI * i) / 64;
        return pixelOf(view, add(add(center, scaled(x, Math.cos(t))), scaled(y, Math.sin(t))));
      });
    };
    return nearest(pixel, [
      ...[0, 1, 2].map((axis): [Handle, Vec3[]] => [{ kind: "ring", axis }, sampled(axis)]),
      [{ kind: "viewRing" }, sampled()],
    ]);
  }
  if (within(at, centerBox)) return { kind: "uniform" };
  const tip = g.ends.findIndex((end, axis) => g.shown[axis] && within(pixelOf(view, end), tipBox));
  return tip >= 0 ? { kind: "axis", axis: tip } : nearest(pixel, axisLines);
}

/** How far along `axis` from the origin the ray through `pixel` passes nearest it, in meters. */
export function alongAxis(
  view: ViewInfo,
  { origin, axes }: Pick<Gizmo, "origin" | "axes">,
  axis: number,
  pixel: Vec3,
): number {
  const { start, direction: d } = ray(view, pixel);
  const a = axes[axis] as Vec3;
  const w = sub(origin, start);
  const [ad, dd] = [dot(a, d), dot(d, d)];
  // Nearest points of two lines; parallel ones (looking straight down the axis) give 0.
  const denominator = dd - ad * ad;
  return denominator < 1e-12 ? 0 : (ad * dot(d, w) - dd * dot(a, w)) / denominator;
}

/** Where the ray through `pixel` meets the plane through `origin` with the unit normal `n`, if it does. */
function onPlane(view: ViewInfo, origin: Vec3, n: Vec3, pixel: Vec3): Optional<number[]> {
  const { start, direction } = ray(view, pixel);
  const along = dot(direction, n);
  if (Math.abs(along) < 1e-12) return undefined;
  return add(start, scaled(direction, dot(sub(origin, start), n) / along));
}

/** The screen angle of `pixel` round `center`, counterclockwise, with y down the window. */
const angle = (pixel: Vec3, center: Vec3) =>
  Math.atan2(
    (center[1] as number) - (pixel[1] as number),
    (pixel[0] as number) - (center[0] as number),
  );

/**
 * The drag of `handle` from the window pixel `from` to `to` as a change, in whole `snap` steps from
 * where it began where given: along an axis, along each axis of a plane, of a turn, or of a factor.
 */
export function dragChange(
  view: ViewInfo,
  g: Gizmo,
  handle: Handle,
  from: Vec3,
  to: Vec3,
  snap?: SnapSteps,
): Change {
  const L = handlePixels * g.meters;
  const meters = (m: number) => (snap ? snapped(m, snap.translate) : m);
  const factor = (f: number) => Math.max(0.01, snap ? 1 + snapped(f - 1, snap.scale) : f);
  if (handle.kind === "uniform") {
    const f =
      1 +
      ((to[0] as number) - (from[0] as number) - ((to[1] as number) - (from[1] as number))) /
        handlePixels;
    return { kind: "scale", factors: [0, 1, 2].map(() => factor(f)) };
  }
  if (handle.kind === "ring" || handle.kind === "viewRing") {
    const c = pixelOf(view, g.origin);
    // shortcut: from where the drag began, so past half a turn it wraps the other way; sum each move's turn if that matters.
    let theta = angle(to, c) - angle(from, c);
    theta = Math.atan2(Math.sin(theta), Math.cos(theta));
    if (snap) theta = (snapped((theta * 180) / Math.PI, snap.rotate) * Math.PI) / 180;
    const camera = toCamera(view, g.origin);
    if (handle.kind === "viewRing") return { kind: "rotate", axis: camera, radians: theta };
    const axis = [...(g.axes[handle.axis] as Vec3)];
    // Turning the way the pointer does, whichever side of the ring the camera is on.
    return { kind: "rotate", axis, radians: theta * (dot(axis, camera) < 0 ? -1 : 1) };
  }
  if (handle.kind === "plane") {
    const n = g.axes[handle.normal] as Vec3;
    const [a, b] = [onPlane(view, g.origin, n, from), onPlane(view, g.origin, n, to)];
    const delta = a && b ? sub(b, a) : [0, 0, 0];
    if (!snap) return { kind: "translate", delta };
    // Whole steps along each of the plane's two axes.
    const [u, v] = others(handle.normal).map((i) => g.axes[i] as Vec3) as [Vec3, Vec3];
    return {
      kind: "translate",
      delta: add(scaled(u, meters(dot(delta, u))), scaled(v, meters(dot(delta, v)))),
    };
  }
  const along = alongAxis(view, g, handle.axis, to) - alongAxis(view, g, handle.axis, from);
  if (g.mode === "scale") {
    const factors = [1, 1, 1];
    factors[handle.axis] = factor(1 + along / L);
    return { kind: "scale", factors };
  }
  return { kind: "translate", delta: scaled(g.axes[handle.axis] as Vec3, meters(along)) };
}

/** The quaternion product `a ⊗ b`, `[x, y, z, w]`: `b`'s rotation, then `a`'s. */
function multiply([ax = 0, ay = 0, az = 0, aw = 1]: Vec3, [bx = 0, by = 0, bz = 0, bw = 1]: Vec3) {
  return [
    aw * bx + ax * bw + ay * bz - az * by,
    aw * by - ax * bz + ay * bw + az * bx,
    aw * bz + ax * by - ay * bx + az * bw,
    aw * bw - ax * bx - ay * by - az * bz,
  ];
}

/**
 * The Transform field a Change gives an Entity that started as `start`, under a parent with the
 * row-major 3×4 GlobalTransform `parent`, or none for a root. With `fromPivot`, its world offset
 * from the pivot of a turn, the turn also moves it round that pivot.
 */
export function applyChange(
  start: Transform,
  parent: Optional<readonly number[]>,
  change: Change,
  fromPivot?: Vec3,
): Partial<Transform> {
  if (change.kind === "translate") {
    return { translation: add(start.translation, parentDelta(parent, change.delta)) };
  }
  if (change.kind === "scale") {
    return { scale: start.scale.map((v, i) => v * (change.factors[i] as number)) };
  }
  // A parent's non-uniform scale bends the axis only roughly into its space; near enough for a turn.
  const axis = parentDelta(parent, change.axis);
  if (!Math.hypot(...axis)) return { rotation: [...start.rotation] };
  const half = change.radians / 2;
  const turn = [...scaled(normalized(axis), Math.sin(half)), Math.cos(half)];
  const rotation = multiply(turn, start.rotation);
  if (!fromPivot) return { rotation };
  // Rodrigues' rotation of the offset from the pivot about the world axis.
  const k = normalized(change.axis);
  const [cos, sin] = [Math.cos(change.radians), Math.sin(change.radians)];
  const [x = 0, y = 0, z = 0] = k;
  const [vx = 0, vy = 0, vz = 0] = fromPivot;
  const cross = [y * vz - z * vy, z * vx - x * vz, x * vy - y * vx];
  const turned = add(
    add(scaled(fromPivot, cos), scaled(cross, sin)),
    scaled(k, dot(k, fromPivot) * (1 - cos)),
  );
  const moved = parentDelta(parent, sub(turned, fromPivot));
  return { translation: add(start.translation, moved), rotation };
}
