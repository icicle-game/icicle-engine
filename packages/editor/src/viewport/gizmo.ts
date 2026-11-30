import type { Optional } from "@icicle-engine/core";
import { type EditorCamera, forwardOf, rightOf, upOf, type Vec3 } from "./camera.ts";

export type Quat = readonly [number, number, number, number];
/** A row-major 3x4 affine matrix, as `icicle.GlobalTransform` holds it. */
export type Affine = readonly number[];
/** The value of an `icicle.Transform`. */
export interface Pose {
  readonly translation: Vec3;
  readonly rotation: Quat;
  readonly scale: Vec3;
}
/** An entity the Gizmo transforms: its parent's world matrix, the identity for a root, and its Transform. */
export interface Target {
  readonly parent: Affine;
  readonly local: Pose;
}
/** A Viewport cell's camera and the size of its picture, in device pixels. */
export interface Lens {
  readonly camera: EditorCamera;
  readonly width: number;
  readonly height: number;
}

export type GizmoTool = "move" | "rotate" | "scale";
/** An arrow, ring or cube along an axis, a plane square, the center, or Rotate's ring facing the camera. */
export type Handle = "x" | "y" | "z" | "xy" | "xz" | "yz" | "center" | "view";

/** Where a Gizmo stands and the world directions of its three axes. */
export interface Gizmo {
  readonly tool: GizmoTool;
  readonly origin: Vec3;
  readonly axes: readonly [Vec3, Vec3, Vec3];
}

/** What a drag does to each entity it transforms, about `pivot`. */
export type Change =
  | { readonly kind: "move"; readonly delta: Vec3; readonly pivot: Vec3 }
  | { readonly kind: "rotate"; readonly axis: Vec3; readonly angle: number; readonly pivot: Vec3 }
  | {
      readonly kind: "scale";
      readonly axes: readonly [Vec3, Vec3, Vec3];
      readonly factors: Vec3;
      readonly pivot: Vec3;
    };

/** A Debug Draw shape, as `render.debug_draw` takes it. */
export type Shape =
  | {
      readonly kind: "polyline";
      readonly points: number[][];
      readonly closed?: boolean;
      readonly width: number;
      readonly color: number[];
      readonly depthTest: false;
    }
  | {
      readonly kind: "arc";
      readonly center: number[];
      readonly x: number[];
      readonly y: number[];
      readonly start: number;
      readonly end: number;
      readonly width: number;
      readonly color: number[];
      readonly depthTest: false;
    }
  | {
      readonly kind: "mesh";
      readonly positions: number[][];
      readonly color: number[];
      readonly depthTest: false;
    };

export interface GizmoColors {
  readonly x: readonly number[];
  readonly y: readonly number[];
  readonly z: readonly number[];
  /** The handle under the pointer or being dragged. */
  readonly hover: readonly number[];
  readonly center: readonly number[];
}

/** Logical pixels from the center to the end of an axis, whatever the distance. */
const SIZE = 96;
/** Logical pixels the pointer may be off a handle and still grab it. */
const REACH = 8;
const LINE = 2;
const OUTLINE = 1.5;
/** Fractions of SIZE. */
const MOVE_SHAFT = [0.15, 0.8] as const;
const CONE_RADIUS = 0.065;
const PLANE = [0.18, 0.38] as const;
const SCALE_SHAFT = [0.15, 0.85] as const;
const CUBE_AT = 0.92;
const CUBE = 0.07;
const CENTER_CUBE = 0.09;
/** Logical pixels of half the Move center square. */
const CENTER_SQUARE = 5;
const PLANE_ALPHA = 0.35;
const SWEEP_ALPHA = 0.3;
/** How much darker the far half of a Rotate ring is. */
const BACK_SHADE = 0.5;
/** The radius of Rotate's ring facing the camera, as a fraction of SIZE. */
const VIEW_RING = 1.2;
/** How squarely, at most, the camera may look along a Rotate ring's axis for the ring to count as edge-on. */
const EDGE_ON = 0.2;

const X: Vec3 = [1, 0, 0];
const Y: Vec3 = [0, 1, 0];
const Z: Vec3 = [0, 0, 1];
const IDENTITY: Quat = [0, 0, 0, 1];

const add = (a: Vec3, b: Vec3, k = 1): Vec3 => [a[0] + b[0] * k, a[1] + b[1] * k, a[2] + b[2] * k];
const sub = (a: Vec3, b: Vec3): Vec3 => add(a, b, -1);
const times = (a: Vec3, k: number): Vec3 => [a[0] * k, a[1] * k, a[2] * k];
const dot = (a: Vec3, b: Vec3) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const cross = (a: Vec3, b: Vec3): Vec3 => [
  a[1] * b[2] - a[2] * b[1],
  a[2] * b[0] - a[0] * b[2],
  a[0] * b[1] - a[1] * b[0],
];
const unit = (a: Vec3): Vec3 => times(a, 1 / (Math.hypot(...a) || 1));

/** `a` after `b`, as `multiplyRotations` composes them. */
function compose([ax, ay, az, aw]: Quat, [bx, by, bz, bw]: Quat): Quat {
  return [
    aw * bx + ax * bw + ay * bz - az * by,
    aw * by - ax * bz + ay * bw + az * bx,
    aw * bz + ax * by - ay * bx + az * bw,
    aw * bw - ax * bx - ay * by - az * bz,
  ];
}
const conjugate = ([x, y, z, w]: Quat): Quat => [-x, -y, -z, w];
function normalized(q: Quat): Quat {
  const n = Math.hypot(...q) || 1;
  return [q[0] / n, q[1] / n, q[2] / n, q[3] / n];
}
function rotate([x, y, z, w]: Quat, v: Vec3): Vec3 {
  const q: Vec3 = [x, y, z];
  const t = times(cross(q, v), 2);
  return add(add(v, t, w), cross(q, t));
}
function aboutAxis(axis: Vec3, angle: number): Quat {
  const s = Math.sin(angle / 2);
  const [x, y, z] = unit(axis);
  return [x * s, y * s, z * s, Math.cos(angle / 2)];
}

/** The matrix of a Transform: scale, then rotation, then translation. */
function matrixOf({
  translation: [tx, ty, tz],
  rotation: [x, y, z, w],
  scale: [sx, sy, sz],
}: Pose) {
  return [
    (1 - 2 * (y * y + z * z)) * sx,
    2 * (x * y - w * z) * sy,
    2 * (x * z + w * y) * sz,
    tx,
    2 * (x * y + w * z) * sx,
    (1 - 2 * (x * x + z * z)) * sy,
    2 * (y * z - w * x) * sz,
    ty,
    2 * (x * z - w * y) * sx,
    2 * (y * z + w * x) * sy,
    (1 - 2 * (x * x + y * y)) * sz,
    tz,
  ];
}
const at = (m: Affine, i: number) => m[i] as number;
function multiply(a: Affine, b: Affine): number[] {
  const out: number[] = [];
  for (let r = 0; r < 12; r += 4) {
    for (let c = 0; c < 4; c++) {
      out.push(
        at(a, r) * at(b, c) +
          at(a, r + 1) * at(b, 4 + c) +
          at(a, r + 2) * at(b, 8 + c) +
          (c === 3 ? at(a, r + 3) : 0),
      );
    }
  }
  return out;
}
const translationOf = (m: Affine): Vec3 => [at(m, 3), at(m, 7), at(m, 11)];
/** Where `m` takes the point `p`. */
const transformPoint = (m: Affine, p: Vec3): Vec3 =>
  [0, 4, 8].map(
    (r) => at(m, r) * p[0] + at(m, r + 1) * p[1] + at(m, r + 2) * p[2] + at(m, r + 3),
  ) as unknown as Vec3;
function invert(m: Affine): Optional<number[]> {
  const [a, b, c, d, e, f, g, h, i] = [0, 1, 2, 4, 5, 6, 8, 9, 10].map((k) => at(m, k)) as [
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
    number,
  ];
  const rows: [Vec3, Vec3, Vec3] = [
    [e * i - f * h, c * h - b * i, b * f - c * e],
    [f * g - d * i, a * i - c * g, c * d - a * f],
    [d * h - e * g, b * g - a * h, a * e - b * d],
  ];
  const det = a * rows[0][0] + b * rows[1][0] + c * rows[2][0];
  if (Math.abs(det) < 1e-12) return undefined;
  const t = translationOf(m);
  return rows.flatMap((row) => {
    const r = times(row, 1 / det);
    return [...r, -dot(r, t)];
  });
}
/** The rotation of `m` with its scale taken out. */
function rotationOf(m: Affine): Quat {
  const column = (j: number): Vec3 => [at(m, j), at(m, 4 + j), at(m, 8 + j)];
  const c0 = unit(column(0));
  const c1 = unit(add(column(1), c0, -dot(column(1), c0)));
  const c2 = cross(c0, c1);
  const [r00, r10, r20] = c0;
  const [r01, r11, r21] = c1;
  const [r02, r12, r22] = c2;
  const trace = r00 + r11 + r22;
  let q: Quat;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1) * 2;
    q = [(r21 - r12) / s, (r02 - r20) / s, (r10 - r01) / s, s / 4];
  } else if (r00 > r11 && r00 > r22) {
    const s = Math.sqrt(1 + r00 - r11 - r22) * 2;
    q = [s / 4, (r01 + r10) / s, (r02 + r20) / s, (r21 - r12) / s];
  } else if (r11 > r22) {
    const s = Math.sqrt(1 + r11 - r00 - r22) * 2;
    q = [(r01 + r10) / s, s / 4, (r12 + r21) / s, (r02 - r20) / s];
  } else {
    const s = Math.sqrt(1 + r22 - r00 - r11) * 2;
    q = [(r02 + r20) / s, (r12 + r21) / s, s / 4, (r10 - r01) / s];
  }
  return normalized(q);
}
const worldOf = (t: Target) => multiply(t.parent, matrixOf(t.local));

// ---- The camera ----

interface Frame {
  readonly position: Vec3;
  readonly forward: Vec3;
  readonly right: Vec3;
  readonly up: Vec3;
  readonly perspective: boolean;
  /** tan(fovY / 2). */
  readonly tan: number;
  readonly aspect: number;
}
function frameOf({ camera, width, height }: Lens): Frame {
  return {
    position: camera.position,
    forward: forwardOf(camera),
    right: rightOf(camera),
    up: upOf(camera),
    perspective: camera.projection === "perspective",
    tan: Math.tan(camera.fovY / 2),
    aspect: width / Math.max(height, 1),
  };
}

/** The picture pixel `p` shows at, and its depth ahead of the camera; nothing behind the camera. */
export function project(lens: Lens, p: Vec3): Optional<readonly [number, number, number]> {
  const f = frameOf(lens);
  const v = sub(p, f.position);
  const depth = dot(v, f.forward);
  if (f.perspective && depth <= 1e-6) return undefined;
  const k = (f.perspective ? depth : lens.camera.distance) * f.tan;
  const nx = dot(v, f.right) / (k * f.aspect);
  const ny = dot(v, f.up) / k;
  return [(nx * 0.5 + 0.5) * lens.width, (0.5 - ny * 0.5) * lens.height, depth];
}

interface Ray {
  readonly origin: Vec3;
  readonly dir: Vec3;
}
/** The ray through picture pixel `(x, y)`. */
export function rayAt(lens: Lens, x: number, y: number): Ray {
  const f = frameOf(lens);
  const nx = (x / lens.width) * 2 - 1;
  const ny = 1 - (y / lens.height) * 2;
  if (f.perspective) {
    const across = add(times(f.right, nx * f.tan * f.aspect), f.up, ny * f.tan);
    return { origin: f.position, dir: unit(add(f.forward, across)) };
  }
  const half = lens.camera.distance * f.tan;
  const across = add(times(f.right, nx * half * f.aspect), f.up, ny * half);
  return { origin: add(f.position, across), dir: f.forward };
}

/** Meters a device pixel spans at `p`. */
function metersPerPixel(lens: Lens, p: Vec3): number {
  const f = frameOf(lens);
  const depth = f.perspective
    ? Math.max(dot(sub(p, f.position), f.forward), lens.camera.near)
    : lens.camera.distance;
  return (2 * depth * f.tan) / Math.max(lens.height, 1);
}
/** The unit direction from `p` toward the camera. */
function towardCamera(lens: Lens, p: Vec3): Vec3 {
  const f = frameOf(lens);
  return f.perspective ? unit(sub(f.position, p)) : times(f.forward, -1);
}

/**
 * The parameter along the line `origin + t axis` under picture pixel `(x, y)`, which first slides
 * onto the line's picture so motion across it changes nothing; nothing when it runs into the view.
 */
function alongAxis(lens: Lens, origin: Vec3, axis: Vec3, x: number, y: number): Optional<number> {
  const from = project(lens, origin);
  const to = project(lens, add(origin, axis, metersPerPixel(lens, origin) * 100));
  if (!from || !to) return undefined;
  const [dx, dy] = [to[0] - from[0], to[1] - from[1]];
  const k = ((x - from[0]) * dx + (y - from[1]) * dy) / (dx * dx + dy * dy || 1);
  const ray = rayAt(lens, from[0] + k * dx, from[1] + k * dy);
  const w = sub(origin, ray.origin);
  const b = dot(axis, ray.dir);
  const denominator = 1 - b * b;
  if (denominator < 1e-6) return undefined;
  return (b * dot(ray.dir, w) - dot(axis, w)) / denominator;
}
/** Where the ray meets the plane through `origin` facing `normal`; nothing when it misses. */
function onPlane(origin: Vec3, normal: Vec3, ray: Ray): Optional<Vec3> {
  const facing = dot(ray.dir, normal);
  if (Math.abs(facing) < 1e-6) return undefined;
  const s = dot(sub(origin, ray.origin), normal) / facing;
  return s < 0 ? undefined : add(ray.origin, ray.dir, s);
}

// ---- Placing ----

/**
 * The Gizmo of `tool` for `targets`, the active entity last: at `center`, the middle of their world
 * box, else their mean position, or at the active one's; along the world axes or the active
 * entity's. Scale always lies along the entity's own axes.
 */
export function placeGizmo(
  tool: GizmoTool,
  space: "world" | "local",
  pivot: "center" | "active",
  targets: readonly Target[],
  center?: Optional<Vec3>,
): Optional<Gizmo> {
  const active = targets.at(-1);
  if (!active) return undefined;
  const world = worldOf(active);
  const origin =
    pivot === "center"
      ? (center ??
        times(
          targets.reduce<Vec3>((sum, t) => add(sum, translationOf(worldOf(t))), [0, 0, 0]),
          1 / targets.length,
        ))
      : translationOf(world);
  const rotation = tool === "scale" || space === "local" ? rotationOf(world) : IDENTITY;
  return { tool, origin, axes: [rotate(rotation, X), rotate(rotation, Y), rotate(rotation, Z)] };
}

// ---- Handles ----

const AXES = ["x", "y", "z"] as const;
/** Each handle's color: an axis's own, a plane's that of the axis it faces. */
const TINT: Readonly<Record<Handle, keyof GizmoColors>> = {
  x: "x",
  y: "y",
  z: "z",
  xy: "z",
  xz: "y",
  yz: "x",
  center: "center",
  view: "center",
};
const PLANES = [
  ["xy", 0, 1, 2],
  ["xz", 0, 2, 1],
  ["yz", 1, 2, 0],
] as const;

interface Part {
  readonly handle: Handle;
  /** World points of a polyline the pointer grabs near. */
  readonly line?: readonly Vec3[];
  /** World corners of a convex area the pointer grabs inside. */
  readonly area?: readonly Vec3[];
  /** Where it is, for drawing the far parts first. */
  readonly anchor: Vec3;
  readonly draw: (color: readonly number[]) => Shape[];
  /** What it draws before every part's `draw`, such as a ring's far half. */
  readonly behind?: (color: readonly number[]) => Shape[];
}

const points = (list: readonly Vec3[]) => list.map((p) => [...p]);

/** A cone from `base` to `tip`, as triangles. */
function cone(base: Vec3, tip: Vec3, radius: number, color: readonly number[]): Shape {
  const axis = unit(sub(tip, base));
  const side = unit(cross(axis, Math.abs(axis[1]) < 0.9 ? Y : X));
  const other = cross(axis, side);
  const n = 16;
  const rim = Array.from({ length: n }, (_, i) => {
    const t = (i / n) * 2 * Math.PI;
    return add(add(base, side, Math.cos(t) * radius), other, Math.sin(t) * radius);
  });
  const positions = rim.flatMap((p, i) => {
    const q = rim[(i + 1) % n] as Vec3;
    return [tip, p, q, base, q, p];
  });
  return { kind: "mesh", positions: points(positions), color: [...color], depthTest: false };
}

/** A cube along `axes` shading each face toward the camera by how squarely it faces it. */
function cube(
  lens: Lens,
  center: Vec3,
  axes: readonly [Vec3, Vec3, Vec3],
  half: number,
  color: readonly number[],
): Shape[] {
  const view = towardCamera(lens, center);
  return [0, 1, 2].flatMap((i) =>
    [1, -1].flatMap((sign): Shape[] => {
      const normal = times(axes[i] as Vec3, sign);
      const facing = dot(normal, view);
      // Only the faces toward the camera, which never overlap, so drawing order does not matter.
      if (facing <= 0) return [];
      const u = times(axes[(i + 1) % 3] as Vec3, half);
      const v = times(axes[(i + 2) % 3] as Vec3, half);
      const c = add(center, normal, half);
      const corners = [sub(sub(c, u), v), sub(add(c, u), v), add(add(c, u), v), add(sub(c, u), v)];
      const shade = 0.7 + 0.3 * facing;
      const [r, g, b, alpha = 1] = color as number[];
      return [
        {
          kind: "mesh",
          positions: points([0, 1, 2, 0, 2, 3].map((k) => corners[k] as Vec3)),
          color: [(r as number) * shade, (g as number) * shade, (b as number) * shade, alpha],
          depthTest: false,
        },
      ];
    }),
  );
}

/** The half of a ring about an axis toward the camera, or all of it when the camera looks along the axis. */
function ringSpan(lens: Lens, gizmo: Gizmo, i: number): readonly [number, number] {
  const u = gizmo.axes[(i + 1) % 3] as Vec3;
  const v = gizmo.axes[(i + 2) % 3] as Vec3;
  const view = towardCamera(lens, gizmo.origin);
  const [cu, cv] = [dot(view, u), dot(view, v)];
  if (Math.hypot(cu, cv) < 0.05) return [0, 2 * Math.PI];
  const middle = Math.atan2(cv, cu);
  return [middle - Math.PI / 2, middle + Math.PI / 2];
}

/** Two perpendicular vectors `length` long across the plane facing `normal`. */
function faceOn(normal: Vec3, length: number): readonly [Vec3, Vec3] {
  const u = unit(cross(Math.abs(normal[1]) < 0.9 ? Y : X, normal));
  return [times(u, length), times(cross(normal, u), length)];
}

function partsOf(gizmo: Gizmo, lens: Lens, scale: number): Part[] {
  const { origin, axes, tool } = gizmo;
  const s = SIZE * scale * metersPerPixel(lens, origin);
  const view = towardCamera(lens, origin);
  const f = frameOf(lens);
  const width = LINE * scale;
  const square = (half: number) => [
    add(add(origin, f.right, -half), f.up, -half),
    add(add(origin, f.right, half), f.up, -half),
    add(add(origin, f.right, half), f.up, half),
    add(add(origin, f.right, -half), f.up, half),
  ];
  const parts: Part[] = [];
  const mpp = metersPerPixel(lens, origin);
  if (tool === "rotate") {
    AXES.forEach((handle, i) => {
      const u = times(axes[(i + 1) % 3] as Vec3, s);
      const v = times(axes[(i + 2) % 3] as Vec3, s);
      const [start, end] = ringSpan(lens, gizmo, i);
      const line = Array.from({ length: 33 }, (_, k) => {
        const t = start + ((end - start) * k) / 32;
        return add(add(origin, u, Math.cos(t)), v, Math.sin(t));
      });
      parts.push({
        handle,
        line,
        anchor: line[16] as Vec3,
        // The far half as a darker hairline, under everything else.
        behind: (color) =>
          end - start < 2 * Math.PI
            ? [
                {
                  kind: "arc",
                  center: [...origin],
                  x: [...u],
                  y: [...v],
                  start: end,
                  end: start + 2 * Math.PI,
                  width: 1,
                  color: [...color.slice(0, 3).map((k) => k * BACK_SHADE), 1],
                  depthTest: false,
                },
              ]
            : [],
        draw: (color) => [
          {
            kind: "arc",
            center: [...origin],
            x: [...u],
            y: [...v],
            start,
            end,
            width,
            color: [...color],
            depthTest: false,
          },
        ],
      });
    });
    const [u, v] = faceOn(view, s * VIEW_RING);
    const line = Array.from({ length: 65 }, (_, k) => {
      const t = (2 * Math.PI * k) / 64;
      return add(add(origin, u, Math.cos(t)), v, Math.sin(t));
    });
    parts.push({
      handle: "view",
      line,
      anchor: origin,
      draw: (color) => [
        {
          kind: "arc",
          center: [...origin],
          x: [...u],
          y: [...v],
          start: 0,
          end: 2 * Math.PI,
          width,
          color: [...color],
          depthTest: false,
        },
      ],
    });
    return parts;
  }
  const center = tool === "move" ? CENTER_SQUARE * scale * mpp : CENTER_CUBE * s;
  const grab = Math.max(center, REACH * scale * mpp);
  parts.push({
    handle: "center",
    area: square(grab),
    anchor: origin,
    draw: (color) =>
      tool === "move"
        ? [
            {
              kind: "polyline",
              points: points(square(center)),
              closed: true,
              width: OUTLINE * scale,
              color: [...color],
              depthTest: false,
            },
          ]
        : cube(lens, origin, axes, center, color),
  });
  if (tool === "move") {
    for (const [handle, i, j, k] of PLANES) {
      // A plane seen edge-on cannot be dragged in.
      if (Math.abs(dot(axes[k], view)) < 0.2) continue;
      const u = axes[i];
      const v = axes[j];
      const [near, far] = [PLANE[0] * s, PLANE[1] * s];
      const corners = [
        add(add(origin, u, near), v, near),
        add(add(origin, u, far), v, near),
        add(add(origin, u, far), v, far),
        add(add(origin, u, near), v, far),
      ];
      parts.push({
        handle,
        area: corners,
        anchor: add(add(origin, u, (near + far) / 2), v, (near + far) / 2),
        draw: (color) => [
          {
            kind: "mesh",
            positions: points([
              corners[0],
              corners[1],
              corners[2],
              corners[0],
              corners[2],
              corners[3],
            ] as Vec3[]),
            color: [color[0] as number, color[1] as number, color[2] as number, PLANE_ALPHA],
            depthTest: false,
          },
          {
            kind: "polyline",
            points: points(corners),
            closed: true,
            width: OUTLINE * scale,
            color: [...color],
            depthTest: false,
          },
        ],
      });
    }
  }
  const [from, to] = tool === "move" ? MOVE_SHAFT : SCALE_SHAFT;
  AXES.forEach((handle, i) => {
    const a = axes[i] as Vec3;
    // An axis pointing at the camera cannot be dragged along.
    if (Math.abs(dot(a, view)) > 0.97) return;
    const tip = add(origin, a, tool === "move" ? s : (CUBE_AT + CUBE) * s);
    const shaft = [add(origin, a, from * s), add(origin, a, to * s)];
    parts.push({
      handle,
      line: [shaft[0] as Vec3, tip],
      anchor: add(origin, a, s / 2),
      draw: (color) => [
        { kind: "polyline", points: points(shaft), width, color: [...color], depthTest: false },
        ...(tool === "move"
          ? [cone(shaft[1] as Vec3, tip, CONE_RADIUS * s, color)]
          : cube(lens, add(origin, a, CUBE_AT * s), axes, CUBE * s, color)),
      ],
    });
  });
  return parts;
}

/** Device-pixel distance from `(x, y)` to the segment from `a` to `b`. */
function toSegment(x: number, y: number, a: readonly number[], b: readonly number[]): number {
  const [ax, ay] = a as [number, number];
  const [dx, dy] = [(b[0] as number) - ax, (b[1] as number) - ay];
  const t = Math.max(0, Math.min(1, ((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy || 1)));
  return Math.hypot(x - ax - t * dx, y - ay - t * dy);
}
/** Whether `(x, y)` is inside the convex polygon `corners`. */
function inside(x: number, y: number, corners: readonly (readonly number[])[]): boolean {
  let sign = 0;
  for (const [i, a] of corners.entries()) {
    const b = corners[(i + 1) % corners.length] as readonly number[];
    const side = Math.sign(
      ((b[0] as number) - (a[0] as number)) * (y - (a[1] as number)) -
        ((b[1] as number) - (a[1] as number)) * (x - (a[0] as number)),
    );
    if (side === 0) continue;
    if (sign !== 0 && side !== sign) return false;
    sign = side;
  }
  return true;
}

/**
 * The handle under picture pixel `(x, y)`: the center, then a plane square the pixel is inside,
 * then the nearest arrow, ring or cube within reach. `scale` is device pixels per logical pixel.
 */
export function hitGizmo(
  gizmo: Gizmo,
  lens: Lens,
  x: number,
  y: number,
  scale: number,
): Optional<Handle> {
  let best: Optional<Handle>;
  let nearest = REACH * scale;
  for (const part of partsOf(gizmo, lens, scale)) {
    const shown = (part.area ?? part.line ?? []).map((p) => project(lens, p));
    if (shown.some((p) => p === undefined)) continue;
    const at = shown as (readonly number[])[];
    if (part.area) {
      if (inside(x, y, at)) return part.handle;
      continue;
    }
    for (let i = 1; i < at.length; i++) {
      const d = toSegment(x, y, at[i - 1] as readonly number[], at[i] as readonly number[]);
      if (d <= nearest) {
        nearest = d;
        best = part.handle;
      }
    }
  }
  return best;
}

/**
 * The Debug Draw shapes of `gizmo`, the far parts first since shapes have no depth among
 * themselves; `hot` in the hover color, and a Rotate drag's swept angle filled in.
 */
export function gizmoShapes(
  gizmo: Gizmo,
  lens: Lens,
  scale: number,
  colors: GizmoColors,
  hot?: Optional<Handle>,
  drag?: Optional<Drag>,
): Shape[] {
  const f = frameOf(lens);
  const depth = (p: Vec3) => dot(sub(p, f.position), f.forward);
  const colorOf = (handle: Handle) => (handle === hot ? colors.hover : colors[TINT[handle]]);
  const parts = partsOf(gizmo, lens, scale).sort((a, b) => depth(b.anchor) - depth(a.anchor));
  const shapes = [
    ...parts.flatMap((p) => p.behind?.(colorOf(p.handle)) ?? []),
    ...parts.flatMap((p) => p.draw(colorOf(p.handle))),
  ];
  if (drag?.change.kind === "rotate" && drag.from) {
    const { axis, angle } = drag.change;
    const s = SIZE * scale * metersPerPixel(lens, gizmo.origin);
    const u = unit(drag.from);
    const w = cross(axis, u);
    const sweep = Math.max(-2 * Math.PI, Math.min(2 * Math.PI, angle));
    const n = Math.max(1, Math.ceil((Math.abs(sweep) / (2 * Math.PI)) * 64));
    const rim = Array.from({ length: n + 1 }, (_, k) => {
      const t = (sweep * k) / n;
      return add(add(gizmo.origin, u, Math.cos(t) * s), w, Math.sin(t) * s);
    });
    const fill = rim.slice(1).flatMap((p, k) => [gizmo.origin, rim[k] as Vec3, p]);
    const [r, g, b] = colors.hover as [number, number, number];
    shapes.unshift({
      kind: "mesh",
      positions: points(fill),
      color: [r, g, b, SWEEP_ALPHA],
      depthTest: false,
    });
    shapes.push({
      kind: "polyline",
      points: points([rim[0] as Vec3, gizmo.origin, rim[n] as Vec3]),
      width: OUTLINE * scale,
      color: [...colors.hover],
      depthTest: false,
    });
  }
  return shapes;
}

// ---- Dragging ----

/** A drag of one handle, from the press to now. */
export interface Drag {
  readonly gizmo: Gizmo;
  readonly handle: Handle;
  /** Meters from the center to the end of an axis when the drag started. */
  readonly size: number;
  readonly press: readonly [number, number];
  /** Where the press grabbed: a point on a plane, or a distance along an axis. */
  readonly grabbed: Vec3 | number;
  /** A Rotate drag's vector from the center to the pointer where it started, on the ring's plane. */
  readonly from: Optional<Vec3>;
  /**
   * A Rotate drag of a ring seen nearly edge-on, whose plane the pointer's ray meets far off or not
   * at all: it follows the pointer's angle about the center on screen instead.
   */
  readonly onScreen: boolean;
  /**
   * The vector the Rotate drag last turned to, the pointer's pixel offset from the center when
   * `onScreen`; and the angle swept so far.
   */
  last: Optional<Vec3>;
  swept: number;
  /** The change it last made, kept while the pointer goes where nothing follows it. */
  change: Change;
}

const axisIndex = (handle: Handle) => AXES.indexOf(handle as "x");
/** The axis a Rotate ring turns about: its Gizmo axis, or toward the camera for the outer ring. */
const ringAxis = (gizmo: Gizmo, handle: Handle, lens: Lens): Vec3 =>
  handle === "view" ? towardCamera(lens, gizmo.origin) : (gizmo.axes[axisIndex(handle)] as Vec3);
/** The normal of the plane a Move of `handle` slides in; the view's for the center. */
function slidePlane(gizmo: Gizmo, handle: Handle, lens: Lens): Vec3 {
  const plane = PLANES.find(([h]) => h === handle);
  return plane ? gizmo.axes[plane[3]] : towardCamera(lens, gizmo.origin);
}

function noChange(gizmo: Gizmo): Change {
  const pivot = gizmo.origin;
  if (gizmo.tool === "move") return { kind: "move", delta: [0, 0, 0], pivot };
  if (gizmo.tool === "rotate") return { kind: "rotate", axis: X, angle: 0, pivot };
  return { kind: "scale", axes: gizmo.axes, factors: [1, 1, 1], pivot };
}

/** Starts dragging `handle` from picture pixel `(x, y)`; nothing when the pointer cannot grab it there. */
export function startDrag(
  gizmo: Gizmo,
  handle: Handle,
  lens: Lens,
  x: number,
  y: number,
  scale = 1,
): Optional<Drag> {
  const ray = rayAt(lens, x, y);
  const i = axisIndex(handle);
  const base = {
    gizmo,
    handle,
    size: SIZE * scale * metersPerPixel(lens, gizmo.origin),
    press: [x, y] as const,
    from: undefined,
    onScreen: false,
    last: undefined,
    swept: 0,
    change: noChange(gizmo),
  };
  if (gizmo.tool === "rotate") {
    const axis = ringAxis(gizmo, handle, lens);
    const view = towardCamera(lens, gizmo.origin);
    const center = project(lens, gizmo.origin);
    if (Math.abs(dot(axis, view)) < EDGE_ON && center) {
      const last: Vec3 = [x - center[0], y - center[1], 0];
      const change = { ...base.change, axis } as Change;
      return { ...base, grabbed: 0, from: unit(cross(axis, view)), onScreen: true, last, change };
    }
    const hit = onPlane(gizmo.origin, axis, ray);
    if (!hit) return undefined;
    const from = sub(hit, gizmo.origin);
    return { ...base, grabbed: hit, from, last: from, change: { ...base.change, axis } as Change };
  }
  if (handle === "center" && gizmo.tool === "scale") return { ...base, grabbed: 0 };
  if (i >= 0) {
    const t = alongAxis(lens, gizmo.origin, gizmo.axes[i] as Vec3, x, y);
    return t === undefined ? undefined : { ...base, grabbed: t };
  }
  const hit = onPlane(gizmo.origin, slidePlane(gizmo, handle, lens), ray);
  return hit ? { ...base, grabbed: hit } : undefined;
}

/** Rounds `value` to the nearest multiple of `step`, when there is a step. */
const snapTo = (value: number, step: Optional<number>) =>
  step && step > 0 ? Math.round(value / step) * step : value;

/**
 * What dragging to picture pixel `(x, y)` does, from the press: `move` snaps the distance along
 * each Gizmo axis to meters, `angle` the turn to degrees.
 */
export function dragChange(
  drag: Drag,
  lens: Lens,
  x: number,
  y: number,
  snap: { readonly move?: Optional<number>; readonly angle?: Optional<number> },
  scale = 1,
): Change {
  const { gizmo, handle } = drag;
  const pivot = gizmo.origin;
  const ray = rayAt(lens, x, y);
  const i = axisIndex(handle);
  if (gizmo.tool === "rotate") {
    const axis = ringAxis(gizmo, handle, lens);
    const center = drag.onScreen ? project(lens, pivot) : undefined;
    if (center && drag.last) {
      const v: Vec3 = [x - center[0], y - center[1], 0];
      // Pixels run down, so a turn counterclockwise on screen is a negative angle here; it turns
      // the entity counterclockwise as the camera sees the axis.
      const turn = -Math.atan2(cross(drag.last, v)[2], dot(drag.last, v));
      drag.swept += dot(axis, towardCamera(lens, pivot)) < 0 ? -turn : turn;
      drag.last = v;
    }
    const hit = drag.onScreen ? undefined : onPlane(pivot, axis, ray);
    if (hit && drag.last) {
      const v = sub(hit, pivot);
      drag.swept += Math.atan2(dot(cross(drag.last, v), axis), dot(drag.last, v));
      drag.last = v;
    }
    const degrees = snapTo((drag.swept * 180) / Math.PI, snap.angle);
    drag.change = { kind: "rotate", axis, angle: (degrees * Math.PI) / 180, pivot };
    return drag.change;
  }
  if (gizmo.tool === "scale") {
    let factor: number;
    if (handle === "center") {
      const [x0, y0] = drag.press;
      factor = 1 + (x - x0 - (y - y0)) / (SIZE * scale);
    } else {
      const t = alongAxis(lens, pivot, gizmo.axes[i] as Vec3, x, y);
      if (t === undefined) return drag.change;
      const t0 = drag.grabbed as number;
      factor = Math.abs(t0) > 1e-9 ? t / t0 : 1;
    }
    factor = Math.max(0.01, factor);
    const factors = [0, 1, 2].map((k) =>
      handle === "center" || k === i ? factor : 1,
    ) as unknown as Vec3;
    drag.change = { kind: "scale", axes: gizmo.axes, factors, pivot };
    return drag.change;
  }
  let moved: Vec3;
  if (i >= 0) {
    const t = alongAxis(lens, pivot, gizmo.axes[i] as Vec3, x, y);
    if (t === undefined) return drag.change;
    moved = times(gizmo.axes[i] as Vec3, t - (drag.grabbed as number));
  } else {
    const hit = onPlane(pivot, slidePlane(gizmo, handle, lens), ray);
    if (!hit) return drag.change;
    moved = sub(hit, drag.grabbed as Vec3);
  }
  const delta = gizmo.axes.reduce<Vec3>(
    (sum, a) => add(sum, a, snapTo(dot(moved, a), snap.move)),
    [0, 0, 0],
  );
  drag.change = { kind: "move", delta, pivot };
  return drag.change;
}

/** The Transform `target` takes when `change` moves, turns or scales it in world space. */
export function applyChange(change: Change, target: Target): Pose {
  const { local, parent } = target;
  const toParent = invert(parent);
  if (!toParent) return local;
  const position = translationOf(worldOf(target));
  const inParent = (p: Vec3) => transformPoint(toParent, p);
  switch (change.kind) {
    case "move":
      return { ...local, translation: inParent(add(position, change.delta)) };
    case "rotate": {
      const turn = aboutAxis(change.axis, change.angle);
      const to = add(change.pivot, rotate(turn, sub(position, change.pivot)));
      // The world turn seen from the parent's frame, applied after the entity's own rotation.
      const p = rotationOf(parent);
      const rotation = normalized(compose(compose(compose(conjugate(p), turn), p), local.rotation));
      return { ...local, translation: inParent(to), rotation };
    }
    case "scale": {
      const offset = sub(position, change.pivot);
      const to = change.axes.reduce(
        (sum, a, k) => add(sum, a, dot(offset, a) * (change.factors[k] as number)),
        change.pivot,
      );
      const scale = local.scale.map((v, k) => v * (change.factors[k] as number)) as unknown as Vec3;
      return { ...local, translation: inParent(to), scale };
    }
  }
}
