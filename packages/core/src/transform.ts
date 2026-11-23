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
    rotation: animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"),
    scale: animatable(zeroReadsAs(vec3f, [1, 1, 1])),
  },
  { requires: [GlobalTransform] },
);
export type Transform = ComponentValue<typeof Transform>;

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
function local(t: Readonly<Transform>): number[] {
  const [x, y, z, w] = t.rotation;
  const [sx, sy, sz] = t.scale;
  const [tx, ty, tz] = t.translation;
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

/** The GlobalTransform matrix of a Transform under a parent's GlobalTransform matrix, or of a root's without one. */
export function globalMatrix(
  t: Readonly<Transform>,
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
  const row = nodes.get(e);
  if (!row) return;
  row[1].matrix = globalMatrix(row[0], parent);
  // Children compose with the stored f32 matrix, as propagation does.
  const matrix = row[1].matrix;
  for (const child of hierarchy.children(e)) placeSubtree(child, nodes, hierarchy, matrix);
}

const propagate: System = system(
  "icicle.transform.propagate",
  {
    // Only `get` reaches this write Query, so only the Chunks of placed Entities count as changed.
    transforms: query([read(Transform), write(GlobalTransform)]),
    nodes: query([read(GlobalTransform), opt(ChildOf)], { with: [Transform] }),
    moved: query([read(Transform)], { changed: [Transform] }),
    reparented: query([read(ChildOf)], { with: [Transform], changed: [ChildOf] }),
    // An Entity that lost its Transform keeps its GlobalTransform, freshly copied on the move.
    orphaning: query([read(GlobalTransform)], { without: [Transform], changed: [GlobalTransform] }),
    hierarchy: hierarchy(),
  },
  ({ transforms, nodes, moved, reparented, orphaning, hierarchy }) => {
    // Children compose with the parent's stored f32 matrix, so a subtree recomputed later agrees.
    const place = (e: Entity, parent?: readonly number[]): void => {
      const stack = [{ entity: e, parent }];
      while (stack.length > 0) {
        const next = stack.pop() as (typeof stack)[number];
        const row = transforms.get(next.entity);
        if (!row) continue;
        const [t, g] = row;
        g.matrix = globalMatrix(t, next.parent);
        const matrix = g.matrix;
        for (const child of hierarchy.children(next.entity)) {
          stack.push({ entity: child, parent: matrix });
        }
      }
    };
    // The parent when it has a Transform; otherwise e is a root.
    const parentOf = (e: Entity): Entity | undefined => {
      const parent = nodes.get(e)?.[1]?.parent;
      return parent !== undefined && nodes.get(parent) ? parent : undefined;
    };
    const dirty = new Set<Entity>();
    for (const q of [moved, reparented]) {
      for (const chunk of q.chunks()) {
        for (let i = 0; i < chunk.length; i++) dirty.add(chunk.entities[i] as Entity);
      }
    }
    for (const chunk of orphaning.chunks()) {
      for (let i = 0; i < chunk.length; i++) {
        for (const child of hierarchy.children(chunk.entities[i] as Entity)) dirty.add(child);
      }
    }
    // Place each subtree once, from its topmost dirty Entity.
    for (const e of dirty) {
      const parent = parentOf(e);
      let a = parent;
      while (a !== undefined && !dirty.has(a)) a = parentOf(a);
      if (a === undefined)
        place(e, parent === undefined ? undefined : nodes.get(parent)?.[0].matrix);
    }
  },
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
