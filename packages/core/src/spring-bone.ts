import type { Optional } from "@icicle-engine/types";
import {
  type ComponentOf,
  defineComponent,
  type Entity,
  entity,
  enumOf,
  f32,
  type Tuple,
  u32,
  vec3f,
  vec4f,
  type Words,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import {
  parallelQuery,
  type Query,
  query,
  type RowLocation,
  type RowWords,
  read,
  type Term,
  write,
} from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { defineSystem, hierarchy, logger, type PlacedSystem, res } from "./system.ts";
import { Time } from "./time.ts";
import {
  GlobalTransform,
  globalMatrix,
  multiplyRotations,
  POSE,
  placeSubtree,
  Transform,
} from "./transform.ts";
import type { Chunk } from "./world.ts";

type Vec3 = Tuple<number, 3>;
type Mat = Readonly<Tuple<number, 12>>;
type ChainStatus = "active" | "duplicate" | "nested" | "invalid";

export interface SpringJoint {
  next: Entity;
  stiffness: number;
  gravityPower: number;
  gravityDir: Vec3;
  dragForce: number;
  hitRadius: number;
  tail: Vec3;
  prevTail: Vec3;
  rest: Tuple<number, 4>;
}

/**
 * A Joint of a Spring Bone chain, swung toward `next`, the descendant that is its tail. `tail` and
 * `prevTail` are where the tail is and was, in the chain's center space; `rest` is the local rotation
 * the Joint swings from. A `rest` of zeros starts the Joint over from its current pose.
 */
export const SpringJoint: ComponentOf<SpringJoint> = defineComponent("icicle.vrm.SpringJoint", {
  next: entity,
  stiffness: f32,
  gravityPower: f32,
  gravityDir: vec3f.default([0, -1, 0]),
  dragForce: f32,
  hitRadius: f32,
  tail: vec3f,
  prevTail: vec3f,
  rest: vec4f,
});

export interface SpringChain {
  root: Entity;
  model: Entity;
  space: "world" | "center";
  center: Entity;
  colliderGroups: number;
  status: ChainStatus;
}

/**
 * A Spring Bone chain: its Joints from `root` along each Joint's `next`. It collides with the
 * colliders of its `model` in any of its `colliderGroups` bits, and simulates in world space or,
 * so that moving `center` does not swing it, in `center`'s space. Spring Bone sets `status`: a
 * chain with a Joint of an earlier chain, or under one, is disabled. An invalid chain stops at
 * its first target outside the Joint's subtree.
 */
export const SpringChain: ComponentOf<SpringChain> = defineComponent("icicle.vrm.SpringChain", {
  root: entity,
  model: entity,
  space: enumOf("world", "center"),
  center: entity,
  colliderGroups: u32,
  status: enumOf("active", "duplicate", "nested", "invalid"),
});

export interface SpringColliderWorld {
  from: Vec3;
  to: Vec3;
  radius: number;
}

/** Where a collider is this Step, in world space: a sphere at `from`, or a capsule from `from` to `to`. */
export const SpringColliderWorld: ComponentOf<SpringColliderWorld> = defineComponent(
  "icicle.vrm.SpringColliderWorld",
  { from: vec3f, to: vec3f, radius: f32 },
  { derived: true },
);

export interface SpringCollider {
  model: Entity;
  groups: number;
  shape: "sphere" | "capsule";
  offset: Vec3;
  tail: Vec3;
  radius: number;
}

/** A Spring Bone collider of `model` in the `groups` bits, placed in its Entity's space. */
export const SpringCollider: ComponentOf<SpringCollider> = defineComponent(
  "icicle.vrm.SpringCollider",
  {
    model: entity,
    groups: u32,
    shape: enumOf("sphere", "capsule"),
    offset: vec3f,
    tail: vec3f,
    radius: f32,
  },
  { requires: [SpringColliderWorld] },
);

const apply = (m: Mat, [x, y, z]: Readonly<Vec3>): Vec3 => {
  const [a, b, c, tx, d, e, f, ty, g, h, i, tz] = m;
  return [a * x + b * y + c * z + tx, d * x + e * y + f * z + ty, g * x + h * y + i * z + tz];
};
// shortcut: inverting by the transpose assumes rotation and uniform scale; non-uniform scale on a chain skews its swing.
const applyInverse = (m: Mat, p: Readonly<Vec3>): Vec3 => {
  const [a, b, c, tx, d, e, f, ty, g, h, i, tz] = m;
  const [x, y, z] = [p[0] - tx, p[1] - ty, p[2] - tz];
  const s = a * a + d * d + g * g;
  return [(a * x + d * y + g * z) / s, (b * x + e * y + h * z) / s, (c * x + f * y + i * z) / s];
};
const add = (a: Readonly<Vec3>, b: Readonly<Vec3>): Vec3 => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const sub = (a: Readonly<Vec3>, b: Readonly<Vec3>): Vec3 => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const dot = (a: Readonly<Vec3>, b: Readonly<Vec3>) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const scaled = (a: Readonly<Vec3>, s: number): Vec3 => [a[0] * s, a[1] * s, a[2] * s];
const length = (a: Readonly<Vec3>) => Math.hypot(a[0], a[1], a[2]);
const normalized = (a: Readonly<Vec3>): Vec3 => scaled(a, 1 / (length(a) || 1));

/** The rotation taking unit vector `a` onto unit vector `b`. */
function fromTo(a: Vec3, b: Vec3): Tuple<number, 4> {
  const d = dot(a, b);
  if (d < -1 + 1e-9) {
    // Opposite: half a turn about any axis perpendicular to `a`.
    const [x, y, z] = normalized(Math.abs(a[0]) < 0.9 ? [0, a[2], -a[1]] : [a[2], 0, -a[0]]);
    return [x, y, z, 0];
  }
  const [x, y, z, w] = [
    a[1] * b[2] - a[2] * b[1],
    a[2] * b[0] - a[0] * b[2],
    a[0] * b[1] - a[1] * b[0],
    1 + d,
  ];
  const n = Math.hypot(x, y, z, w);
  return [x / n, y / n, z / n, w / n];
}

const vec3At = ({ f32 }: Words, at: number): Vec3 => [
  f32[at] as number,
  f32[at + 1] as number,
  f32[at + 2] as number,
];
const vec4At = ({ f32 }: Words, at: number): Tuple<number, 4> => [
  f32[at] as number,
  f32[at + 1] as number,
  f32[at + 2] as number,
  f32[at + 3] as number,
];
const transformOf = (t: RowWords<typeof Transform>): Transform => ({
  translation: vec3At(t, t.at.translation),
  rotation: vec4At(t, t.at.rotation),
  scale: vec3At(t, t.at.scale),
});

type Joints = Pick<Query<readonly [Term<typeof SpringJoint>]>, "locate" | "row">;
type Parents = Pick<Query<readonly [Term<typeof ChildOf>]>, "locate" | "row">;
/** Reused by every locate here. */
const loc: RowLocation = { chunk: undefined, row: 0 };

function parentOf(e: Entity, parents: Parents): Optional<Entity> {
  if (!parents.locate(e, loc)) return undefined;
  const row = parents.row(ChildOf);
  row.load(loc.chunk as Chunk, loc.row);
  return entity.read(row, row.at.parent);
}

/** A chain's segments from `root`, with the intermediate Entities in parent-to-child order. */
function segmentsOf(root: Entity, joints: Joints, parents: Parents) {
  const segments: { head: Entity; tail: Entity; between: Entity[] }[] = [];
  const joint = joints.row(SpringJoint);
  for (let head = root; ; ) {
    if (!joints.locate(head, loc)) return { segments };
    joint.load(loc.chunk as Chunk, loc.row);
    const tail = entity.read(joint, joint.at.next);
    const between: Entity[] = [];
    for (let node = parentOf(tail, parents); node !== head; node = parentOf(node, parents)) {
      if (node === undefined) return { segments, invalid: { joint: head, target: tail } };
      between.push(node);
    }
    segments.push({ head, tail, between: between.reverse() });
    head = tail;
  }
}

/** Snapshots the colliders in world space and disables chains that would write another chain's Joints. */
const prepare = defineSystem({
  id: "icicle.vrm.springBone.prepare",
  on: PostUpdate,
  in: [POSE],
  after: ["icicle.vrm.lookAt"],
  edit: "skip",
  params: {
    colliders: query([read(SpringCollider), read(GlobalTransform), write(SpringColliderWorld)]),
    chains: query([write(SpringChain)]),
    joints: query([read(SpringJoint)]),
    parents: query([read(ChildOf)]),
    log: logger(),
  },
  run({ colliders, chains, joints, parents, log }) {
    colliders.forEach((c, { matrix: m }, shape) => {
      shape.from = apply(m, c.offset);
      shape.to = c.shape === "capsule" ? apply(m, c.tail) : shape.from;
      shape.radius = c.radius * Math.hypot(m[0], m[4], m[8]);
    });
    const owner = new Map<Entity, Entity>();
    const found: {
      e: Entity;
      root: Entity;
      joint?: Entity;
      target?: Entity;
      status: ChainStatus;
    }[] = [];
    chains.forEach(({ root }, e) => {
      const { segments, invalid } = segmentsOf(root, joints, parents);
      const joint = segments.find(({ head }) => owner.has(head))?.head;
      if (joint !== undefined) found.push({ e, root, joint, status: "duplicate" });
      else {
        for (const { head } of segments) owner.set(head, e);
        found.push({ e, root, ...invalid, status: invalid ? "invalid" : "active" });
      }
    });
    // Chains run in parallel, so one under another chain's Joints would race it for its pose.
    for (const f of found) {
      if (f.status === "duplicate") continue;
      for (let a = parentOf(f.root, parents); a !== undefined; a = parentOf(a, parents)) {
        const other = owner.get(a);
        if (other !== undefined && other !== f.e) {
          Object.assign(f, { joint: a, status: "nested" });
          break;
        }
      }
    }
    for (const { e, joint, target, status } of found) {
      const row = chains.get(e)?.[0];
      if (!row || row.status === status) continue;
      row.status = status;
      if (joint === undefined) continue;
      if (status === "invalid" && target !== undefined) {
        log.warn(
          `Spring chain ${e} stops at Joint ${joint} because target ${target} is outside its subtree.`,
          { chain: e, joint, target },
        );
        continue;
      }
      const other = owner.get(joint) as Entity;
      log.warn(
        status === "duplicate"
          ? `Spring chain ${e} shares Joint ${joint} with chain ${other}; it is disabled.`
          : `Spring chain ${e} starts under Joint ${joint} of chain ${other}; it is disabled.`,
        { chain: e, joint, other },
      );
    }
  },
});

/** Swings each active chain's Joints toward their tails in substeps of at most 1/60 s, a chain per Slice. */
const springBone = defineSystem({
  id: "icicle.vrm.springBone",
  on: PostUpdate,
  in: [POSE],
  after: [prepare],
  edit: "skip",
  params: {
    chains: parallelQuery([read(SpringChain)]),
    joints: query([write(SpringJoint)]),
    nodes: query([write(Transform), write(GlobalTransform)]),
    globals: query([read(GlobalTransform)]),
    colliders: query([read(SpringCollider), read(SpringColliderWorld)]),
    parents: query([read(ChildOf)]),
    hierarchy: hierarchy(),
    time: res(Time),
  },
  run({ chains, joints, nodes, globals, colliders, parents, hierarchy, time }) {
    // Time.dt is an f32, so 1/20 s reads a hair over 3/60 s.
    const n = Math.ceil(time.dt * 60 - 1e-3);
    if (!(n > 0)) return;
    const h = time.dt / n;
    const byModel = new Map<Entity, { groups: number; from: Vec3; to: Vec3; radius: number }[]>();
    colliders.forEach(({ model, groups }, { from, to, radius }) => {
      const shape = { groups, from, to, radius };
      const shapes = byModel.get(model);
      if (shapes) shapes.push(shape);
      else byModel.set(model, [shape]);
    });
    chains.forEach((chain) => {
      if (chain.status === "duplicate" || chain.status === "nested") return;
      const { colliderGroups } = chain;
      const shapes = (byModel.get(chain.model) ?? []).filter((c) => c.groups & colliderGroups);
      const center = chain.space === "center" ? globals.get(chain.center)?.[0].matrix : undefined;
      const parent = parentOf(chain.root, parents);
      const top = parent === undefined ? undefined : globals.get(parent)?.[0].matrix;
      const joint = joints.row(SpringJoint);
      const node = nodes.row(Transform);
      const list = [];
      const { segments } = segmentsOf(chain.root, joints, parents);
      for (const { head, tail, between } of segments) {
        // Each is located whether or not the others are, as that marks its Chunk as changed.
        const hasJoint = joints.locate(head, loc);
        const jointRow = { ...loc };
        const hasNode = nodes.locate(head, loc);
        const nodeRow = { ...loc };
        if (!nodes.locate(tail, loc) || !hasJoint || !hasNode) break;
        node.load(loc.chunk as Chunk, loc.row);
        const target = vec3At(node, node.at.translation);
        const intermediates: Transform[] = [];
        let tailParent: Optional<Mat>;
        for (const e of between) {
          if (!nodes.locate(e, loc)) break;
          node.load(loc.chunk as Chunk, loc.row);
          const transform = transformOf(node);
          intermediates.push(transform);
          tailParent = globalMatrix(transform, tailParent);
        }
        if (intermediates.length !== between.length) break;
        joint.load(jointRow.chunk as Chunk, jointRow.row);
        node.load(nodeRow.chunk as Chunk, nodeRow.row);
        const { at } = joint;
        const was = vec4At(joint, at.rest);
        const fresh = was.every((v) => v === 0);
        const state = (p: Vec3) => (fresh ? undefined : center ? apply(center, p) : p);
        const { translation, rotation, scale } = transformOf(node);
        const rest = fresh ? rotation : was;
        list.push({
          jointRow,
          nodeRow,
          stiffness: joint.f32[at.stiffness] as number,
          gravityPower: joint.f32[at.gravityPower] as number,
          gravityDir: vec3At(joint, at.gravityDir),
          dragForce: joint.f32[at.dragForce] as number,
          hitRadius: joint.f32[at.hitRadius] as number,
          translation,
          scale,
          axis: tailParent ? apply(tailParent, target) : target,
          intermediates,
          rest,
          tail: state(vec3At(joint, at.tail)),
          prev: state(vec3At(joint, at.prevTail)),
          rotation: rest,
        });
      }
      for (let s = 0; s < n; s++) {
        let above = top;
        for (const x of list) {
          const { translation, scale } = x;
          const rest = globalMatrix({ translation, rotation: x.rest, scale }, above);
          const head: Vec3 = [rest[3], rest[7], rest[11]];
          const restTail = apply(rest, x.axis);
          const boneLength = length(sub(restTail, head));
          const tail = x.tail ?? restTail;
          const inertia = scaled(sub(tail, x.prev ?? restTail), 1 - x.dragForce);
          const stiff = scaled(normalized(sub(restTail, head)), x.stiffness * h);
          const fall = scaled(x.gravityDir, x.gravityPower * h);
          const onBone = (p: Vec3) => add(head, scaled(normalized(sub(p, head)), boneLength));
          let next = onBone(add(add(tail, inertia), add(stiff, fall)));
          for (const { from, to, radius } of shapes) {
            const along = sub(to, from);
            const k = Math.min(
              Math.max(dot(sub(next, from), along) / (dot(along, along) || 1), 0),
              1,
            );
            const out = sub(next, add(from, scaled(along, k)));
            const gap = length(out) - radius - x.hitRadius;
            if (gap < 0) next = sub(next, scaled(normalized(out), gap));
          }
          next = onBone(next);
          x.prev = tail;
          x.tail = next;
          // The new tail direction in the rest pose's local space.
          x.rotation = multiplyRotations(
            x.rest,
            fromTo(normalized(x.axis), normalized(applyInverse(rest, next))),
          );
          above = globalMatrix({ translation, rotation: x.rotation, scale }, above);
          for (const transform of x.intermediates) above = globalMatrix(transform, above);
        }
      }
      const toCenter = (p: Vec3) => (center ? applyInverse(center, p) : p);
      for (const x of list) {
        joint.load(x.jointRow.chunk as Chunk, x.jointRow.row);
        joint.f32.set(x.rest, joint.at.rest);
        if (x.tail) joint.f32.set(toCenter(x.tail), joint.at.tail);
        if (x.prev) joint.f32.set(toCenter(x.prev), joint.at.prevTail);
        joint.store(x.jointRow.chunk as Chunk, x.jointRow.row);
        node.load(x.nodeRow.chunk as Chunk, x.nodeRow.row);
        node.f32.set(x.rotation, node.at.rotation);
        node.store(x.nodeRow.chunk as Chunk, x.nodeRow.row);
      }
      if (list.length > 0) placeSubtree(chain.root, nodes, hierarchy, top);
    });
  },
});

export const springBoneSystems: readonly [PlacedSystem, PlacedSystem] = [prepare, springBone];
