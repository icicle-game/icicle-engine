import {
  type Component,
  component,
  type Entity,
  entity,
  enumOf,
  type Field,
  f32,
  type Tuple,
  u32,
  vec3f,
  vec4f,
  zeroReadsAs,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { query, read, write } from "./query.ts";
import { hierarchy, logger, res, type System, system } from "./system.ts";
import { Time } from "./time.ts";
import { GlobalTransform, globalMatrix, placeSubtree, Transform } from "./transform.ts";

type Vec3 = Tuple<number, 3>;
type Quat = Tuple<number, 4>;
type Mat = Readonly<Tuple<number, 12>>;

/**
 * A Joint of a Spring Bone chain, swung toward `next`, the child that is its tail. `tail` and
 * `prevTail` are where the tail is and was, in the chain's center space; `rest` is the local rotation
 * the Joint swings from. A `rest` of zeros starts the Joint over from its current pose.
 */
export const SpringJoint: Component<{
  readonly next: Field<Entity>;
  readonly stiffness: Field<number>;
  readonly gravityPower: Field<number>;
  readonly gravityDir: Field<Vec3>;
  readonly dragForce: Field<number>;
  readonly hitRadius: Field<number>;
  readonly tail: Field<Vec3>;
  readonly prevTail: Field<Vec3>;
  readonly rest: Field<Tuple<number, 4>>;
}> = component("icicle.vrm.SpringJoint", 1, {
  next: entity,
  stiffness: f32,
  gravityPower: f32,
  gravityDir: zeroReadsAs(vec3f, [0, -1, 0]),
  dragForce: f32,
  hitRadius: f32,
  tail: vec3f,
  prevTail: vec3f,
  rest: vec4f,
});

/**
 * A Spring Bone chain: its Joints from `root` along each Joint's `next`. It collides with the
 * colliders of its `model` in any of its `colliderGroups` bits, and simulates in world space or,
 * so that moving `center` does not swing it, in `center`'s space. Spring Bone sets `status`: a
 * chain with a Joint of an earlier chain, or under one, is disabled.
 */
export const SpringChain: Component<{
  readonly root: Field<Entity>;
  readonly model: Field<Entity>;
  readonly space: Field<"world" | "center">;
  readonly center: Field<Entity>;
  readonly colliderGroups: Field<number>;
  readonly status: Field<"active" | "duplicate" | "nested">;
}> = component("icicle.vrm.SpringChain", 1, {
  root: entity,
  model: entity,
  space: enumOf("world", "center"),
  center: entity,
  colliderGroups: u32,
  status: enumOf("active", "duplicate", "nested"),
});

/** Where a collider is this Step, in world space: a sphere at `from`, or a capsule from `from` to `to`. */
export const SpringColliderWorld: Component<{
  readonly from: Field<Vec3>;
  readonly to: Field<Vec3>;
  readonly radius: Field<number>;
}> = component(
  "icicle.vrm.SpringColliderWorld",
  1,
  { from: vec3f, to: vec3f, radius: f32 },
  { derived: true },
);

/** A Spring Bone collider of `model` in the `groups` bits, placed in its Entity's space. */
export const SpringCollider: Component<{
  readonly model: Field<Entity>;
  readonly groups: Field<number>;
  readonly shape: Field<"sphere" | "capsule">;
  readonly offset: Field<Vec3>;
  readonly tail: Field<Vec3>;
  readonly radius: Field<number>;
}> = component(
  "icicle.vrm.SpringCollider",
  1,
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
const normalized = (a: Readonly<Vec3>): Vec3 => scaled(a, 1 / (Math.hypot(...a) || 1));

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

const multiply = ([ax, ay, az, aw]: Readonly<Quat>, [bx, by, bz, bw]: Readonly<Quat>): Quat => [
  aw * bx + ax * bw + ay * bz - az * by,
  aw * by - ax * bz + ay * bw + az * bx,
  aw * bz + ax * by - ay * bx + az * bw,
  aw * bw - ax * bx - ay * by - az * bz,
];

/** A chain's Joints from `root`: each Joint's `next` must be its child. */
function jointsOf(
  root: Entity,
  joints: { get(e: Entity): readonly [{ readonly next: Entity }] | undefined },
  parents: { get(e: Entity): readonly [{ readonly parent: Entity }] | undefined },
): Entity[] {
  const list: Entity[] = [];
  for (let j = root; ; ) {
    const next = joints.get(j)?.[0].next;
    if (next === undefined || parents.get(next)?.[0].parent !== j) return list;
    list.push(j);
    j = next;
  }
}

/** Snapshots the colliders in world space and disables chains that would write another chain's Joints. */
const prepare: System = system(
  "icicle.vrm.springBone.prepare",
  {
    colliders: query([read(SpringCollider), read(GlobalTransform), write(SpringColliderWorld)]),
    chains: query([write(SpringChain)]),
    joints: query([read(SpringJoint)]),
    parents: query([read(ChildOf)]),
    log: logger(),
  },
  ({ colliders, chains, joints, parents, log }) => {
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
      status: "active" | "duplicate" | "nested";
    }[] = [];
    chains.forEach(({ root }, e) => {
      const list = jointsOf(root, joints, parents);
      const joint = list.find((j) => owner.has(j));
      if (joint !== undefined) found.push({ e, root, joint, status: "duplicate" });
      else {
        for (const j of list) owner.set(j, e);
        found.push({ e, root, status: "active" });
      }
    });
    // Chains run in parallel, so one under another chain's Joints would race it for its pose.
    for (const f of found) {
      if (f.status !== "active") continue;
      for (
        let a = parents.get(f.root)?.[0].parent;
        a !== undefined;
        a = parents.get(a)?.[0].parent
      ) {
        const other = owner.get(a);
        if (other !== undefined && other !== f.e) {
          Object.assign(f, { joint: a, status: "nested" });
          break;
        }
      }
    }
    for (const { e, joint, status } of found) {
      const row = chains.get(e)?.[0];
      if (!row || row.status === status) continue;
      row.status = status;
      if (joint === undefined) continue;
      const other = owner.get(joint) as Entity;
      log.warn(
        status === "duplicate"
          ? `Spring chain ${e} shares Joint ${joint} with chain ${other}; it is disabled.`
          : `Spring chain ${e} starts under Joint ${joint} of chain ${other}; it is disabled.`,
        { chain: e, joint, other },
      );
    }
  },
  { edit: "skip" },
);

/** Swings each active chain's Joints toward their tails in substeps of at most 1/60 s, a chain per Slice. */
const springBone: System = system(
  "icicle.vrm.springBone",
  {
    chains: query([read(SpringChain)]),
    joints: query([write(SpringJoint)]),
    nodes: query([write(Transform), write(GlobalTransform)]),
    globals: query([read(GlobalTransform)]),
    colliders: query([read(SpringCollider), read(SpringColliderWorld)]),
    parents: query([read(ChildOf)]),
    hierarchy: hierarchy(),
    time: res(Time),
  },
  ({ chains, joints, nodes, globals, colliders, parents, hierarchy, time }) => {
    // Time.dt is an f32, so 1/20 s reads a hair over 3/60 s.
    const n = Math.ceil(time.dt * 60 - 1e-3);
    if (!(n > 0)) return;
    const h = time.dt / n;
    chains.forEach((chain) => {
      if (chain.status !== "active") return;
      const shapes: { from: Vec3; to: Vec3; radius: number }[] = [];
      colliders.forEach((c, shape) => {
        if (c.model === chain.model && (c.groups & chain.colliderGroups) !== 0) {
          shapes.push({ from: shape.from, to: shape.to, radius: shape.radius });
        }
      });
      const center = chain.space === "center" ? globals.get(chain.center)?.[0].matrix : undefined;
      const parent = parents.get(chain.root)?.[0].parent;
      const top = parent === undefined ? undefined : globals.get(parent)?.[0].matrix;
      const list = [];
      for (const e of jointsOf(chain.root, joints, parents)) {
        const j = joints.get(e)?.[0];
        const t = nodes.get(e)?.[0];
        const axis = j && nodes.get(j.next)?.[0].translation;
        if (!j || !t || !axis) break;
        const fresh = j.rest.every((v) => v === 0);
        const state = (p: Vec3) => (fresh ? undefined : center ? apply(center, p) : p);
        const rest = fresh ? t.rotation : j.rest;
        list.push({
          j,
          t,
          axis,
          rest,
          tail: state(j.tail),
          prev: state(j.prevTail),
          rotation: rest,
        });
      }
      for (let s = 0; s < n; s++) {
        let above = top;
        for (const x of list) {
          const { j, t } = x;
          const rest = globalMatrix(
            { translation: t.translation, rotation: x.rest, scale: t.scale },
            above,
          );
          const head: Vec3 = [rest[3], rest[7], rest[11]];
          const restTail = apply(rest, x.axis);
          const length = Math.hypot(...sub(restTail, head));
          const tail = x.tail ?? restTail;
          const inertia = scaled(sub(tail, x.prev ?? restTail), 1 - j.dragForce);
          const stiff = scaled(normalized(sub(restTail, head)), j.stiffness * h);
          const fall = scaled(j.gravityDir, j.gravityPower * h);
          const onBone = (p: Vec3) => add(head, scaled(normalized(sub(p, head)), length));
          let next = onBone(add(add(tail, inertia), add(stiff, fall)));
          for (const { from, to, radius } of shapes) {
            const along = sub(to, from);
            const k = Math.min(
              Math.max(dot(sub(next, from), along) / (dot(along, along) || 1), 0),
              1,
            );
            const out = sub(next, add(from, scaled(along, k)));
            const gap = Math.hypot(...out) - radius - j.hitRadius;
            if (gap < 0) next = sub(next, scaled(normalized(out), gap));
          }
          next = onBone(next);
          x.prev = tail;
          x.tail = next;
          // The new tail direction in the rest pose's local space.
          x.rotation = multiply(
            x.rest,
            fromTo(normalized(x.axis), normalized(applyInverse(rest, next))),
          );
          above = globalMatrix(
            { translation: t.translation, rotation: x.rotation, scale: t.scale },
            above,
          );
        }
      }
      const toCenter = (p: Vec3) => (center ? applyInverse(center, p) : p);
      for (const x of list) {
        x.j.rest = x.rest;
        if (x.tail) x.j.tail = toCenter(x.tail);
        if (x.prev) x.j.prevTail = toCenter(x.prev);
        x.t.rotation = x.rotation;
      }
      placeSubtree(chain.root, nodes, hierarchy, top);
    });
  },
  { parallel: "chains", edit: "skip" },
);

export const springBoneSystems: readonly [System, System] = [prepare, springBone];
