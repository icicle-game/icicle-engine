import type { Optional } from "@icicle-engine/types";
import {
  type ComponentOf,
  defineComponent,
  type Entity,
  mat3x4f,
  type Tuple,
  vec3f,
  vec4f,
} from "./component.ts";
import { ChildOf, type Hierarchy } from "./hierarchy.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import {
  opt,
  parallelQuery,
  type Query,
  type QueryData,
  query,
  read,
  type Term,
  write,
} from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { defineSystem, defineSystemSet, hierarchy } from "./system.ts";
import type { ChunkData, Column } from "./world.ts";

export interface GlobalTransform {
  matrix: Tuple<number, 12>;
}

/** World-space affine transform, derived from the Transforms along the Hierarchy. */
export const GlobalTransform: ComponentOf<GlobalTransform> = defineComponent(
  "icicle.GlobalTransform",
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
export interface Transform {
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
  scale: Tuple<number, 3>;
}

export const Transform: ComponentOf<Transform> = defineComponent(
  "icicle.Transform",
  {
    translation: vec3f.animatable(),
    rotation: vec4f.default(identityRotation).animatable("rotation"),
    scale: vec3f.default(unitScale).animatable(),
  },
  { requires: [GlobalTransform] },
);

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

/**
 * The System Set of Pose Modifiers in postUpdate: after propagation, so they see world-space poses.
 * A Pose Modifier that changes Transforms places the affected subtrees again with `placeSubtree`.
 */
export const POSE = "icicle.pose";

const TransformSet = defineSystemSet("icicle.transform");
const PoseSet = defineSystemSet(POSE);

/** Writes a Transform's row-major 3x4 local matrix into `out` at `at`; exact same operations as `local`. */
function writeLocal(
  tx: number,
  ty: number,
  tz: number,
  x: number,
  y: number,
  z: number,
  w: number,
  sx: number,
  sy: number,
  sz: number,
  out: Float32Array | Float64Array,
  at: number,
): void {
  out[at] = (1 - 2 * (y * y + z * z)) * sx;
  out[at + 1] = 2 * (x * y - w * z) * sy;
  out[at + 2] = 2 * (x * z + w * y) * sz;
  out[at + 3] = tx;
  out[at + 4] = 2 * (x * y + w * z) * sx;
  out[at + 5] = (1 - 2 * (x * x + z * z)) * sy;
  out[at + 6] = 2 * (y * z - w * x) * sz;
  out[at + 7] = ty;
  out[at + 8] = 2 * (x * z - w * y) * sx;
  out[at + 9] = 2 * (y * z + w * x) * sy;
  out[at + 10] = (1 - 2 * (x * x + y * y)) * sz;
  out[at + 11] = tz;
}

/** Composes row-major 3x4 `a[aAt..]` with `b[0..12]` directly into `out[outAt..]`. */
function composeInto(
  a: ArrayLike<number>,
  aAt: number,
  b: ArrayLike<number>,
  out: Float32Array,
  outAt: number,
): void {
  const b0 = b[0] as number;
  const b1 = b[1] as number;
  const b2 = b[2] as number;
  const b3 = b[3] as number;
  const b4 = b[4] as number;
  const b5 = b[5] as number;
  const b6 = b[6] as number;
  const b7 = b[7] as number;
  const b8 = b[8] as number;
  const b9 = b[9] as number;
  const b10 = b[10] as number;
  const b11 = b[11] as number;
  for (let r = 0; r < 12; r += 4) {
    const a0 = a[aAt + r] as number;
    const a1 = a[aAt + r + 1] as number;
    const a2 = a[aAt + r + 2] as number;
    const a3 = a[aAt + r + 3] as number;
    out[outAt + r] = a0 * b0 + a1 * b4 + a2 * b8;
    out[outAt + r + 1] = a0 * b1 + a1 * b5 + a2 * b9;
    out[outAt + r + 2] = a0 * b2 + a1 * b6 + a2 * b10;
    out[outAt + r + 3] = a0 * b3 + a1 * b7 + a2 * b11 + a3;
  }
}

// Reused across Steps to avoid per-node allocations when propagating hierarchies.
const ONE_BITS = 0x3f800000; // f32 bits of 1.0, XOR-masked by rotation.w and scale defaults.
const decodeBuf = new ArrayBuffer(16);
const decodeU32 = new Uint32Array(decodeBuf);
const decodeF32 = new Float32Array(decodeBuf);
const scratchLocal = new Float64Array(12);
const rowLoc: { chunk: Optional<ChunkData>; row: number } = { chunk: undefined, row: 0 };
const stackEntities: Entity[] = [];
const stackDirty: boolean[] = [];
const stackParents: number[] = [];
let parentMatrices = new Float32Array(12 * 64);

function ensureParentSlots(slots: number): void {
  if (parentMatrices.length >= slots * 12) return;
  const grown = new Float32Array(Math.max(slots * 2, 64) * 12);
  grown.set(parentMatrices);
  parentMatrices = grown;
}

/** Reads row `row` of `tc` and writes its local matrix into `out[outAt..]`. */
function writeRowLocal(
  tc: Column,
  row: number,
  out: Float32Array | Float64Array,
  outAt: number,
): void {
  const tf = tc.f32;
  const tu = tc.u32;
  const tb = row * tc.stride;
  const tAt = tc.at.translation as number;
  const rAt = tc.at.rotation as number;
  const sAt = tc.at.scale as number;
  decodeU32[0] = (tu[tb + rAt + 3] as number) ^ ONE_BITS;
  decodeU32[1] = (tu[tb + sAt] as number) ^ ONE_BITS;
  decodeU32[2] = (tu[tb + sAt + 1] as number) ^ ONE_BITS;
  decodeU32[3] = (tu[tb + sAt + 2] as number) ^ ONE_BITS;
  writeLocal(
    tf[tb + tAt] as number,
    tf[tb + tAt + 1] as number,
    tf[tb + tAt + 2] as number,
    tf[tb + rAt] as number,
    tf[tb + rAt + 1] as number,
    tf[tb + rAt + 2] as number,
    decodeF32[0] as number,
    decodeF32[1] as number,
    decodeF32[2] as number,
    decodeF32[3] as number,
    out,
    outAt,
  );
}

const rawQuery = <T extends readonly Term[]>(q: Query<T>): QueryData<T> => q as QueryData<T>;

const propagate = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: [TransformSet],
  before: [PoseSet],
  params: {
    candidates: parallelQuery([opt(ChildOf)], {
      with: [Transform, GlobalTransform],
      slicePartitions: 8,
    }),
    // Only `locateRow`/`has` reaches this write Query, so only placed Entities' Chunks count as changed.
    transforms: query([read(Transform), write(GlobalTransform)]),
    nodes: query([read(GlobalTransform)], { with: [Transform] }),
    movedRoots: query([], { without: [ChildOf], changed: [Transform] }),
    movedChildren: query([], { with: [ChildOf], changed: [Transform] }),
    reparented: query([], { changed: [ChildOf] }),
    // An Entity that lost its Transform keeps its GlobalTransform, freshly copied on the move.
    orphaning: query([], { without: [Transform], changed: [GlobalTransform] }),
    hierarchy: hierarchy(),
  },
  run({
    candidates,
    transforms,
    nodes,
    movedRoots,
    movedChildren,
    reparented,
    orphaning,
    hierarchy,
  }) {
    const anyChildDirty = movedChildren.any() || reparented.any() || orphaning.any();
    if (!anyChildDirty && !movedRoots.any()) return;

    const transformsData = rawQuery(transforms);
    const nodesData = rawQuery(nodes);
    let top = 0;
    let parentCount = 0;

    const pushChild = (child: Entity, parentSlot: number, dirty: boolean): void => {
      stackEntities[top] = child;
      stackParents[top] = parentSlot;
      stackDirty[top] = dirty;
      top++;
    };

    const pushChildrenOf = (
      entity: Entity,
      src: ArrayLike<number>,
      srcAt: number,
      dirty: boolean,
    ): void => {
      const slot = parentCount++;
      ensureParentSlots(parentCount);
      const dst = slot * 12;
      for (let k = 0; k < 12; k++) parentMatrices[dst + k] = src[srcAt + k] as number;
      hierarchy.forEachChild(entity, (child) => pushChild(child, slot, dirty));
    };

    // Each Slice owns the disjoint subtrees rooted in its Chunk. Rows written outside it can share
    // a GlobalTransform column, but all Slices stamp that column with the same tick.
    rawQuery(candidates).forEachSlice((chunk, from, to) => {
      if (to <= from) return;
      const entities = chunk.entities;
      const childCol = chunk.column(ChildOf);

      if (!childCol) {
        const rootDirty = movedRoots.has(entities[from] as Entity);
        if (!rootDirty && !anyChildDirty) return;

        const gc = chunk.column(GlobalTransform) as Column;
        const gf = gc.f32;
        const gStride = gc.stride;
        const gAt = gc.at.matrix as number;

        if (rootDirty) {
          // Stamp this Chunk's GlobalTransform column once, then write every row directly in f32.
          transforms.has(entities[from] as Entity);
          const tc = chunk.column(Transform) as Column;
          const tf = tc.f32;
          const tu = tc.u32;
          const tStride = tc.stride;
          const tAt = tc.at.translation as number;
          const rAt = tc.at.rotation as number;
          const sAt = tc.at.scale as number;
          for (let i = from; i < to; i++) {
            const tb = i * tStride;
            const gb = i * gStride + gAt;
            decodeU32[0] = (tu[tb + rAt + 3] as number) ^ ONE_BITS;
            decodeU32[1] = (tu[tb + sAt] as number) ^ ONE_BITS;
            decodeU32[2] = (tu[tb + sAt + 1] as number) ^ ONE_BITS;
            decodeU32[3] = (tu[tb + sAt + 2] as number) ^ ONE_BITS;
            writeLocal(
              tf[tb + tAt] as number,
              tf[tb + tAt + 1] as number,
              tf[tb + tAt + 2] as number,
              tf[tb + rAt] as number,
              tf[tb + rAt + 1] as number,
              tf[tb + rAt + 2] as number,
              decodeF32[0] as number,
              decodeF32[1] as number,
              decodeF32[2] as number,
              decodeF32[3] as number,
              gf,
              gb,
            );
            const entity = entities[i] as Entity;
            if (hierarchy.hasChildren(entity)) pushChildrenOf(entity, gf, gb, true);
          }
        } else {
          for (let i = from; i < to; i++) {
            const entity = entities[i] as Entity;
            if (!hierarchy.hasChildren(entity)) continue;
            pushChildrenOf(entity, gf, i * gStride + gAt, false);
          }
        }
      } else {
        if (!anyChildDirty) return;
        const parentAt = childCol.at.parent as number;
        const cStride = childCol.stride;
        for (let i = from; i < to; i++) {
          const parent = ChildOf.fields.parent.read(childCol, i * cStride + parentAt);
          if (nodes.has(parent)) continue;
          pushChild(entities[i] as Entity, -1, orphaning.has(parent));
        }
      }
    });

    while (top > 0) {
      top--;
      const entity = stackEntities[top] as Entity;
      const parentSlot = stackParents[top] as number;
      const dirty =
        (stackDirty[top] as boolean) || movedChildren.has(entity) || reparented.has(entity);
      const hasKids = hierarchy.hasChildren(entity);
      if (dirty) {
        if (!transformsData.locateRow(entity, rowLoc)) continue;
        const chunk = rowLoc.chunk as ChunkData;
        const row = rowLoc.row;
        const tc = chunk.column(Transform) as Column;
        const gc = chunk.column(GlobalTransform) as Column;
        const gf = gc.f32;
        const gb = row * gc.stride + (gc.at.matrix as number);
        if (parentSlot >= 0) {
          writeRowLocal(tc, row, scratchLocal, 0);
          composeInto(parentMatrices, parentSlot * 12, scratchLocal, gf, gb);
        } else {
          writeRowLocal(tc, row, gf, gb);
        }
        // Compose children with stored f32 values, just as when only the children are dirty.
        if (hasKids) pushChildrenOf(entity, gf, gb, true);
      } else if (hasKids) {
        if (!nodesData.locateRow(entity, rowLoc)) continue;
        const chunk = rowLoc.chunk as ChunkData;
        const gc = chunk.column(GlobalTransform) as Column;
        pushChildrenOf(entity, gc.f32, rowLoc.row * gc.stride + (gc.at.matrix as number), false);
      }
    }
    rowLoc.chunk = undefined;
    stackEntities.length = 0;
    stackDirty.length = 0;
    stackParents.length = 0;
    if (parentMatrices.length > 12 * 1024) parentMatrices = new Float32Array(12 * 64);
  },
});

/** Transform, GlobalTransform, the `icicle.transform` System Set in postUpdate that propagates them, and `icicle.pose`. */
export const TransformPlugin: Plugin = definePlugin({
  name: "icicle.transform",
  register: [GlobalTransform, Transform, TransformSet, PoseSet, propagate],
});
