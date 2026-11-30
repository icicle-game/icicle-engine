import type { Optional } from "@icicle-engine/core";

export type Vec3 = readonly [number, number, number];

/**
 * The Editor's camera of one Viewport cell: where it is, where it looks and how it projects. View
 * space looks down -Z with +Y up; yaw turns about world +Y, pitch tilts up.
 */
export interface EditorCamera {
  readonly position: Vec3;
  /** Radians; 0 looks down -Z. */
  readonly yaw: number;
  /** Radians; positive looks up. */
  readonly pitch: number;
  /** Meters to the pivot it orbits, straight ahead. */
  readonly distance: number;
  readonly projection: "perspective" | "orthographic";
  /** Radians; an orthographic camera shows the height this angle spans at the pivot. */
  readonly fovY: number;
  readonly near: number;
  readonly far: number;
  /** Meters a second it flies. */
  readonly speed: number;
}

/** A world-space box, as `render.bounds` gives it. */
export interface Box {
  readonly min: readonly number[];
  readonly max: readonly number[];
}

export type PresetView = "top" | "bottom" | "front" | "back" | "right" | "left";

/** Yaw and pitch of each preset: Front looks down -Z, Right down -X, Top straight down. */
const PRESETS: Readonly<Record<PresetView, readonly [number, number]>> = {
  front: [0, 0],
  back: [Math.PI, 0],
  right: [Math.PI / 2, 0],
  left: [-Math.PI / 2, 0],
  top: [0, -Math.PI / 2],
  bottom: [0, Math.PI / 2],
};

const PITCH_LIMIT = Math.PI / 2 - 1e-3;
const MIN_DISTANCE = 0.01;

const add = (a: Vec3, b: Vec3, k = 1): Vec3 => [a[0] + b[0] * k, a[1] + b[1] * k, a[2] + b[2] * k];
const length = (v: Vec3) => Math.hypot(v[0], v[1], v[2]);

export function forwardOf({ yaw, pitch }: EditorCamera): Vec3 {
  const c = Math.cos(pitch);
  return [-Math.sin(yaw) * c, Math.sin(pitch), -Math.cos(yaw) * c];
}

export function rightOf({ yaw }: EditorCamera): Vec3 {
  return [Math.cos(yaw), 0, -Math.sin(yaw)];
}

export function upOf(camera: EditorCamera): Vec3 {
  const [fx, fy, fz] = forwardOf(camera);
  const [rx, ry, rz] = rightOf(camera);
  return [ry * fz - rz * fy, rz * fx - rx * fz, rx * fy - ry * fx];
}

/** The point the camera orbits: `distance` straight ahead. */
export function pivotOf(camera: EditorCamera): Vec3 {
  return add(camera.position, forwardOf(camera), camera.distance);
}

/** The yaw and pitch that look along `forward`, a unit vector. */
function aim([x, y, z]: Vec3): { yaw: number; pitch: number } {
  return { yaw: Math.atan2(-x, -z), pitch: Math.asin(Math.max(-1, Math.min(1, y))) };
}

/** The `override` of `render.set_view_override`. */
export interface ViewOverride {
  readonly transform: { readonly translation: number[]; readonly rotation: number[] };
  readonly projection:
    | { readonly kind: "perspective"; fovY: number; near: number; far: number }
    | { readonly kind: "orthographic"; height: number; near: number; far: number };
}

/** The `override` of `render.set_view_override` that shows what `camera` sees. */
export function viewOverride(camera: EditorCamera): ViewOverride {
  const y = camera.yaw / 2;
  const p = camera.pitch / 2;
  // The yaw quaternion about +Y times the pitch quaternion about +X.
  const rotation = [
    Math.cos(y) * Math.sin(p),
    Math.sin(y) * Math.cos(p),
    -Math.sin(y) * Math.sin(p),
    Math.cos(y) * Math.cos(p),
  ];
  const { near, far } = camera;
  return {
    transform: { translation: [...camera.position], rotation },
    projection:
      camera.projection === "perspective"
        ? { kind: "perspective", fovY: camera.fovY, near, far }
        : {
            kind: "orthographic",
            height: 2 * camera.distance * Math.tan(camera.fovY / 2),
            near,
            far,
          },
  };
}

/** The pivot ahead of a camera read back from a View, which has none of its own. */
const VIEW_PIVOT = 10;

/**
 * The camera a View shows, from `render.view_info`'s column-major `view` (world to view) and
 * `projection` matrices; its pivot is 10 m ahead.
 */
export function cameraFromView(
  view: readonly number[],
  projection: readonly number[],
): EditorCamera {
  const v = (i: number) => view[i] as number;
  const m = (i: number) => projection[i] as number;
  // The view matrix is the inverse of a rigid world matrix: rotation transposed, so row r of the
  // world rotation is column r of the view's.
  const position = [0, 1, 2].map(
    (r) => -(v(4 * r) * v(12) + v(4 * r + 1) * v(13) + v(4 * r + 2) * v(14)),
  ) as unknown as Vec3;
  const perspective = m(15) === 0;
  let near: number;
  let far: number;
  let fovY: number;
  if (perspective) {
    // Reversed depth: m10 = n / (f - n) and m14 = n f / (f - n).
    far = m(14) / m(10);
    near = (m(10) * far) / (1 + m(10));
    fovY = 2 * Math.atan(1 / m(5));
  } else {
    // m10 = 1 / (f - n) and m14 = f / (f - n).
    far = m(14) / m(10);
    near = far - 1 / m(10);
    fovY = 2 * Math.atan(1 / m(5) / VIEW_PIVOT);
  }
  return {
    position,
    ...aim([-v(2), -v(6), -v(10)]),
    distance: VIEW_PIVOT,
    projection: perspective ? "perspective" : "orthographic",
    fovY,
    near,
    far,
    speed: 4,
  };
}

/** `camera` moved to `translation`, looking along the quaternion `rotation`'s view direction. */
export function cameraFromPose(
  camera: EditorCamera,
  translation: Vec3,
  rotation: readonly number[],
): EditorCamera {
  const [x, y, z, w] = rotation as [number, number, number, number];
  // The quaternion applied to -Z.
  const forward: Vec3 = [-2 * (x * z + w * y), -2 * (y * z - w * x), -(1 - 2 * (x * x + y * y))];
  return { ...camera, position: [...translation], ...aim(forward) };
}

/** Turns the camera in place, as looking around while flying. */
export function look(camera: EditorCamera, yaw: number, pitch: number): EditorCamera {
  return {
    ...camera,
    yaw: camera.yaw + yaw,
    pitch: Math.max(-PITCH_LIMIT, Math.min(PITCH_LIMIT, camera.pitch + pitch)),
  };
}

/** Turns the camera about `pivot`, its own by default, at the distance it is from it. */
export function orbit(
  camera: EditorCamera,
  yaw: number,
  pitch: number,
  pivot: Vec3 = pivotOf(camera),
): EditorCamera {
  const distance = length(add(pivot, camera.position, -1));
  const turned = look(camera, yaw, pitch);
  return { ...turned, distance, position: add(pivot, forwardOf(turned), -distance) };
}

/** Moves the camera and its pivot `right` and `up` meters across the view. */
export function pan(camera: EditorCamera, right: number, up: number): EditorCamera {
  const moved = add(add(camera.position, rightOf(camera), right), upOf(camera), up);
  return { ...camera, position: moved };
}

/** Moves the camera `meters` toward its pivot, stopping just short of it. */
export function dolly(camera: EditorCamera, meters: number): EditorCamera {
  const step = Math.min(meters, camera.distance - MIN_DISTANCE);
  return {
    ...camera,
    position: add(camera.position, forwardOf(camera), step),
    distance: camera.distance - step,
  };
}

/**
 * The view ray through `(u, v)` of the picture (-1 to 1, +v up) of a picture `aspect` wide per
 * unit of height: where it starts and its unit direction.
 */
export function rayOf(
  camera: EditorCamera,
  u: number,
  v: number,
  aspect: number,
): { readonly origin: Vec3; readonly dir: Vec3 } {
  const forward = forwardOf(camera);
  const right = rightOf(camera);
  const up = upOf(camera);
  const half = Math.tan(camera.fovY / 2);
  if (camera.projection === "orthographic") {
    const h = half * camera.distance;
    return {
      origin: add(add(camera.position, right, u * h * aspect), up, v * h),
      dir: forward,
    };
  }
  const dir = add(add(forward, right, u * half * aspect), up, v * half);
  const n = length(dir);
  return { origin: camera.position, dir: [dir[0] / n, dir[1] / n, dir[2] / n] };
}

/**
 * Moves the camera `meters` toward what is at `(u, v)` of the picture, stopping just short of the
 * pivot's depth: along the view ray through it, or for an orthographic camera by zooming in and
 * sliding across so that point stays under the pointer.
 */
export function dollyToward(
  camera: EditorCamera,
  u: number,
  v: number,
  aspect: number,
  meters: number,
): EditorCamera {
  const step = Math.min(meters, camera.distance - MIN_DISTANCE);
  if (camera.projection === "orthographic") {
    const slide = step * Math.tan(camera.fovY / 2);
    const moved = dolly(camera, step);
    const across = add(moved.position, rightOf(camera), u * slide * aspect);
    return { ...moved, position: add(across, upOf(camera), v * slide) };
  }
  const { dir } = rayOf(camera, u, v, aspect);
  const f = forwardOf(camera);
  const ahead = dir[0] * f[0] + dir[1] * f[1] + dir[2] * f[2];
  return {
    ...camera,
    position: add(camera.position, dir, step),
    distance: Math.max(MIN_DISTANCE, camera.distance - step * ahead),
  };
}

/** Moves the camera by `[right, up, forward]` meters: up is the world's, the rest the view's. */
export function fly(camera: EditorCamera, [right, up, forward]: Vec3): EditorCamera {
  const moved = add(add(camera.position, rightOf(camera), right), forwardOf(camera), forward);
  return { ...camera, position: add(moved, [0, 1, 0], up) };
}

/** Looks at the center of `box` from where its bounding sphere just fills the view. */
export function frame(camera: EditorCamera, box: Box): EditorCamera {
  const at = (v: readonly number[], i: number) => v[i] as number;
  const center: Vec3 = [0, 1, 2].map((i) => (at(box.min, i) + at(box.max, i)) / 2) as never;
  const radius = Math.max(
    length([0, 1, 2].map((i) => (at(box.max, i) - at(box.min, i)) / 2) as never),
    0.25,
  );
  const distance = radius / Math.sin(camera.fovY / 2);
  return { ...camera, distance, position: add(center, forwardOf(camera), -distance) };
}

/** Looks along a preset axis, orthographically, about the same pivot. */
export function presetView(camera: EditorCamera, preset: PresetView): EditorCamera {
  const [yaw, pitch] = PRESETS[preset];
  const turned = { ...camera, yaw, pitch, projection: "orthographic" as const };
  return { ...turned, position: add(pivotOf(camera), forwardOf(turned), -camera.distance) };
}

/** The preset `camera` looks along, if it looks exactly along one. */
export function presetOf(camera: EditorCamera): Optional<PresetView> {
  const near = (a: number, b: number) =>
    Math.abs(Math.atan2(Math.sin(a - b), Math.cos(a - b))) < 1e-6;
  return (Object.keys(PRESETS) as PresetView[]).find((name) => {
    const [yaw, pitch] = PRESETS[name];
    return near(camera.pitch, pitch) && (Math.abs(pitch) > 1 || near(camera.yaw, yaw));
  });
}
