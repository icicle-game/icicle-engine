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
  type RowLocation,
  read,
  type Slice,
  type Term,
  write,
} from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { defineSystem, defineSystemSet, hierarchy } from "./system.ts";
import type { Chunk, Column } from "./world.ts";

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
    translation: vec3f.animatable().unit("m").label("Position"),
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

/** `a * b` for row-major 3x4 affine matrices. */
function compose(a: readonly number[], b: readonly number[]): number[] {
  const out: number[] = [];
  for (let r = 0; r < 12; r += 4) {
    const [a0, a1, a2, a3] = a.slice(r, r + 4) as Tuple<number, 4>;
    for (let c = 0; c < 4; c++) {
      const sum = a0 * (b[c] as number) + a1 * (b[c + 4] as number) + a2 * (b[c + 8] as number);
      out.push(c === 3 ? sum + a3 : sum);
    }
  }
  return out;
}

/** Places a Transform under its parent, filling omitted fields with the Component's defaults. */
export function globalMatrix(
  {
    rotation: [x, y, z, w] = identityRotation,
    scale: [sx, sy, sz] = unitScale,
    translation: [tx, ty, tz] = [0, 0, 0],
  }: Readonly<Partial<Transform>>,
  parent?: readonly number[],
): Tuple<number, 12> {
  // Plain numbers: an array to hold them costs more than they do.
  const b0 = (1 - 2 * (y * y + z * z)) * sx;
  const b1 = 2 * (x * y - w * z) * sy;
  const b2 = 2 * (x * z + w * y) * sz;
  const b4 = 2 * (x * y + w * z) * sx;
  const b5 = (1 - 2 * (x * x + z * z)) * sy;
  const b6 = 2 * (y * z - w * x) * sz;
  const b8 = 2 * (x * z - w * y) * sx;
  const b9 = 2 * (y * z + w * x) * sy;
  const b10 = (1 - 2 * (x * x + y * y)) * sz;
  if (!parent) return [b0, b1, b2, tx, b4, b5, b6, ty, b8, b9, b10, tz];
  const p0 = parent[0] as number;
  const p1 = parent[1] as number;
  const p2 = parent[2] as number;
  const p4 = parent[4] as number;
  const p5 = parent[5] as number;
  const p6 = parent[6] as number;
  const p8 = parent[8] as number;
  const p9 = parent[9] as number;
  const p10 = parent[10] as number;
  return [
    p0 * b0 + p1 * b4 + p2 * b8,
    p0 * b1 + p1 * b5 + p2 * b9,
    p0 * b2 + p1 * b6 + p2 * b10,
    p0 * tx + p1 * ty + p2 * tz + (parent[3] as number),
    p4 * b0 + p5 * b4 + p6 * b8,
    p4 * b1 + p5 * b5 + p6 * b9,
    p4 * b2 + p5 * b6 + p6 * b10,
    p4 * tx + p5 * ty + p6 * tz + (parent[7] as number),
    p8 * b0 + p9 * b4 + p10 * b8,
    p8 * b1 + p9 * b5 + p10 * b9,
    p8 * b2 + p9 * b6 + p10 * b10,
    p8 * tx + p9 * ty + p10 * tz + (parent[11] as number),
  ];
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
 * The System Set of Pose Modifiers in postUpdate: after propagation, so they see world-space poses.
 * A Pose Modifier that changes Transforms places the affected subtrees again with `placeSubtree`.
 */
export const POSE = "icicle.pose";

const TransformSet = defineSystemSet("icicle.transform");
const PoseSet = defineSystemSet(POSE);

// Reused across Slices, calls and Steps, each of which leaves it empty: placing allocates nothing per node.
const rowLoc: RowLocation = { chunk: undefined, row: 0 };
/** The nodes still to visit, below `top`: their Entities, parents and whether they moved. */
let top = 0;
let stackEntities = new Float64Array(512);
/** The parent's place in `parentMatrices`; -1 - `parentCount` then for a node placed as a root. */
let stackParents = new Int32Array(512);
let stackDirty = new Uint8Array(512);
/** The GlobalTransforms of the parents of the nodes still to visit, the first `parentCount`. */
let parentMatrices = new Float32Array(12 * 512);
let parentCount = 0;
let childrenDirty = false;

function push(entity: Entity, parentSlot: number, dirty: boolean): void {
  if (top === stackEntities.length) {
    const grown = new Float64Array(top * 2);
    grown.set(stackEntities);
    stackEntities = grown;
    const parents = new Int32Array(top * 2);
    parents.set(stackParents);
    stackParents = parents;
    const dirties = new Uint8Array(top * 2);
    dirties.set(stackDirty);
    stackDirty = dirties;
  }
  stackEntities[top] = entity;
  stackParents[top] = parentSlot;
  stackDirty[top] = dirty ? 1 : 0;
  top++;
}

const pushChild = (child: Entity): void => push(child, parentCount - 1, childrenDirty);

function addParent(src: ArrayLike<number>, srcAt: number): void {
  const dst = parentCount++ * 12;
  if (parentMatrices.length < dst + 12) {
    const grown = new Float32Array(dst * 2 + 12);
    grown.set(parentMatrices);
    parentMatrices = grown;
  }
  for (let k = 0; k < 12; k++) parentMatrices[dst + k] = src[srcAt + k] as number;
}

/** Pushes the children of `entity`, whose GlobalTransform is `src[srcAt..]`. */
function pushChildrenOf(
  hierarchy: Hierarchy,
  entity: Entity,
  src: Float32Array,
  srcAt: number,
  dirty: boolean,
): void {
  addParent(src, srcAt);
  childrenDirty = dirty;
  hierarchy.forEachChild(entity, pushChild);
}

/** Takes the next node off the stack; those left were pushed before it, so no parent since added is theirs. */
function pop(): number {
  top--;
  const parent = stackParents[top] as number;
  parentCount = parent < 0 ? -1 - parent : parent + 1;
  return top;
}

/** Empties what a traversal filled. */
function endTraversal(): void {
  top = parentCount = 0;
  rowLoc.chunk = lastChunk = lastTransforms = lastGlobals = undefined;
  if (stackEntities.length > 2 ** 14) {
    stackEntities = new Float64Array(512);
    stackParents = new Int32Array(512);
    stackDirty = new Uint8Array(512);
  }
  if (parentMatrices.length > 12 * 2 ** 12) parentMatrices = new Float32Array(12 * 512);
}

// Columns hold a value XORed with its default, which is 0 but for `rotation.w` and the scales.
const rotationW = Transform.fields.rotation.mask?.[3] ?? 0;
const [scaleX = 0, scaleY = 0, scaleZ = 0] = Transform.fields.scale.mask ?? [];
const maskedBits = new Int32Array(4);
const masked = new Float32Array(maskedBits.buffer);
const {
  translation: TRANSLATION = 0,
  rotation: ROTATION = 0,
  scale: SCALE = 0,
} = Object.fromEntries(
  Object.entries(Transform.layout.offsets).map(([k, bytes]) => [k, bytes / 4]),
);

/**
 * Writes the local matrices of rows [from, to) of a Transform column into a GlobalTransform column.
 * Reads the column in place, as loading each row first costs more than placing it.
 */
function placeRoots(t: Column, g: Column, from: number, to: number): void {
  const { f32, i32, stride } = t;
  const out = g.f32;
  let b = from * stride;
  let at = from * g.stride + (g.at.matrix as number);
  for (let i = from; i < to; i++, b += stride, at += g.stride) {
    maskedBits[0] = (i32[b + ROTATION + 3] as number) ^ rotationW;
    maskedBits[1] = (i32[b + SCALE] as number) ^ scaleX;
    maskedBits[2] = (i32[b + SCALE + 1] as number) ^ scaleY;
    maskedBits[3] = (i32[b + SCALE + 2] as number) ^ scaleZ;
    const x = f32[b + ROTATION] as number;
    const y = f32[b + ROTATION + 1] as number;
    const z = f32[b + ROTATION + 2] as number;
    const w = masked[0] as number;
    const sx = masked[1] as number;
    const sy = masked[2] as number;
    const sz = masked[3] as number;
    out[at] = (1 - 2 * (y * y + z * z)) * sx;
    out[at + 1] = 2 * (x * y - w * z) * sy;
    out[at + 2] = 2 * (x * z + w * y) * sz;
    out[at + 3] = f32[b + TRANSLATION] as number;
    out[at + 4] = 2 * (x * y + w * z) * sx;
    out[at + 5] = (1 - 2 * (x * x + z * z)) * sy;
    out[at + 6] = 2 * (y * z - w * x) * sz;
    out[at + 7] = f32[b + TRANSLATION + 1] as number;
    out[at + 8] = 2 * (x * z - w * y) * sx;
    out[at + 9] = 2 * (y * z + w * x) * sy;
    out[at + 10] = (1 - 2 * (x * x + y * y)) * sz;
    out[at + 11] = f32[b + TRANSLATION + 2] as number;
  }
}

/** Composes row-major 3x4 `parents[p..]` with the local matrix of a row of a Transform column, into `out[at..]`. */
function placeChild(
  t: Column,
  row: number,
  parents: Float32Array,
  p: number,
  out: Float32Array,
  at: number,
): void {
  const { f32, i32 } = t;
  const b = row * t.stride;
  maskedBits[0] = (i32[b + ROTATION + 3] as number) ^ rotationW;
  maskedBits[1] = (i32[b + SCALE] as number) ^ scaleX;
  maskedBits[2] = (i32[b + SCALE + 1] as number) ^ scaleY;
  maskedBits[3] = (i32[b + SCALE + 2] as number) ^ scaleZ;
  const x = f32[b + ROTATION] as number;
  const y = f32[b + ROTATION + 1] as number;
  const z = f32[b + ROTATION + 2] as number;
  const w = masked[0] as number;
  const sx = masked[1] as number;
  const sy = masked[2] as number;
  const sz = masked[3] as number;
  const b0 = (1 - 2 * (y * y + z * z)) * sx;
  const b1 = 2 * (x * y - w * z) * sy;
  const b2 = 2 * (x * z + w * y) * sz;
  const b3 = f32[b + TRANSLATION] as number;
  const b4 = 2 * (x * y + w * z) * sx;
  const b5 = (1 - 2 * (x * x + z * z)) * sy;
  const b6 = 2 * (y * z - w * x) * sz;
  const b7 = f32[b + TRANSLATION + 1] as number;
  const b8 = 2 * (x * z - w * y) * sx;
  const b9 = 2 * (y * z + w * x) * sy;
  const b10 = (1 - 2 * (x * x + y * y)) * sz;
  const b11 = f32[b + TRANSLATION + 2] as number;
  for (let r = 0; r < 12; r += 4) {
    const a0 = parents[p + r] as number;
    const a1 = parents[p + r + 1] as number;
    const a2 = parents[p + r + 2] as number;
    const a3 = parents[p + r + 3] as number;
    out[at + r] = a0 * b0 + a1 * b4 + a2 * b8;
    out[at + r + 1] = a0 * b1 + a1 * b5 + a2 * b9;
    out[at + r + 2] = a0 * b2 + a1 * b6 + a2 * b10;
    out[at + r + 3] = a0 * b3 + a1 * b7 + a2 * b11 + a3;
  }
}

/** A Query that reads Transforms and writes GlobalTransforms, as `placeSubtree` uses it. */
export type PlacedNodes = Pick<
  Query<readonly [Term<typeof Transform, "read" | "write">, Term<typeof GlobalTransform, "write">]>,
  "locate"
>;

// The Chunk of the last node placed: a node's children are often in it too.
let lastChunk: Optional<Chunk>;
let lastTransforms: Optional<Column>;
let lastGlobals: Optional<Column>;

/** Places one node under its parent and pushes its children; does nothing unless `nodes` matches it. */
function placeNode(
  entity: Entity,
  parentSlot: number,
  nodes: PlacedNodes,
  hierarchy: Hierarchy,
): void {
  if (!nodes.locate(entity, rowLoc)) return;
  const chunk = rowLoc.chunk as Chunk;
  if (chunk !== lastChunk) {
    lastChunk = chunk;
    lastTransforms = chunk.column(Transform);
    lastGlobals = chunk.column(GlobalTransform);
  }
  const transforms = lastTransforms as Column;
  const globals = lastGlobals as Column;
  const { row } = rowLoc;
  const out = globals.f32;
  const at = row * globals.stride + (globals.at.matrix as number);
  if (parentSlot >= 0) {
    placeChild(transforms, row, parentMatrices, parentSlot * 12, out, at);
  } else placeRoots(transforms, globals, row, row + 1);
  // Children compose with the stored f32 values, just as when only the children are dirty.
  if (hierarchy.hasChildren(entity)) pushChildrenOf(hierarchy, entity, out, at, true);
}

/**
 * Recomputes the GlobalTransforms of `e` and its descendants from their Transforms, under the
 * parent's GlobalTransform matrix; for Systems that change Transforms after propagation.
 */
export function placeSubtree(
  e: Entity,
  nodes: PlacedNodes,
  hierarchy: Hierarchy,
  parent?: ArrayLike<number>,
): void {
  // What a traversal that threw left.
  top = parentCount = 0;
  if (parent) addParent(parent, 0);
  push(e, parent ? 0 : -1, true);
  while (top > 0) {
    const i = pop();
    placeNode(stackEntities[i] as Entity, stackParents[i] as number, nodes, hierarchy);
  }
  endTraversal();
}

const propagation = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: [TransformSet],
  before: [PoseSet],
  params: {
    candidates: parallelQuery([opt(ChildOf)], {
      with: [Transform, GlobalTransform],
      slicePartitions: 32,
    }),
    // Only `locate`/`has` reaches this write Query, so only placed Entities' Chunks count as changed.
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

    // What a traversal that threw left.
    top = parentCount = 0;

    // Each Slice owns the disjoint subtrees rooted in its Chunk. Rows written outside it can share
    // a GlobalTransform column, but all Slices stamp that column with the same tick.
    candidates.forEachChunk((chunk, from, to) => {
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
          // Stamp this Chunk's GlobalTransform column once, then write every row in place.
          transforms.has(entities[from] as Entity);
          placeRoots(chunk.column(Transform) as Column, gc, from, to);
          for (let i = from; i < to; i++) {
            const entity = entities[i] as Entity;
            if (hierarchy.hasChildren(entity)) {
              pushChildrenOf(hierarchy, entity, gf, i * gStride + gAt, true);
            }
          }
        } else {
          for (let i = from; i < to; i++) {
            const entity = entities[i] as Entity;
            if (!hierarchy.hasChildren(entity)) continue;
            pushChildrenOf(hierarchy, entity, gf, i * gStride + gAt, false);
          }
        }
      } else {
        if (!anyChildDirty) return;
        const parentAt = childCol.at.parent as number;
        const cStride = childCol.stride;
        for (let i = from; i < to; i++) {
          const parent = ChildOf.fields.parent.read(childCol, i * cStride + parentAt);
          if (nodes.has(parent)) continue;
          push(entities[i] as Entity, -1 - parentCount, orphaning.has(parent));
        }
      }
    });

    while (top > 0) {
      const i = pop();
      const entity = stackEntities[i] as Entity;
      const parentSlot = stackParents[i] as number;
      const dirty = stackDirty[i] !== 0 || movedChildren.has(entity) || reparented.has(entity);
      if (dirty) placeNode(entity, parentSlot, transforms, hierarchy);
      else if (hierarchy.hasChildren(entity) && nodes.locate(entity, rowLoc)) {
        const gc = (rowLoc.chunk as Chunk).column(GlobalTransform) as Column;
        const gb = rowLoc.row * gc.stride + (gc.at.matrix as number);
        pushChildrenOf(hierarchy, entity, gc.f32, gb, false);
      }
    }
    endTraversal();
  },
});

/** Words of `Runs` and `Piece` in native/ecs.cpp. */
const RUNS = 16;
const ANY = 7;
const PLACED = 8;
const PIECE = 4;

const propagate = Object.assign(propagation, {
  runSlices(
    params: Parameters<typeof propagation.run>[0],
    slices: readonly Slice[],
    from: number,
    to: number,
  ): void {
    const { candidates, movedRoots, movedChildren, reparented, orphaning } = params;
    const any = movedChildren.any() || reparented.any() || orphaning.any();
    if (!any && !movedRoots.any()) return;
    const sliced = candidates as unknown as QueryData;
    const { world } = sliced;
    const { kernels } = world;
    const runOne = (i: number): void => {
      sliced.only = slices[i];
      propagation.run(params);
    };
    if (!kernels) {
      for (let i = from; i < to; i++) runOne(i);
      return;
    }
    const { scratch } = kernels;
    const ran = (at: number, q: unknown): void => {
      const { lastRun } = q as QueryData;
      scratch[at] = lastRun === undefined ? 0 : 1;
      scratch[at + 1] = lastRun ?? 0;
    };
    scratch[0] = world.tick;
    ran(1, movedRoots);
    ran(3, movedChildren);
    ran(5, reparented);
    scratch[ANY] = any ? 1 : 0;
    scratch[PLACED] = 0;
    const room = Math.floor((scratch.length - RUNS) / PIECE);
    for (let at = from; at < to; ) {
      const count = Math.min(room, to - at);
      for (let i = 0; i < count; i++) {
        const slice = slices[at + i] as Slice;
        const to = RUNS + i * PIECE;
        scratch[to] = slice[1].id;
        scratch[to + 1] = slice[0].id;
        scratch[to + 2] = slice[2];
        scratch[to + 3] = slice[3];
      }
      for (let i = 0; i < count; i++) {
        const { scratchAt, stack, depth } = kernels;
        i = kernels.place(scratchAt + RUNS * 4, i, count, scratchAt, stack, depth);
        if (i === count) break;
        runOne(at + i);
      }
      at += count;
    }
    if (scratch[PLACED]) world.stamps(GlobalTransform).count++;
    sliced.only = undefined;
  },
});

/** Transform, GlobalTransform, the `icicle.transform` System Set in postUpdate that propagates them, and `icicle.pose`. */
export const TransformPlugin: Plugin = definePlugin({
  name: "icicle.transform",
  register: [GlobalTransform, Transform, TransformSet, PoseSet, propagate],
});
