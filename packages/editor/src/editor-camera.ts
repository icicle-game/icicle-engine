import type { Optional } from "@icicle-engine/core/protocol-client";
/**
 * The editor camera: an orbit around a pivot, sent to the Edit App as a View Override. Nothing of
 * it is in the World.
 */

/** One View of `render.view_info`. */
export interface ViewInfo {
  /** x, y, width and height in window pixels. */
  readonly viewport: readonly number[];
  /** View from world, column-major. */
  readonly view: readonly number[];
  /** Clip from view, column-major; depth is reversed. */
  readonly projection: readonly number[];
}

export interface Projection {
  readonly kind: "perspective" | "orthographic";
  /** Perspective: radians. */
  readonly fovY?: Optional<number>;
  /** Orthographic: meters visible vertically. */
  readonly height?: Optional<number>;
  readonly near: number;
  readonly far: number;
}

export interface EditorCamera {
  /** The point it looks at and turns around. */
  readonly pivot: readonly number[];
  /** Radians about +Y; 0 looks down -Z. */
  readonly yaw: number;
  /** Radians up from the horizon. */
  readonly pitch: number;
  /** Meters from the pivot back to the eye. */
  readonly distance: number;
  readonly projection: Projection;
}

/** The params of `render.set_view_override` for the camera. */
export interface ViewOverride {
  readonly transform: { readonly translation: number[]; readonly rotation: number[] };
  readonly projection: Projection;
}

type Vec3 = readonly number[];
const add = (a: Vec3, b: Vec3, s = 1) => a.map((v, i) => v + s * (b[i] as number));

/** Where a camera of this yaw and pitch looks, and its right and up, in world space. */
function axes({ yaw, pitch }: Pick<EditorCamera, "yaw" | "pitch">) {
  const [sy, cy, sp, cp] = [Math.sin(yaw), Math.cos(yaw), Math.sin(pitch), Math.cos(pitch)];
  return {
    forward: [-sy * cp, sp, -cy * cp],
    right: [cy, 0, -sy],
    up: [sy * sp, cp, cy * sp],
  };
}

/** Meters a window pixel spans at the pivot, for a viewport `height` pixels tall. */
function metersPerPixel({ projection: p, distance }: EditorCamera, height: number): number {
  const visible =
    p.kind === "perspective"
      ? 2 * distance * Math.tan((p.fovY as number) / 2)
      : (p.height as number);
  return visible / height;
}

/** A pivot this far ahead of a View's eye; a View says where it looks from, not at. */
const pivotDistance = 10;

/** Where the editor camera starts with no View to start from: looking at the origin, a little down. */
export const defaultCamera: EditorCamera = {
  pivot: [0, 0, 0],
  yaw: 0,
  pitch: -Math.PI / 8,
  distance: pivotDistance,
  projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 1000 },
};

/** The camera that sees what `view` sees, rolled level. */
export function cameraFromView({ view: v, projection: p }: ViewInfo): EditorCamera {
  const at = (i: number) => v[i] as number;
  // The view matrix's rows are the camera's axes in world space; it looks down its -Z.
  const forward = [-at(2), -at(6), -at(10)];
  // The eye is -Rᵀt, with R the rotation and t the translation of the view matrix.
  const eye = [0, 1, 2].map(
    (c) => -(at(4 * c) * at(12) + at(4 * c + 1) * at(13) + at(4 * c + 2) * at(14)),
  );
  const [p5, p10, p14] = [p[5] as number, p[10] as number, p[14] as number];
  const far = p14 / p10;
  const projection: Projection =
    p[15] === 0
      ? { kind: "perspective", fovY: 2 * Math.atan(1 / p5), near: (p10 * far) / (1 + p10), far }
      : { kind: "orthographic", height: 2 / p5, near: far - 1 / p10, far };
  return {
    pivot: add(eye, forward, pivotDistance),
    yaw: Math.atan2(-(forward[0] as number), -(forward[2] as number)),
    pitch: Math.asin(Math.max(-1, Math.min(1, forward[1] as number))),
    distance: pivotDistance,
    projection,
  };
}

export function viewOverride(camera: EditorCamera): ViewOverride {
  const { yaw, pitch, pivot, distance, projection } = camera;
  const [sy, cy] = [Math.sin(yaw / 2), Math.cos(yaw / 2)];
  const [sp, cp] = [Math.sin(pitch / 2), Math.cos(pitch / 2)];
  return {
    transform: {
      translation: add(pivot, axes(camera).forward, -distance),
      // The yaw about +Y after the pitch about +X.
      rotation: [cy * sp, sy * cp, -sy * sp, cy * cp],
    },
    projection,
  };
}

/** Just short of straight up or down, where yaw would lose its meaning. */
const maxPitch = Math.PI / 2 - 0.01;

/** Turns the camera around its pivot by these radians of yaw and pitch. */
export function orbit(camera: EditorCamera, yaw: number, pitch: number): EditorCamera {
  return {
    ...camera,
    yaw: camera.yaw + yaw,
    pitch: Math.max(-maxPitch, Math.min(maxPitch, camera.pitch + pitch)),
  };
}

/** Slides the camera so the scene at the pivot follows a pointer moved (dx, dy) window pixels. */
export function pan(camera: EditorCamera, dx: number, dy: number, height: number): EditorCamera {
  const m = metersPerPixel(camera, height);
  const { right, up } = axes(camera);
  return { ...camera, pivot: add(add(camera.pivot, right, -dx * m), up, dy * m) };
}

/**
 * Moves the camera `factor` times as far from its pivot; an orthographic one sees as much more and
 * stays where it is, so what it sees stays in front of its far plane.
 */
export function zoom(camera: EditorCamera, factor: number): EditorCamera {
  const { projection: p } = camera;
  return p.kind === "orthographic"
    ? { ...camera, projection: { ...p, height: (p.height as number) * factor } }
    : { ...camera, distance: camera.distance * factor };
}

/** A Viewport's camera presets: perspective, which turns freely, and three orthographic axis views. */
export const presets = ["perspective", "top", "front", "right"] as const;

export type Preset = (typeof presets)[number];

/**
 * The world plane through the origin the ground grid lies in for a View through `preset` on the
 * Render Path `path`: the one across the view, xy on the 2D path whatever the preset.
 */
export function gridPlane(preset: Preset, path: string): "xz" | "xy" | "yz" {
  if (path === "icicle.2d") return "xy";
  return preset === "front" ? "xy" : preset === "right" ? "yz" : "xz";
}

/** Where each orthographic preset looks: top down -Y, front from +Z, right from +X. */
const presetLooks = {
  top: { yaw: 0, pitch: -Math.PI / 2 },
  front: { yaw: 0, pitch: 0 },
  right: { yaw: Math.PI / 2, pitch: 0 },
};

/**
 * The camera `preset` looks through, from `camera`. An orthographic preset looks along its axis at
 * the same pivot, seeing about as much as `camera` does. The perspective preset keeps a perspective
 * `camera`, or else goes back to `perspective`, the perspective camera left, or with none, looks
 * at the pivot the default way.
 */
export function presetCamera(
  camera: EditorCamera,
  preset: Preset,
  perspective?: EditorCamera,
): EditorCamera {
  const p = camera.projection;
  if (preset === "perspective") {
    return p.kind === "perspective"
      ? camera
      : (perspective ?? { ...defaultCamera, pivot: camera.pivot });
  }
  const height = p.kind === "perspective" ? metersPerPixel(camera, 1) : (p.height as number);
  return {
    pivot: camera.pivot,
    ...presetLooks[preset],
    // Far enough back that the scene around the pivot is in front of it.
    distance: 500,
    projection: { kind: "orthographic", height, near: 0.1, far: 1000 },
  };
}

/** Looks at the box's center from where its bounding sphere just fits the view. */
export function focus(
  camera: EditorCamera,
  { min, max }: { readonly min: Vec3; readonly max: Vec3 },
): EditorCamera {
  const pivot = min.map((v, i) => (v + (max[i] as number)) / 2);
  const radius = Math.hypot(...min.map((v, i) => (max[i] as number) - v)) / 2;
  const { projection: p } = camera;
  return p.kind === "perspective"
    ? { ...camera, pivot, distance: radius / Math.sin((p.fovY as number) / 2) }
    : { ...camera, pivot, projection: { ...p, height: 2 * radius } };
}
