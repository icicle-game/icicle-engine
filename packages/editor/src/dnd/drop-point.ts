import { type EditorCamera, rayOf, type Vec3 } from "../viewport/camera.ts";

/** Meters ahead a drop lands when its view ray never meets the ground. */
const AHEAD = 10;

/**
 * Where a drop at `(u, v)` of the picture (-1 to 1, +v up) lands on the ground plane y = 0 when
 * a pick hits nothing: along the view ray through it, or 10 m ahead when the ray runs level or up.
 */
export function groundPoint(camera: EditorCamera, u: number, v: number, aspect: number): Vec3 {
  const { origin, dir } = rayOf(camera, u, v, aspect);
  const t = dir[1] < -1e-6 ? -origin[1] / dir[1] : -1;
  if (t >= 0) return [origin[0] + dir[0] * t, 0, origin[2] + dir[2] * t];
  return [origin[0] + dir[0] * AHEAD, origin[1] + dir[1] * AHEAD, origin[2] + dir[2] * AHEAD];
}
