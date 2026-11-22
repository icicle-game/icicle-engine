/** The translate Gizmo's geometry: its handles, what a pixel hits, and where a drag along one leads. */

import type { ViewInfo } from "./editor-camera.ts";

type Vec3 = readonly number[];

/** A line of `render.debug_draw`, in world space. */
export interface Polyline {
  readonly kind: "polyline";
  readonly points: Vec3[];
  readonly color: number[];
  readonly depthTest: boolean;
}

/** The handles from `origin` along world x, y and z, to their tips in `ends`. */
export interface Gizmo {
  readonly origin: Vec3;
  readonly ends: readonly Vec3[];
}

/** How long a handle looks on screen, and how near a pixel must be to grab it, in pixels. */
const handlePixels = 80;
const grabPixels = 6;
const colors = [
  [1, 0.2, 0.2, 1],
  [0.3, 0.9, 0.2, 1],
  [0.2, 0.4, 1, 1],
];

const dot = (a: Vec3, b: Vec3) => a.reduce((s, v, i) => s + v * (b[i] as number), 0);
const sub = (a: Vec3, b: Vec3) => a.map((v, i) => v - (b[i] as number));
const unit = (axis: number) => [0, 1, 2].map((i) => Number(i === axis));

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

/** A translate Gizmo at `origin` whose handles look `handlePixels` long in `view`. */
export function translateGizmo(view: ViewInfo, origin: Vec3): Gizmo {
  // Meters a pixel spans at the origin's depth: clip w is that depth, or 1 for an orthographic View.
  const meters =
    (2 * project(view, origin).w) / ((view.projection[5] as number) * (view.viewport[3] as number));
  return {
    origin,
    ends: [0, 1, 2].map((axis) =>
      origin.map((v, i) => v + Number(i === axis) * handlePixels * meters),
    ),
  };
}

export function gizmoShapes({ origin, ends }: Gizmo): Polyline[] {
  return ends.map((end, axis) => ({
    kind: "polyline",
    points: [origin, end],
    color: colors[axis] as number[],
    depthTest: false,
  }));
}

/** The axis whose handle is nearest `pixel` within `grabPixels`, or -1 for none. */
export function hitAxis(view: ViewInfo, { origin, ends }: Gizmo, pixel: Vec3): number {
  const a = project(view, origin).pixel;
  let hit = -1;
  let nearest = grabPixels;
  ends.forEach((end, axis) => {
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
export function alongAxis(view: ViewInfo, { origin }: Gizmo, axis: number, pixel: Vec3): number {
  const { start, direction: d } = ray(view, pixel);
  const a = unit(axis);
  const w = sub(origin, start);
  const [ad, dd] = [dot(a, d), dot(d, d)];
  // Nearest points of two lines; parallel ones (looking straight down the axis) give 0.
  const denominator = dd - ad * ad;
  return denominator < 1e-12 ? 0 : (ad * dot(d, w) - dd * dot(a, w)) / denominator;
}
