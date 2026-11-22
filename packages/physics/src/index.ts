import {
  array,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  definePlugin,
  type Entity,
  entity,
  enumOf,
  type Field,
  FixedTime,
  FixedUpdate,
  f32,
  GlobalTransform,
  globalMatrix,
  Hierarchy,
  type Message,
  MessageKind,
  message,
  type ObjectResource,
  objectResource,
  type Plugin,
  PostUpdate,
  query,
  type Resource,
  ResourceKind,
  read,
  res,
  resource,
  SystemSetKind,
  system,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  vec2f,
  vec3f,
  vec4f,
  write,
  zeroReadsAs,
} from "@icicle-engine/core";

type Num = Field<number>;
type Vec2 = Field<Tuple<number, 2>>;
type Vec3 = Field<Tuple<number, 3>>;

/** Bits of `RigidBody.flags` and `RigidBody2D.flags`. */
export const RigidBodyFlags = { canSleep: 1, ccd: 2 } as const;
/** Bits of `Collider.flags` and `Collider2D.flags`. */
export const ColliderFlags = { sensor: 1, events: 2 } as const;

/** Every Collision Layer bit. */
const allLayers = 2 ** 32 - 1;

type RigidBodyFields = {
  /** static never moves; dynamic is moved by the simulation; kinematic is moved by gameplay. */
  readonly kind: Field<"static" | "dynamic" | "kinematic">;
  /** Kilograms; zero or less computes it from the Colliders' density. */
  readonly mass: Num;
  readonly linearDamping: Num;
  readonly angularDamping: Num;
  readonly gravityScale: Num;
  /** `RigidBodyFlags` bits. */
  readonly flags: Num;
};
const rigidBodyFields = (): RigidBodyFields => ({
  kind: enumOf("static", "dynamic", "kinematic"),
  mass: f32,
  linearDamping: zeroReadsAs(f32, 0.05),
  angularDamping: zeroReadsAs(f32, 0.05),
  gravityScale: zeroReadsAs(f32, 1),
  flags: zeroReadsAs(u32, RigidBodyFlags.canSleep),
});

/** Surface and filtering shared by 2D and 3D Colliders. */
type SurfaceFields = {
  readonly friction: Num;
  readonly restitution: Num;
  /** kg/m³, for Rigid Bodies whose mass is computed. */
  readonly density: Num;
  /** Collision Layers: two Colliders interact when each one's `layers` meets the other's `mask`. */
  readonly layers: Num;
  readonly mask: Num;
  /** `ColliderFlags` bits. */
  readonly flags: Num;
};
const surfaceFields = (): SurfaceFields => ({
  friction: zeroReadsAs(f32, 0.2),
  restitution: f32,
  density: zeroReadsAs(f32, 1000),
  layers: zeroReadsAs(u32, 1),
  mask: zeroReadsAs(u32, allLayers),
  flags: u32,
});

/** The Backend's id of the body it built for this Entity; all bits set until it has built one. */
export const PhysicsHandle: Component<{ readonly handle: Num }> = component(
  "icicle.PhysicsHandle",
  1,
  { handle: zeroReadsAs(u32, allLayers) },
  { derived: true },
);

/** A moving Rigid Body's poses after the latest two Physics Steps; a zero rotation means none yet. */
const StepPoses = component(
  "icicle.StepPoses",
  1,
  { previousTranslation: vec3f, previousRotation: vec4f, translation: vec3f, rotation: vec4f },
  { derived: true },
);

/** Linear velocity in m/s and angular velocity in rad/s, both in world space. */
export const Velocity: Component<{ readonly linear: Vec3; readonly angular: Vec3 }> = component(
  "icicle.Velocity",
  1,
  { linear: vec3f, angular: vec3f },
);

/** A 3D Rigid Body; its Entity must be a root, and its Transform is its pose. */
export const RigidBody: Component<RigidBodyFields> = component(
  "icicle.RigidBody",
  1,
  rigidBodyFields(),
  { requires: [Velocity, PhysicsHandle, StepPoses], track: true },
);

/** A 3D Collider of a Rigid Body on the same Entity; changing the shape rebuilds it. */
export const Collider: Component<
  {
    readonly shape: Field<"box" | "sphere" | "capsule" | "cylinder">;
    readonly halfExtents: Vec3;
    /** Of a sphere, or of a capsule's or cylinder's cross-section. */
    readonly radius: Num;
    /** Half the length of a capsule's or cylinder's straight part, along Y. */
    readonly halfHeight: Num;
  } & SurfaceFields
> = component(
  "icicle.Collider",
  1,
  {
    shape: enumOf("box", "sphere", "capsule", "cylinder"),
    halfExtents: zeroReadsAs(vec3f, [0.5, 0.5, 0.5]),
    radius: zeroReadsAs(f32, 0.5),
    halfHeight: zeroReadsAs(f32, 0.5),
    ...surfaceFields(),
  },
  { track: true },
);

/** Applied at every Physics Step until changed: force in N, torque in N·m, in world space. */
export const ExternalForce: Component<{ readonly force: Vec3; readonly torque: Vec3 }> = component(
  "icicle.ExternalForce",
  1,
  { force: vec3f, torque: vec3f },
);

/** Applied at the next Physics Step, then cleared: linear in N·s, angular in N·m·s, in world space. */
export const ExternalImpulse: Component<{ readonly linear: Vec3; readonly angular: Vec3 }> =
  component("icicle.ExternalImpulse", 1, { linear: vec3f, angular: vec3f });

/** Velocity in the XY plane: m/s, and rad/s about Z. */
export const Velocity2D: Component<{ readonly linear: Vec2; readonly angular: Num }> = component(
  "icicle.Velocity2D",
  1,
  { linear: vec2f, angular: f32 },
);

/** A Rigid Body in the XY plane; it moves in x, y and about Z, and never touches 3D Rigid Bodies. */
export const RigidBody2D: Component<RigidBodyFields> = component(
  "icicle.RigidBody2D",
  1,
  rigidBodyFields(),
  { requires: [Velocity2D, PhysicsHandle, StepPoses], track: true },
);

/** A Collider in the XY plane of a 2D Rigid Body on the same Entity. */
export const Collider2D: Component<
  {
    readonly shape: Field<"circle" | "box" | "capsule" | "polygon">;
    readonly halfExtents: Vec2;
    readonly radius: Num;
    /** Half the length of a capsule's straight part, along Y. */
    readonly halfHeight: Num;
    /** A convex polygon's corners; only the first `vertexCount` count. */
    readonly vertices: Field<Tuple<Tuple<number, 2>, 8>>;
    readonly vertexCount: Num;
  } & SurfaceFields
> = component(
  "icicle.Collider2D",
  1,
  {
    shape: enumOf("circle", "box", "capsule", "polygon"),
    halfExtents: zeroReadsAs(vec2f, [0.5, 0.5]),
    radius: zeroReadsAs(f32, 0.5),
    halfHeight: zeroReadsAs(f32, 0.5),
    vertices: array(vec2f, 8),
    vertexCount: u32,
    ...surfaceFields(),
  },
  { track: true },
);

/** Like ExternalForce, in the XY plane: torque is about Z. */
export const ExternalForce2D: Component<{ readonly force: Vec2; readonly torque: Num }> = component(
  "icicle.ExternalForce2D",
  1,
  { force: vec2f, torque: f32 },
);

/** Like ExternalImpulse, in the XY plane: angular is about Z. */
export const ExternalImpulse2D: Component<{ readonly linear: Vec2; readonly angular: Num }> =
  component("icicle.ExternalImpulse2D", 1, { linear: vec2f, angular: f32 });

/** Acceleration of gravity in m/s²; 2D Rigid Bodies use its x and y. */
export const Gravity: Resource<{ readonly value: Vec3 }> = resource("icicle.Gravity", 1, {
  value: zeroReadsAs(vec3f, [0, -9.81, 0]),
});

/** How the Physics Step runs: `collisionSteps` collision passes per step. */
export const PhysicsSettings: Resource<{ readonly collisionSteps: Num }> = resource(
  "icicle.PhysicsSettings",
  1,
  { collisionSteps: zeroReadsAs(u32, 1) },
);

/**
 * Two Colliders began touching or overlapping, where either is a Sensor or asks for events. One per
 * pair of Rigid Bodies, with `a` < `b`, sorted by (a, b); `normal` points from a to b. `flags` has
 * `ColliderFlags.sensor` when either is a Sensor.
 */
export const CollisionStarted: Message<{
  readonly a: Field<Entity>;
  readonly b: Field<Entity>;
  readonly point: Vec3;
  readonly normal: Vec3;
  readonly flags: Num;
}> = message("icicle.CollisionStarted", {
  a: entity,
  b: entity,
  point: vec3f,
  normal: vec3f,
  flags: u32,
});

/** Two Colliders that started a collision stopped touching, or one of them is gone; ordered like CollisionStarted. */
export const CollisionEnded: Message<{
  readonly a: Field<Entity>;
  readonly b: Field<Entity>;
  readonly flags: Num;
}> = message("icicle.CollisionEnded", { a: entity, b: entity, flags: u32 });

type XY = readonly [number, number];
type XYZ = readonly [number, number, number];

/** Which Colliders a Physics Query sees: those whose `layers` meet `mask`, minus `exclude`. */
export interface QueryFilter {
  readonly mask: number;
  readonly exclude?: readonly Entity[];
}

/** The nearest hit of a ray or a swept shape. */
export interface QueryHit {
  readonly entity: Entity;
  readonly distance: number;
  readonly point: XYZ;
  readonly normal: XYZ;
}
export interface QueryHit2D {
  readonly entity: Entity;
  readonly distance: number;
  readonly point: XY;
  readonly normal: XY;
}

export type QueryShape =
  | { readonly shape: "box"; readonly halfExtents: XYZ }
  | { readonly shape: "sphere"; readonly radius: number }
  | {
      readonly shape: "capsule" | "cylinder";
      readonly radius: number;
      readonly halfHeight: number;
    };
export type QueryShape2D =
  | { readonly shape: "circle"; readonly radius: number }
  | { readonly shape: "box"; readonly halfExtents: XY }
  | { readonly shape: "capsule"; readonly radius: number; readonly halfHeight: number }
  | { readonly shape: "polygon"; readonly vertices: readonly XY[] };

/** `rotation` is a unit quaternion `[x, y, z, w]`. */
export interface Pose {
  readonly translation: XYZ;
  readonly rotation: readonly [number, number, number, number];
}
/** `angle` is radians about Z. */
export interface Pose2D {
  readonly translation: XY;
  readonly angle: number;
}

/**
 * Physics Queries over the state after the latest Physics Step. 3D queries see only 3D Rigid
 * Bodies and the `2d` ones only 2D. Results are deterministic: a tie for nearest goes to the lower
 * Entity, lists of hits sort by (distance, entity), and lists of Entities ascend.
 */
export interface PhysicsQueries {
  raycast(origin: XYZ, dir: XYZ, maxDistance: number, filter?: QueryFilter): QueryHit | null;
  raycastAll(origin: XYZ, dir: XYZ, maxDistance: number, filter?: QueryFilter): QueryHit[];
  shapeCast(
    shape: QueryShape,
    pose: Pose,
    dir: XYZ,
    maxDistance: number,
    filter?: QueryFilter,
  ): QueryHit | null;
  overlap(shape: QueryShape, pose: Pose, filter?: QueryFilter): Entity[];
  pointQuery(point: XYZ, filter?: QueryFilter): Entity[];
  raycast2d(origin: XY, dir: XY, maxDistance: number, filter?: QueryFilter): QueryHit2D | null;
  raycastAll2d(origin: XY, dir: XY, maxDistance: number, filter?: QueryFilter): QueryHit2D[];
  shapeCast2d(
    shape: QueryShape2D,
    pose: Pose2D,
    dir: XY,
    maxDistance: number,
    filter?: QueryFilter,
  ): QueryHit2D | null;
  overlap2d(shape: QueryShape2D, pose: Pose2D, filter?: QueryFilter): Entity[];
  pointQuery2d(point: XY, filter?: QueryFilter): Entity[];
}

/** The Backend inserts its PhysicsQueries here at start; Systems that use it are Pinned. */
export const PhysicsQueries: ObjectResource<PhysicsQueries> = objectResource<PhysicsQueries>(
  "icicle.PhysicsQueries",
  1,
  { state: false },
);

/** The System Set in fixedUpdate that writes to the Physics World, runs the Physics Step, then writes back. */
export const PhysicsSet = "icicle.physics";

// Empty slots the Backend replaces by id; replacing keeps their place in the Set and their order.
const slot = (name: string) => system(`icicle.physics.${name}`, {}, () => {});

type Quat = readonly [number, number, number, number];
type Poses = Readonly<ComponentValue<typeof StepPoses>>;
const same = (a: readonly number[], b: readonly number[]): boolean =>
  a.every((x, i) => Object.is(x, b[i]));
/** Whether the Transform is still the pose of the latest Physics Step. */
const atStep = (t: Readonly<Transform>, p: Poses): boolean =>
  same(t.translation, p.translation) && same(t.rotation, p.rotation);
/** Whether the latest Physics Step left the pose as it was. */
const atRest = (p: Poses): boolean =>
  same(p.previousTranslation, p.translation) && same(p.previousRotation, p.rotation);

const record = system(
  "icicle.physics.record",
  {
    bodies: query([read(RigidBody), read(Transform), read(StepPoses)]),
    bodies2d: query([read(RigidBody2D), read(Transform), read(StepPoses)]),
    // Only `get` reaches this write Query, so resting bodies leave their Chunks unchanged.
    poses: query([write(StepPoses)]),
  },
  ({ bodies, bodies2d, poses }) => {
    const remember = (
      body: { readonly kind: string },
      t: Readonly<Transform>,
      was: Poses,
      e: Entity,
    ) => {
      if (body.kind === "static" || (atRest(was) && atStep(t, was))) return;
      const p = poses.get(e)?.[0] as ComponentValue<typeof StepPoses>;
      const first = p.rotation.every((x) => x === 0);
      p.previousTranslation = first ? t.translation : p.translation;
      p.previousRotation = first ? t.rotation : p.rotation;
      p.translation = t.translation;
      p.rotation = t.rotation;
    };
    bodies.forEach(remember);
    bodies2d.forEach(remember);
  },
);

const interpolate = system(
  "icicle.physics.interpolate",
  {
    fixed: res(FixedTime),
    hierarchy: res(Hierarchy),
    bodies: query([read(Transform), read(StepPoses), read(GlobalTransform)]),
    // Only `get` reaches this write Query, so only the Chunks of redrawn Entities count as changed.
    globals: query([read(Transform), write(GlobalTransform)]),
  },
  ({ fixed, hierarchy, bodies, globals }) => {
    const a = fixed.step > 0 ? fixed.accumulator / fixed.step : 0;
    const place = (e: Entity, matrix: Tuple<number, 12>): void => {
      const row = globals.get(e);
      if (!row) return;
      row[1].matrix = matrix;
      const m = row[1].matrix;
      for (const child of hierarchy.children(e)) {
        const t = globals.get(child)?.[0];
        if (t) place(child, globalMatrix(t, m));
      }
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
  { edit: "skip" },
);

/** The backend-neutral physics contract; an App also needs a Backend that provides `icicle.physics`. */
export const PhysicsPlugin: Plugin = definePlugin({
  name: "icicle.physics",
  requires: ["icicle.physics", TransformPlugin],
  build(app) {
    for (const c of [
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
    ])
      app.add(ComponentKind, c);
    app
      .add(ResourceKind, Gravity)
      .add(ResourceKind, PhysicsSettings)
      .add(ResourceKind, PhysicsQueries)
      .add(MessageKind, CollisionStarted)
      .add(MessageKind, CollisionEnded)
      .add(SystemSetKind, { id: PhysicsSet })
      .addSystems(FixedUpdate, [slot("prepare")], { in: [PhysicsSet] })
      .addSystems(FixedUpdate, [slot("step")], {
        in: [PhysicsSet],
        after: ["icicle.physics.prepare"],
      })
      .addSystems(FixedUpdate, [slot("writeback")], {
        in: [PhysicsSet],
        after: ["icicle.physics.step"],
      })
      .addSystems(FixedUpdate, [record], { in: [PhysicsSet], after: ["icicle.physics.writeback"] })
      .addSystems(PostUpdate, [interpolate], { after: ["icicle.transform"] });
  },
});
