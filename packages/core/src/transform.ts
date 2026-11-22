import {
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
} from "./component.ts";
import { ChildOf, Hierarchy } from "./hierarchy.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { opt, query, read, write } from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { res, type System, SystemSetKind, system } from "./system.ts";

const bits = new Float32Array(1);
const asU32 = new Uint32Array(bits.buffer);

/**
 * An f32 vector whose all-zero words read as `fallback`: each word holds the value's bits XOR
 * the fallback's, so every value, including zero, round-trips exactly.
 */
function zeroReadsAs<V extends number[]>(base: Field<V>, fallback: V): Field<V> {
  const masks = fallback.map((v) => {
    bits[0] = v;
    return asU32[0] as number;
  });
  return {
    align: base.align,
    size: base.size,
    json: { ...base.json, default: fallback },
    of: base.of,
    write: (words, at, value) => {
      masks.forEach((mask, i) => {
        words.f32[at + i] = value[i] as number;
        words.u32[at + i] = (words.u32[at + i] as number) ^ mask;
      });
    },
    read: (words, at) =>
      masks.map((mask, i) => {
        asU32[0] = (words.u32[at + i] as number) ^ mask;
        return bits[0] as number;
      }) as V,
  };
}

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
    translation: vec3f,
    rotation: zeroReadsAs(vec4f, [0, 0, 0, 1]),
    scale: zeroReadsAs(vec3f, [1, 1, 1]),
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

const propagate: System = system(
  "icicle.transform.propagate",
  {
    transforms: query([read(Transform), write(GlobalTransform), opt(ChildOf)]),
    hierarchy: res(Hierarchy),
  },
  ({ transforms, hierarchy }) => {
    // Children compose with the parent's stored f32 matrix, so a subtree recomputed later agrees.
    const place = (e: Entity, parent?: readonly number[]): void => {
      const row = transforms.get(e);
      if (!row) return;
      const [t, g] = row;
      g.matrix = (parent ? compose(parent, local(t)) : local(t)) as Tuple<number, 12>;
      const matrix = g.matrix;
      for (const child of hierarchy.children(e)) place(child, matrix);
    };
    // A root has no parent with a Transform.
    transforms.forEach((_, __, childOf, e) => {
      if (!(childOf && transforms.get(childOf.parent))) place(e);
    });
  },
);

/** Transform, GlobalTransform, and the `icicle.transform` System Set in postUpdate that propagates them. */
export const TransformPlugin: Plugin = definePlugin({
  name: "icicle.transform",
  build(app) {
    app
      .add(ComponentKind, GlobalTransform)
      .add(ComponentKind, Transform)
      .add(SystemSetKind, { id: "icicle.transform" })
      .addSystems(PostUpdate, [propagate], { in: ["icicle.transform"] });
  },
});
