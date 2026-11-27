import type { Optional } from "@icicle-engine/types";
import {
  animatable,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  type Entity,
  type Field,
  mat3x4f,
  type Tuple,
  vec3f,
  vec4f,
  zeroReadsAs,
} from "./component.ts";
import { ChildOf, type Hierarchy } from "./hierarchy.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { opt, query, read, write } from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { hierarchy, type System, SystemSetKind, system } from "./system.ts";

/** World-space affine transform, derived from the Transforms along the Hierarchy. */
export const GlobalTransform: Component<{ readonly matrix: Field<Tuple<number, 12>> }> = component(
  "icicle.GlobalTransform",
  1,
  // Row-major 3x4: three rows of [x y z | translation].
  { matrix: mat3x4f },
  { derived: true },
);

const identityRotation: Tuple<number, 4> = [0, 0, 0, 1];
const unitScale: Tuple<number, 3> = [1, 1, 1];

/**
 * Translation, rotation and scale relative to the parent Entity, in meters; 2D and 3D alike.
 * `rotation` is a unit quaternion `[x, y, z, w]`. With no value it is the identity.
 */
export const Transform: Component<{
  readonly translation: Field<Tuple<number, 3>>;
  readonly rotation: Field<Tuple<number, 4>>;
  readonly scale: Field<Tuple<number, 3>>;
}> = component(
  "icicle.Transform",
  1,
  {
    translation: animatable(vec3f),
    rotation: animatable(zeroReadsAs(vec4f, identityRotation), "rotation"),
    scale: animatable(zeroReadsAs(vec3f, unitScale)),
  },
  { requires: [GlobalTransform] },
);
export type Transform = ComponentValue<typeof Transform>;

/** Composes unit quaternions, applying `b` followed by `a`. */
export function multiplyRotations(
  [ax, ay, az, aw]: Readonly<Transform["rotation"]>,
  [bx, by, bz, bw]: Readonly<Transform["rotation"]>,
): Transform["rotation"] {
  return [
    aw * bx + ax * bw + ay * bz - az * by,
    aw * by - ax * bz + ay * bw + az * bx,
    aw * bz + ax * by - ay * bx + az * bw,
    aw * bw - ax * bx - ay * by - az * bz,
  ];
}

/** A Transform in the XY plane: `angle` is radians about Z, and z stays 0. */
export function transform2d(x: number, y: number, angle = 0, sx = 1, sy = 1): Transform {
  return {
    translation: [x, y, 0],
    rotation: [0, 0, Math.sin(angle / 2), Math.cos(angle / 2)],
    scale: [sx, sy, 1],
  };
}

/** The rotation about Z in radians, in [-π, π]; meaningful when the rotation is about Z only. */
export function angle2d(t: Readonly<Pick<Transform, "rotation">>): number {
  const [, , z, w] = t.rotation;
  // q and -q are the same rotation; taking w >= 0 keeps the result within [-π, π].
  return w < 0 ? 2 * Math.atan2(-z, -w) : 2 * Math.atan2(z, w);
}

/** Row-major 3x4 matrix of scale, then rotation, then translation; only + - *, so every host gets the same bits. */
function local({
  rotation: [x, y, z, w] = identityRotation,
  scale: [sx, sy, sz] = unitScale,
  translation: [tx, ty, tz] = [0, 0, 0],
}: Readonly<Partial<Transform>>): number[] {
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

/** `a * b` for row-major 3x4 affine matrices. */
function compose(a: readonly number[], b: readonly number[]): number[] {
  const m: number[] = [];
  for (let r = 0; r < 12; r += 4) {
    const [a0, a1, a2, a3] = a.slice(r, r + 4) as [number, number, number, number];
    for (let c = 0; c < 4; c++) {
      m.push(a0 * (b[c] as number) + a1 * (b[4 + c] as number) + a2 * (b[8 + c] as number));
    }
    m[r + 3] = (m[r + 3] as number) + a3;
  }
  return m;
}

/** Places a Transform under its parent, filling omitted fields with the Component's defaults. */
export function globalMatrix(
  t: Readonly<Partial<Transform>>,
  parent?: readonly number[],
): Tuple<number, 12> {
  return (parent ? compose(parent, local(t)) : local(t)) as Tuple<number, 12>;
}

/** The determinant of a 3x4 matrix's 3x3 part. */
const det3 = (m: readonly number[]): number =>
  (m[0] as number) * ((m[5] as number) * (m[10] as number) - (m[6] as number) * (m[9] as number)) -
  (m[1] as number) * ((m[4] as number) * (m[10] as number) - (m[6] as number) * (m[8] as number)) +
  (m[2] as number) * ((m[4] as number) * (m[9] as number) - (m[5] as number) * (m[8] as number));

/**
 * The Transform that puts an Entity at world matrix `world` under a parent at world matrix
 * `parent`; undefined when `parent` cannot be inverted or the result has a zero scale. Shear is
 * dropped, as a Transform has none; a mirroring matrix gets a negative x scale.
 */
export function transformUnder(
  world: readonly number[],
  parent?: readonly number[],
): Optional<Transform> {
  let m = world;
  if (parent) {
    const d = det3(parent);
    if (!(Math.abs(d) >= 1e-12)) return undefined;
    const [a, b, c, tx, e, f, g, ty, h, i, j, tz] = parent as Tuple<number, 12>;
    // Inverse of the 3x3 part by cofactors; the translation goes back through it.
    const r = [
      (f * j - g * i) / d,
      (c * i - b * j) / d,
      (b * g - c * f) / d,
      (g * h - e * j) / d,
      (a * j - c * h) / d,
      (c * e - a * g) / d,
      (e * i - f * h) / d,
      (b * h - a * i) / d,
      (a * f - b * e) / d,
    ] as Tuple<number, 9>;
    const inverse = [0, 1, 2].flatMap((row) => {
      const [x, y, z] = r.slice(row * 3, row * 3 + 3) as [number, number, number];
      return [x, y, z, -(x * tx + y * ty + z * tz)];
    });
    m = compose(inverse, world);
  }
  const d = det3(m);
  if (!(Math.abs(d) >= 1e-12)) return undefined;
  const column = (k: number) => [m[k], m[4 + k], m[8 + k]] as [number, number, number];
  const scale = [0, 1, 2].map((k) => Math.hypot(...column(k))) as Tuple<number, 3>;
  if (d < 0) scale[0] = -scale[0];
  const [[r00, r10, r20], [r01, r11, r21], [r02, r12, r22]] = scale.map((s, k) =>
    column(k).map((v) => v / s),
  ) as Tuple<Tuple<number, 3>, 3>;
  // Shepperd: divide by the largest of 4w², 4x², 4y², 4z², so the square root stays well away from 0.
  let q: [number, number, number, number];
  const trace = r00 + r11 + r22;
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
  // Without shear the columns are orthonormal and q is a unit already; with it, renormalize.
  const n = Math.hypot(...q) * (q[3] < 0 ? -1 : 1);
  return {
    translation: [m[3], m[7], m[11]] as Tuple<number, 3>,
    rotation: q.map((v) => v / n) as Tuple<number, 4>,
    scale,
  };
}

/**
 * Recomputes the GlobalTransforms of `e` and its descendants from their Transforms, under the
 * parent's GlobalTransform matrix; for Systems that change Transforms after propagation.
 */
export function placeSubtree(
  e: Entity,
  nodes: {
    get(e: Entity): Optional<readonly [Readonly<Transform>, { matrix: Tuple<number, 12> }]>;
  },
  hierarchy: Hierarchy,
  parent?: readonly number[],
): void {
  const stack = [{ entity: e, parent }];
  while (stack.length > 0) {
    const next = stack.pop() as (typeof stack)[number];
    const row = nodes.get(next.entity);
    if (!row) continue;
    row[1].matrix = globalMatrix(row[0], next.parent);
    // Children compose with the stored f32 matrix, as propagation does.
    const matrix = row[1].matrix;
    for (const entity of hierarchy.children(next.entity)) stack.push({ entity, parent: matrix });
  }
}

const propagate: System = system(
  "icicle.transform.propagate",
  {
    candidates: query([opt(ChildOf)], { with: [Transform, GlobalTransform] }),
    // Only `get` reaches this write Query, so only the Chunks of placed Entities count as changed.
    transforms: query([read(Transform), write(GlobalTransform)]),
    nodes: query([read(GlobalTransform)], { with: [Transform] }),
    moved: query([], { changed: [Transform] }),
    reparented: query([], { changed: [ChildOf] }),
    // An Entity that lost its Transform keeps its GlobalTransform, freshly copied on the move.
    orphaning: query([], { without: [Transform], changed: [GlobalTransform] }),
    hierarchy: hierarchy(),
  },
  ({ candidates, transforms, nodes, moved, reparented, orphaning, hierarchy }) => {
    if ([moved, reparented, orphaning].every((q) => q.chunks()[Symbol.iterator]().next().done))
      return;

    // Each Slice owns the disjoint subtrees rooted in its Chunk. Rows written outside it can share
    // a GlobalTransform column, but all Slices stamp that column with the same tick.
    const stack: { entity: Entity; parent?: readonly number[]; dirty: boolean }[] = [];
    candidates.forEach((childOf, root) => {
      const parent = childOf?.parent;
      if (parent !== undefined && nodes.get(parent)) return;
      stack.push({ entity: root, dirty: parent !== undefined && !!orphaning.get(parent) });
      while (stack.length > 0) {
        const next = stack.pop() as (typeof stack)[number];
        const dirty =
          next.dirty ||
          moved.get(next.entity) !== undefined ||
          reparented.get(next.entity) !== undefined;
        const children = hierarchy.children(next.entity);
        let matrix: readonly number[];
        if (dirty) {
          const row = transforms.get(next.entity);
          if (!row) continue;
          const [t, g] = row;
          g.matrix = globalMatrix(t, next.parent);
          // Compose children with stored f32 values, just as when only the children are dirty.
          matrix = g.matrix;
        } else {
          if (children.length === 0) continue;
          const row = nodes.get(next.entity);
          if (!row) continue;
          matrix = row[0].matrix;
        }
        for (const entity of children) stack.push({ entity, parent: matrix, dirty });
      }
    });
  },
  { parallel: "candidates", slicePartitions: 8 },
);

/**
 * The System Set of Pose Modifiers in postUpdate: after propagation, so they see world-space poses.
 * A Pose Modifier that changes Transforms places the affected subtrees again with `placeSubtree`.
 */
export const POSE = "icicle.pose";

/** Transform, GlobalTransform, the `icicle.transform` System Set in postUpdate that propagates them, and `icicle.pose`. */
export const TransformPlugin: Plugin = definePlugin({
  name: "icicle.transform",
  build(app) {
    app
      .add(ComponentKind, GlobalTransform)
      .add(ComponentKind, Transform)
      .add(SystemSetKind, { id: "icicle.transform" })
      .add(SystemSetKind, { id: POSE })
      .addSystems(PostUpdate, [propagate], { in: ["icicle.transform"], before: [POSE] });
  },
});
