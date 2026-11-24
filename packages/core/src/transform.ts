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

/**
 * Recomputes the GlobalTransforms of `e` and its descendants from their Transforms, under the
 * parent's GlobalTransform matrix; for Systems that change Transforms after propagation.
 */
export function placeSubtree(
  e: Entity,
  nodes: {
    get(e: Entity): readonly [Readonly<Transform>, { matrix: Tuple<number, 12> }] | undefined;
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
