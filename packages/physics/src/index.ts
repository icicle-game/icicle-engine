import "./protocol.ts";
import {
  array,
  ChildOf,
  type ComponentOf,
  defineComponent,
  defineMessage,
  definePlugin,
  defineResource,
  defineSystem,
  defineSystemSet,
  type Entity,
  entity,
  enumOf,
  type FieldsFor,
  FixedTime,
  FixedUpdate,
  f32,
  GlobalTransform,
  globalMatrix,
  hierarchy,
  type MessageOf,
  type Plugin,
  POSE,
  PostUpdate,
  placeSubtree,
  query,
  type ResourceOf,
  read,
  res,
  type SystemSet,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  vec2f,
  vec3f,
  vec4f,
  write,
} from "@icicle-engine/core";

import { physicsMethods } from "./methods.ts";
import { PhysicsQueries } from "./queries.ts";

export type { PhysicsBody, PhysicsStats } from "./protocol.ts";
export {
  PhysicsQueries,
  type Pose,
  type Pose2D,
  type QueryFilter,
  type QueryHit,
  type QueryHit2D,
  type QueryShape,
  type QueryShape2D,
} from "./queries.ts";

/** Bits of `RigidBody.flags` and `RigidBody2D.flags`. */
export const RigidBodyFlags = { canSleep: 1, ccd: 2 } as const;
/** Bits of `Collider.flags` and `Collider2D.flags`. */
export const ColliderFlags = { sensor: 1, events: 2 } as const;

/** Every Collision Layer bit. */
const allLayers = 2 ** 32 - 1;

/** A 3D Rigid Body; its Entity must be a root, and its Transform is its pose. */
export interface RigidBody {
  /** static never moves; dynamic is moved by the simulation; kinematic is moved by gameplay. */
  kind: "static" | "dynamic" | "kinematic";
  /** Kilograms; zero computes it from the Colliders' density. */
  mass: number;
  linearDamping: number;
  angularDamping: number;
  gravityScale: number;
  /** `RigidBodyFlags` bits. */
  flags: number;
}

const rigidBodyFields = (): FieldsFor<RigidBody> => ({
  kind: enumOf("static", "dynamic", "kinematic"),
  mass: f32.bounds({ min: 0 }),
  linearDamping: f32.default(0.05).bounds({ min: 0 }),
  angularDamping: f32.default(0.05).bounds({ min: 0 }),
  gravityScale: f32.default(1),
  flags: u32.default(RigidBodyFlags.canSleep),
});

/** Surface and filtering shared by 2D and 3D Colliders. */
interface Surface {
  friction: number;
  restitution: number;
  /** kg/m³, for Rigid Bodies whose mass is computed. */
  density: number;
  /** Collision Layers: two Colliders interact when each one's `layers` meets the other's `mask`. */
  layers: number;
  mask: number;
  /** `ColliderFlags` bits. */
  flags: number;
}

const surfaceFields = (): FieldsFor<Surface> => ({
  friction: f32.default(0.2).bounds({ min: 0 }).slider({ min: 0, max: 1 }),
  restitution: f32.bounds({ min: 0, max: 1 }).slider({ min: 0, max: 1 }),
  density: f32.default(1000).bounds({ min: 0 }),
  layers: u32.default(1),
  mask: u32.default(allLayers),
  flags: u32,
});

/** The Backend's id of the body it built for this Entity; all bits set until it has built one. */
export interface PhysicsHandle {
  handle: number;
}

export const PhysicsHandle: ComponentOf<PhysicsHandle> = defineComponent(
  "icicle.PhysicsHandle",
  { handle: u32.default(allLayers) },
  { derived: true },
);

/** A moving Rigid Body's poses after the latest two Physics Steps; a zero rotation means none yet. */
interface StepPoses {
  previousTranslation: Tuple<number, 3>;
  previousRotation: Tuple<number, 4>;
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
}

const StepPoses: ComponentOf<StepPoses> = defineComponent(
  "icicle.StepPoses",
  { previousTranslation: vec3f, previousRotation: vec4f, translation: vec3f, rotation: vec4f },
  { derived: true },
);

/** Linear velocity in m/s and angular velocity in rad/s, both in world space. */
export interface Velocity {
  linear: Tuple<number, 3>;
  angular: Tuple<number, 3>;
}

export const Velocity: ComponentOf<Velocity> = defineComponent("icicle.Velocity", {
  linear: vec3f,
  angular: vec3f,
});

export const RigidBody: ComponentOf<RigidBody> = defineComponent(
  "icicle.RigidBody",
  rigidBodyFields(),
  { requires: [Velocity, PhysicsHandle, StepPoses], track: true },
);

/** A 3D Collider of a Rigid Body on the same Entity; changing the shape rebuilds it. */
export interface Collider extends Surface {
  shape: "box" | "sphere" | "capsule" | "cylinder";
  halfExtents: Tuple<number, 3>;
  /** Of a sphere, or of a capsule's or cylinder's cross-section. */
  radius: number;
  /** Half the length of a capsule's or cylinder's straight part, along Y. */
  halfHeight: number;
}

export const Collider: ComponentOf<Collider> = defineComponent(
  "icicle.Collider",
  {
    shape: enumOf("box", "sphere", "capsule", "cylinder"),
    halfExtents: vec3f.default([0.5, 0.5, 0.5]).bounds({ min: 0 }),
    radius: f32.default(0.5).bounds({ min: 0 }),
    halfHeight: f32.default(0.5).bounds({ min: 0 }),
    ...surfaceFields(),
  },
  { track: true },
);

/** Applied at every Physics Step until changed: force in N, torque in N·m, in world space. */
export interface ExternalForce {
  force: Tuple<number, 3>;
  torque: Tuple<number, 3>;
}

export const ExternalForce: ComponentOf<ExternalForce> = defineComponent("icicle.ExternalForce", {
  force: vec3f,
  torque: vec3f,
});

/** Applied at the next Physics Step, then cleared: linear in N·s, angular in N·m·s, in world space. */
export interface ExternalImpulse {
  linear: Tuple<number, 3>;
  angular: Tuple<number, 3>;
}

export const ExternalImpulse: ComponentOf<ExternalImpulse> = defineComponent(
  "icicle.ExternalImpulse",
  { linear: vec3f, angular: vec3f },
);

/** Velocity in the XY plane: m/s, and rad/s about Z. */
export interface Velocity2D {
  linear: Tuple<number, 2>;
  angular: number;
}

export const Velocity2D: ComponentOf<Velocity2D> = defineComponent("icicle.Velocity2D", {
  linear: vec2f,
  angular: f32,
});

/** A Rigid Body in the XY plane; it moves in x, y and about Z, and never touches 3D Rigid Bodies. */
export type RigidBody2D = RigidBody;

export const RigidBody2D: ComponentOf<RigidBody2D> = defineComponent(
  "icicle.RigidBody2D",
  rigidBodyFields(),
  { requires: [Velocity2D, PhysicsHandle, StepPoses], track: true },
);

/** A Collider in the XY plane of a 2D Rigid Body on the same Entity. */
export interface Collider2D extends Surface {
  shape: "circle" | "box" | "capsule" | "polygon";
  halfExtents: Tuple<number, 2>;
  radius: number;
  /** Half the length of a capsule's straight part, along Y. */
  halfHeight: number;
  /** A convex polygon's corners; only the first `vertexCount` count. */
  vertices: Tuple<Tuple<number, 2>, 8>;
  vertexCount: number;
}

export const Collider2D: ComponentOf<Collider2D> = defineComponent(
  "icicle.Collider2D",
  {
    shape: enumOf("circle", "box", "capsule", "polygon"),
    halfExtents: vec2f.default([0.5, 0.5]).bounds({ min: 0 }),
    radius: f32.default(0.5).bounds({ min: 0 }),
    halfHeight: f32.default(0.5).bounds({ min: 0 }),
    vertices: array(vec2f, 8),
    vertexCount: u32,
    ...surfaceFields(),
  },
  { track: true },
);

/** Like ExternalForce, in the XY plane: torque is about Z. */
export interface ExternalForce2D {
  force: Tuple<number, 2>;
  torque: number;
}

export const ExternalForce2D: ComponentOf<ExternalForce2D> = defineComponent(
  "icicle.ExternalForce2D",
  { force: vec2f, torque: f32 },
);

/** Like ExternalImpulse, in the XY plane: angular is about Z. */
export interface ExternalImpulse2D {
  linear: Tuple<number, 2>;
  angular: number;
}

export const ExternalImpulse2D: ComponentOf<ExternalImpulse2D> = defineComponent(
  "icicle.ExternalImpulse2D",
  { linear: vec2f, angular: f32 },
);

/** Acceleration of gravity in m/s²; 2D Rigid Bodies use its x and y. */
export interface Gravity {
  value: Tuple<number, 3>;
}

export const Gravity: ResourceOf<Gravity> = defineResource("icicle.Gravity", {
  value: vec3f.default([0, -9.81, 0]),
});

/** How the Physics Step runs: `collisionSteps` collision passes per step. */
export interface PhysicsSettings {
  collisionSteps: number;
}

export const PhysicsSettings: ResourceOf<PhysicsSettings> = defineResource(
  "icicle.PhysicsSettings",
  { collisionSteps: u32.default(1) },
);

/**
 * Two Colliders began touching or overlapping, where either is a Sensor or asks for events. One per
 * pair of Rigid Bodies, with `a` < `b`, sorted by (a, b); `normal` points from a to b. `flags` has
 * `ColliderFlags.sensor` when either is a Sensor.
 */
export interface CollisionStarted {
  a: Entity;
  b: Entity;
  point: Tuple<number, 3>;
  normal: Tuple<number, 3>;
  flags: number;
}

export const CollisionStarted: MessageOf<CollisionStarted> = defineMessage(
  "icicle.CollisionStarted",
  {
    a: entity,
    b: entity,
    point: vec3f,
    normal: vec3f,
    flags: u32,
  },
);

/** Two Colliders that started a collision stopped touching, or one of them is gone; ordered like CollisionStarted. */
export interface CollisionEnded {
  a: Entity;
  b: Entity;
  flags: number;
}

export const CollisionEnded: MessageOf<CollisionEnded> = defineMessage("icicle.CollisionEnded", {
  a: entity,
  b: entity,
  flags: u32,
});

/** The System Set in fixedUpdate that writes to the Physics World, runs the Physics Step, then writes back. */
export const PhysicsSet: SystemSet = defineSystemSet("icicle.physics");

// Empty slots the Backend replaces by id; replacing keeps their place in the Set and their order.
const prepare = defineSystem({
  id: "icicle.physics.prepare",
  on: FixedUpdate,
  in: [PhysicsSet],
  run() {},
});
const step = defineSystem({
  id: "icicle.physics.step",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [prepare],
  run() {},
});
const writeback = defineSystem({
  id: "icicle.physics.writeback",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [step],
  run() {},
});

type Quat = readonly [number, number, number, number];
type Poses = Readonly<StepPoses>;
const same = (a: readonly number[], b: readonly number[]): boolean =>
  a.every((x, i) => Object.is(x, b[i]));
/** Whether the Transform is still the pose of the latest Physics Step. */
const atStep = (t: Readonly<Transform>, p: Poses): boolean =>
  same(t.translation, p.translation) && same(t.rotation, p.rotation);
/** Whether the latest Physics Step left the pose as it was. */
const atRest = (p: Poses): boolean =>
  same(p.previousTranslation, p.translation) && same(p.previousRotation, p.rotation);

const record = defineSystem({
  id: "icicle.physics.record",
  on: FixedUpdate,
  in: [PhysicsSet],
  after: [writeback],
  params: {
    bodies: query([read(RigidBody), read(Transform), read(StepPoses)]),
    bodies2d: query([read(RigidBody2D), read(Transform), read(StepPoses)]),
    // Only `get` reaches this write Query, so resting bodies leave their Chunks unchanged.
    poses: query([write(StepPoses)]),
  },
  run({ bodies, bodies2d, poses }) {
    const remember = (
      body: { readonly kind: string },
      t: Readonly<Transform>,
      was: Poses,
      e: Entity,
    ) => {
      if (body.kind === "static" || (atRest(was) && atStep(t, was))) return;
      const p = poses.get(e)?.[0] as StepPoses;
      const first = p.rotation.every((x) => x === 0);
      p.previousTranslation = first ? t.translation : p.translation;
      p.previousRotation = first ? t.rotation : p.rotation;
      p.translation = t.translation;
      p.rotation = t.rotation;
    };
    bodies.forEach(remember);
    bodies2d.forEach(remember);
  },
});

// Inside icicle.transform, so whatever reads GlobalTransform after the set sees interpolated poses;
// after the Pose Modifiers, so it moves the subtrees they posed along with each body.
const interpolate = defineSystem({
  id: "icicle.physics.interpolate",
  on: PostUpdate,
  in: ["icicle.transform"],
  after: ["icicle.transform.propagate", POSE],
  edit: "skip",
  params: {
    fixed: res(FixedTime),
    hierarchy: hierarchy(),
    // A child moves with its parent, which its StepPoses leave out.
    bodies: query([read(Transform), read(StepPoses), read(GlobalTransform)], {
      without: [ChildOf],
    }),
    // Only `get` reaches this write Query, so only the Chunks of redrawn Entities count as changed.
    globals: query([read(Transform), write(GlobalTransform)]),
  },
  run({ fixed, hierarchy, bodies, globals }) {
    const a = fixed.step > 0 ? fixed.accumulator / fixed.step : 0;
    const place = (e: Entity, matrix: Tuple<number, 12>): void => {
      const row = globals.get(e);
      if (!row) return;
      row[1].matrix = matrix;
      const parent = row[1].matrix;
      for (const child of hierarchy.children(e)) placeSubtree(child, globals, hierarchy, parent);
    };
    bodies.forEach((t, p, g, e) => {
      // Moved since the latest Physics Step, or never stepped: it shows its Transform.
      if (!atStep(t, p)) return;
      let shown: Readonly<Transform> = t;
      if (!atRest(p)) {
        const [p0, p1] = [p.previousTranslation, p.translation];
        const [q0, q1] = [p.previousRotation as Quat, p.rotation as Quat];
        // q and -q are the same rotation; blend toward the nearer one.
        const sign = q0.reduce((d, x, i) => d + x * (q1[i] as number), 0) < 0 ? -a : a;
        const q = q0.map((x, i) => x * (1 - a) + (q1[i] as number) * sign);
        const n = Math.hypot(...q);
        shown = {
          translation: p0.map((x, i) => x + ((p1[i] as number) - x) * a) as Tuple<number, 3>,
          rotation: q.map((x) => x / n) as Tuple<number, 4>,
          scale: t.scale,
        };
      }
      const m = globalMatrix(shown);
      if (!m.every((x, i) => Math.fround(x) === g.matrix[i])) place(e, m);
    });
  },
});

/** The backend-neutral physics contract; an App also needs a Backend that provides `icicle.physics`. */
export const PhysicsPlugin: Plugin = definePlugin({
  name: "icicle.physics",
  requires: ["icicle.physics", TransformPlugin],
  register: [
    StepPoses,
    PhysicsHandle,
    Velocity,
    RigidBody,
    Collider,
    ExternalForce,
    ExternalImpulse,
    Velocity2D,
    RigidBody2D,
    Collider2D,
    ExternalForce2D,
    ExternalImpulse2D,
    physicsMethods,
    Gravity,
    PhysicsSettings,
    PhysicsQueries,
    CollisionStarted,
    CollisionEnded,
    PhysicsSet,
    prepare,
    step,
    writeback,
    record,
    interpolate,
  ],
});
