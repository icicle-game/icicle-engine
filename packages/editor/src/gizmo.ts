/** The translate Gizmo's geometry: its handles, what a pixel hits, and where a drag along one leads. */

import type { ViewInfo } from "./editor-camera.ts";
import { color } from "./theme/tokens.ts";

type Vec3 = readonly number[];

/** A line of `render.debug_draw`, in world space. */
export interface Polyline {
  readonly kind: "polyline";
  readonly points: Vec3[];
  readonly color: number[];
  readonly depthTest: boolean;
}

/** The handles from `origin` along the unit world-space `axes` for x, y and z, to their tips in `ends`. */
export interface Gizmo {
  readonly origin: Vec3;
  readonly axes: readonly Vec3[];
  readonly ends: readonly Vec3[];
  /** Whether each handle is long enough on screen to draw and grab: not one pointing at the camera. */
  readonly shown: readonly boolean[];
}

/** How long a handle looks on screen, and how near a pixel must be to grab it, in pixels. */
const handlePixels = 80;
const grabPixels = 6;
const shortestPixels = 8;
// Debug Draw writes colors to the target as they are, which on the canvas is as displayed: sRGB.
const colors = (["axis.x", "axis.y", "axis.z"] as const).map((axis) => [
  ...[1, 3, 5].map((i) => Number.parseInt(color[axis].slice(i, i + 2), 16) / 255),
  1,
]);

const dot = (a: Vec3, b: Vec3) => a.reduce((s, v, i) => s + v * (b[i] as number), 0);
const sub = (a: Vec3, b: Vec3) => a.map((v, i) => v - (b[i] as number));
const unit = (axis: number) => [0, 1, 2].map((i) => Number(i === axis));
const worldAxes = [0, 1, 2].map(unit);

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

/** The world-space ray through a window pixel: where it starts and which way it goes. */
function ray({ view: v, projection: p, viewport: [vx, vy, vw, vh] }: ViewInfo, [px, py]: Vec3) {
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
export function parentDelta(parent: readonly number[] | undefined, delta: Vec3): number[] {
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

/** A translate Gizmo at `origin` whose handles along `axes` look `handlePixels` long in `view`. */
export function translateGizmo(
  view: ViewInfo,
  origin: Vec3,
  axes: readonly Vec3[] = worldAxes,
): Gizmo {
  // Meters a pixel spans at the origin's depth: clip w is that depth, or 1 for an orthographic View.
  const meters =
    (2 * project(view, origin).w) / ((view.projection[5] as number) * (view.viewport[3] as number));
  const ends = axes.map((axis) =>
    origin.map((v, i) => v + (axis[i] as number) * handlePixels * meters),
  );
  const at = project(view, origin).pixel;
  const shown = ends.map(
    (end) => Math.hypot(...sub(project(view, end).pixel, at)) >= shortestPixels,
  );
  return { origin, axes, ends, shown };
}

export function gizmoShapes({ origin, ends, shown }: Gizmo): Polyline[] {
  return ends
    .map(
      (end, axis): Polyline => ({
        kind: "polyline",
        points: [origin, end],
        color: colors[axis] as number[],
        depthTest: false,
      }),
    )
    .filter((_, axis) => shown[axis]);
}

/** The axis whose handle is nearest `pixel` within `grabPixels`, or -1 for none. */
export function hitAxis(view: ViewInfo, { origin, ends, shown }: Gizmo, pixel: Vec3): number {
  const a = project(view, origin).pixel;
  let hit = -1;
  let nearest = grabPixels;
  ends.forEach((end, axis) => {
    if (!shown[axis]) return;
    const ab = sub(project(view, end).pixel, a);
    const ap = sub(pixel, a);
    const t = Math.max(0, Math.min(1, dot(ap, ab) / (dot(ab, ab) || 1)));
    const d = Math.hypot(
      ...sub(
        ap,
        ab.map((v) => v * t),
      ),
    );
    if (d <= nearest) [hit, nearest] = [axis, d];
  });
  return hit;
}

/** How far along `axis` from the origin the ray through `pixel` passes nearest it, in meters. */
export function alongAxis(
  view: ViewInfo,
  { origin, axes }: Gizmo,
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
