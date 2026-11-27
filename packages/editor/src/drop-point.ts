import type { Optional } from "@icicle-engine/core/protocol-client";
import type { gridPlane, ViewInfo } from "./editor-camera.ts";
import { ray } from "./gizmo.ts";

type Vec3 = readonly number[];
/** The plane through the origin a drop with no surface hit lands on: the ground grid's. */
export type DropPlane = ReturnType<typeof gridPlane>;

const normals: Readonly<Record<DropPlane, Vec3>> = { xz: [0, 1, 0], xy: [0, 0, 1], yz: [1, 0, 0] };
const dot = (a: Vec3, b: Vec3) => a.reduce((s, v, i) => s + v * (b[i] as number), 0);

/** Where a dropped Asset lands: the surface hit, else where the ray meets the plane, else `distance` along the ray. */
export function dropPoint(
  view: ViewInfo,
  pixel: readonly number[],
  hit: Optional<Vec3>,
  plane: DropPlane,
  distance: number,
): number[] {
  if (hit) return [...hit];
  const { start, direction } = ray(view, pixel);
  const d = direction.map((v) => v / (Math.hypot(...direction) || 1));
  const n = normals[plane];
  const along = dot(d, n);
  // The ground grid fades out at the same grazing angle.
  const t = Math.abs(along) >= 0.05 ? -dot(start, n) / along : -1;
  const at = t > 0 ? t : distance;
  return start.map((s, i) => s + (d[i] as number) * at);
}
