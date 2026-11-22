import {
  added,
  ChildOf,
  type ComponentValue,
  definePlugin,
  type Entity,
  First,
  FixedTime,
  logger,
  type ObjectResource,
  objectResource,
  opt,
  type Plugin,
  query,
  ResourceKind,
  read,
  readMessages,
  removed,
  res,
  SystemKind,
  system,
  Transform,
  world,
  write,
} from "@icicle-engine/core";
import {
  Collider,
  ColliderFlags,
  ExternalForce,
  ExternalImpulse,
  Gravity,
  PhysicsHandle,
  PhysicsPlugin,
  PhysicsSettings,
  RigidBody,
  RigidBodyFlags,
  Velocity,
} from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;

/** What the Jolt Backend exposes for Jolt-only features; Systems that use it are Pinned. */
export interface JoltPhysics {
  readonly jolt: JoltModule;
  readonly physicsSystem: Jolt.PhysicsSystem;
  readonly bodyInterface: Jolt.BodyInterface;
  /** Which official build was loaded. */
  readonly build: "multithread" | "singlethread";
  /** The most Jolt worker threads a Physics Step uses besides the App Thread. */
  readonly workerThreads: number;
  /** The Entity whose body has this PhysicsHandle; undefined for any other handle. */
  entityOf(handle: number): Entity | undefined;
}

export type JoltConfig = {
  /** `auto` loads the multithread build when the Host has shared memory and threads. */
  build: "auto" | "multithread" | "singlethread";
  /** `auto` is the core budget less two, at most 15; the singlethread build has none. */
  workerThreads: "auto" | number;
  maxBodies: number;
  maxBodyPairs: number;
  maxContactConstraints: number;
  /** How many distinct (layers, mask) Collider combinations the Physics World holds. */
  maxLayerCombos: number;
  /** Whether GlobalTransform shows moving bodies interpolated between their latest two Physics Steps. */
  interpolate: boolean;
};

/** Numbers kept per body: translation, rotation, linear and angular velocity. */
const LAST = 13;

interface State extends JoltPhysics {
  readonly joltInterface: Jolt.JoltInterface;
  /** By body index. */
  readonly ids: (Jolt.BodyID | undefined)[];
  /** By body index. */
  readonly entities: (Entity | undefined)[];
  readonly handles: Map<Entity, number>;
  /** By body index: the values last applied to or written back from the Physics World. */
  readonly last: Float32Array;
  readonly kinematic: Set<Entity>;
  /** Entities that gained or lost a Rigid Body or Collider since the latest prepare. */
  readonly added: Set<Entity>;
  readonly removed: Set<Entity>;
  /** Index of each `layers mask` combination. */
  readonly combos: Map<string, number>;
  /** By combination index. */
  readonly collisionLayers: [number, number][];
  readonly maxCombos: number;
  readonly pairs: Jolt.ObjectLayerPairFilterTable;
  readonly active: Jolt.BodyIDVector;
  /** Bodies created in this prepare, to add as one batch. */
  readonly created: Jolt.ArrayBodyID;
  readonly r: Jolt.RVec3;
  readonly q: Jolt.Quat;
  readonly v: Jolt.Vec3;
  readonly w: Jolt.Vec3;
}

const Backend: ObjectResource<State> = objectResource<State>("icicle.jolt.Jolt", 1, {
  state: false,
});
/** The Physics World the Jolt Backend loaded at start. */
export const JoltWorld: ObjectResource<JoltPhysics> = Backend;

const NO_BODY = 2 ** 32 - 1;
/** The bits of a Jolt BodyID that are its index. */
const INDEX = 0x7fffff;

/** Whether the numbers equal `last` from `at` on, bit for bit. */
const same = (values: readonly number[], last: Float32Array, at: number): boolean =>
  values.every((x, i) => Object.is(x, last[at + i]));

/**
 * The object layer for a body's Collision Layers. Each (layers, mask) combination gets two object
 * layers, static then moving; undefined once the combinations run out.
 */
function objectLayer(s: State, moving: boolean, layers: number, mask: number): number | undefined {
  const key = `${layers} ${mask}`;
  let c = s.combos.get(key);
  if (c === undefined) {
    if (s.combos.size === s.maxCombos) return undefined;
    c = s.combos.size;
    s.combos.set(key, c);
    s.collisionLayers.push([layers, mask]);
    for (const [d, [ls, ms]] of s.collisionLayers.entries()) {
      if ((layers & ms) === 0 || (ls & mask) === 0) continue;
      // Static bodies never meet static bodies.
      s.pairs.EnableCollision(2 * c + 1, 2 * d);
      s.pairs.EnableCollision(2 * c, 2 * d + 1);
      s.pairs.EnableCollision(2 * c + 1, 2 * d + 1);
    }
  }
  return 2 * c + +moving;
}

function shapeOf(
  J: JoltModule,
  c: Readonly<ComponentValue<typeof Collider>>,
  v: Jolt.Vec3,
): Jolt.Shape {
  const [x, y, z] = c.halfExtents;
  let shape: Jolt.ConvexShape;
  if (c.shape === "sphere") shape = new J.SphereShape(c.radius);
  else if (c.shape === "capsule") shape = new J.CapsuleShape(c.halfHeight, c.radius);
  else if (c.shape === "cylinder")
    shape = new J.CylinderShape(c.halfHeight, c.radius, Math.min(0.05, c.halfHeight, c.radius));
  else {
    v.Set(x, y, z);
    shape = new J.BoxShape(v, Math.min(0.05, x, y, z));
  }
  shape.SetDensity(c.density);
  return shape;
}

export const JoltPhysicsPlugin: Plugin<JoltConfig> = definePlugin<JoltConfig>({
  name: "icicle.jolt",
  provides: "icicle.physics",
  requires: [PhysicsPlugin],
  defaults: {
    build: "auto",
    workerThreads: "auto",
    maxBodies: 10240,
    maxBodyPairs: 65536,
    maxContactConstraints: 10240,
    maxLayerCombos: 256,
    interpolate: true,
  },
  build(app, config) {
    app.add(ResourceKind, Backend);
    app.addSystems(First, [collect]);
    app.replace(SystemKind, "icicle.physics.prepare", prepare);
    app.replace(SystemKind, "icicle.physics.step", step);
    app.replace(SystemKind, "icicle.physics.writeback", writeback);
    if (!config.interpolate)
      for (const id of ["icicle.physics.record", "icicle.physics.interpolate"])
        app.disable(SystemKind, id);
  },
  async start({ world, host }, config) {
    const multithread =
      config.build === "multithread" ||
      (config.build === "auto" && host.sharedMemory && host.threads);
    const init = (
      multithread
        ? await import("jolt-physics/wasm-multithread")
        : await import("jolt-physics/wasm")
    ).default;
    const J = await init();
    const workerThreads = !multithread
      ? 0
      : config.workerThreads === "auto"
        ? Math.min(15, Math.max(0, host.coreBudget - 2))
        : config.workerThreads;

    // Even object layers are static and odd ones moving, so the broad phase can split them up
    // front; which layers meet is filled in as Collider combinations appear.
    const n = 2 * config.maxLayerCombos;
    const pairs = new J.ObjectLayerPairFilterTable(n);
    const anyMoving = new J.ObjectLayerPairFilterTable(n);
    const broadPhase = new J.BroadPhaseLayerInterfaceTable(n, 2);
    const staticLayer = new J.BroadPhaseLayer(0);
    const movingLayer = new J.BroadPhaseLayer(1);
    for (let a = 0; a < n; a++) {
      broadPhase.MapObjectToBroadPhaseLayer(a, a % 2 ? movingLayer : staticLayer);
      for (let b = a; b < n; b++) if (a % 2 || b % 2) anyMoving.EnableCollision(a, b);
    }
    const settings = new J.JoltSettings();
    settings.mMaxBodies = config.maxBodies;
    settings.mMaxBodyPairs = config.maxBodyPairs;
    settings.mMaxContactConstraints = config.maxContactConstraints;
    settings.mMaxWorkerThreads = workerThreads;
    settings.mObjectLayerPairFilter = pairs;
    settings.mBroadPhaseLayerInterface = broadPhase;
    settings.mObjectVsBroadPhaseLayerFilter = new J.ObjectVsBroadPhaseLayerFilterTable(
      broadPhase,
      2,
      anyMoving,
      n,
    );
    const joltInterface = new J.JoltInterface(settings);
    for (const o of [settings, anyMoving, staticLayer, movingLayer]) J.destroy(o);

    const physicsSystem = joltInterface.GetPhysicsSystem();
    // Jolt lets resting bodies sink 2 cm by default; keep it under 1 cm.
    const tuning = physicsSystem.GetPhysicsSettings();
    tuning.mPenetrationSlop = 0.005;
    physicsSystem.SetPhysicsSettings(tuning);
    const entities: (Entity | undefined)[] = [];
    const state: State = {
      jolt: J,
      physicsSystem,
      bodyInterface: physicsSystem.GetBodyInterface(),
      build: multithread ? "multithread" : "singlethread",
      workerThreads,
      entityOf: (handle) => {
        const e = entities[handle & INDEX];
        return e !== undefined && state.handles.get(e) === handle ? e : undefined;
      },
      joltInterface,
      ids: [],
      entities,
      handles: new Map(),
      last: new Float32Array(config.maxBodies * LAST),
      kinematic: new Set(),
      added: new Set(),
      removed: new Set(),
      combos: new Map(),
      collisionLayers: [],
      maxCombos: config.maxLayerCombos,
      pairs,
      active: new J.BodyIDVector(),
      created: new J.ArrayBodyID(),
      r: new J.RVec3(),
      q: new J.Quat(),
      v: new J.Vec3(),
      w: new J.Vec3(),
    };
    world.insertResource(Backend, state);
  },
  dispose({ world }) {
    const s = world.resource(Backend);
    if (!s) return;
    const J = s.jolt;
    for (const id of s.ids) if (id) J.destroy(id);
    for (const o of [s.active, s.created, s.r, s.q, s.v, s.w, s.joltInterface]) J.destroy(o);
  },
});

const bodies = query([
  read(RigidBody),
  read(Collider),
  read(Transform),
  read(Velocity),
  write(PhysicsHandle),
  opt(ChildOf),
]);

// Messages expire after two Steps, which can pass without a fixed update; this runs every Step.
const collect = system(
  "icicle.jolt.collect",
  {
    s: res(Backend),
    addedBodies: readMessages(added(RigidBody)),
    addedColliders: readMessages(added(Collider)),
    removedBodies: readMessages(removed(RigidBody)),
    removedColliders: readMessages(removed(Collider)),
  },
  ({ s, addedBodies, addedColliders, removedBodies, removedColliders }) => {
    for (const { entity } of [...removedBodies, ...removedColliders]) s.removed.add(entity);
    for (const { entity } of [...addedBodies, ...addedColliders]) s.added.add(entity);
  },
);

const prepare = system(
  "icicle.jolt.prepare",
  {
    s: res(Backend),
    log: logger(),
    gravity: res(Gravity),
    bodies,
    handles: query([write(PhysicsHandle)]),
    moved: query([read(RigidBody), read(Transform)], { changed: [Transform] }),
    pushed: query([read(RigidBody), read(Velocity)], { changed: [Velocity] }),
    poses: query([read(Transform)]),
    forces: query([read(RigidBody), read(ExternalForce)]),
    impulses: query([read(RigidBody), write(ExternalImpulse)], { changed: [ExternalImpulse] }),
    fixed: res(FixedTime),
  },
  ({ s, log, gravity, bodies, handles, moved, pushed, poses, forces, impulses, fixed }) => {
    const J = s.jolt;
    const bi = s.bodyInterface;
    const [gx, gy, gz] = gravity.value;
    s.v.Set(gx, gy, gz);
    s.physicsSystem.SetGravity(s.v);

    for (const entity of s.removed) {
      const handle = s.handles.get(entity);
      if (handle === undefined) continue;
      const index = handle & INDEX;
      const id = s.ids[index] as Jolt.BodyID;
      bi.RemoveBody(id);
      bi.DestroyBody(id);
      J.destroy(id);
      s.ids[index] = s.entities[index] = undefined;
      s.handles.delete(entity);
      s.kinematic.delete(entity);
      const row = handles.get(entity);
      if (row) row[0].handle = NO_BODY;
    }

    const { created } = s;
    created.clear();
    s.removed.clear();
    // Spawning gives both Lifecycle Messages; each Entity is tried once.
    const added = [...s.added];
    s.added.clear();
    for (const entity of added) {
      if (s.handles.has(entity)) continue;
      const row = bodies.get(entity);
      if (!row) continue;
      const [body, collider, t, vel, handle, parent] = row;
      if (parent) {
        log.warn("A Rigid Body must be a root Entity; it gets no body in the Physics World.", {
          entity,
        });
        continue;
      }
      const moving = body.kind !== "static";
      const layer = objectLayer(s, moving, collider.layers, collider.mask);
      if (layer === undefined) {
        log.warn("The Physics World has no object layer left for this Collider combination.", {
          entity,
          layers: collider.layers,
          mask: collider.mask,
        });
        continue;
      }
      s.r.Set(...t.translation);
      s.q.Set(...t.rotation);
      const motion =
        body.kind === "dynamic"
          ? J.EMotionType_Dynamic
          : body.kind === "kinematic"
            ? J.EMotionType_Kinematic
            : J.EMotionType_Static;
      const settings = new J.BodyCreationSettings(
        shapeOf(J, collider, s.v),
        s.r,
        s.q,
        motion,
        layer,
      );
      s.v.Set(...vel.linear);
      settings.mLinearVelocity = s.v;
      s.v.Set(...vel.angular);
      settings.mAngularVelocity = s.v;
      settings.mFriction = collider.friction;
      settings.mRestitution = collider.restitution;
      settings.mIsSensor = (collider.flags & ColliderFlags.sensor) !== 0;
      settings.mLinearDamping = body.linearDamping;
      settings.mAngularDamping = body.angularDamping;
      settings.mGravityFactor = body.gravityScale;
      settings.mAllowSleeping = (body.flags & RigidBodyFlags.canSleep) !== 0;
      if (body.flags & RigidBodyFlags.ccd) settings.mMotionQuality = J.EMotionQuality_LinearCast;
      if (body.mass > 0) {
        settings.mOverrideMassProperties = J.EOverrideMassProperties_CalculateInertia;
        settings.mMassPropertiesOverride.mMass = body.mass;
      }
      const made = bi.CreateBody(settings);
      J.destroy(settings);
      if (J.getPointer(made) === 0) {
        log.warn("The Physics World is full; this Rigid Body gets no body.", { entity });
        continue;
      }
      const id = made.GetID();
      const index = id.GetIndex();
      const h = id.GetIndexAndSequenceNumber();
      s.ids[index] = new J.BodyID(h);
      s.entities[index] = entity;
      s.handles.set(entity, h);
      if (body.kind === "kinematic") s.kinematic.add(entity);
      handle.handle = h;
      s.last.set([...t.translation, ...t.rotation, ...vel.linear, ...vel.angular], index * LAST);
      created.push_back(s.ids[index] as Jolt.BodyID);
    }
    if (!created.empty()) {
      // Adding the new bodies as one batch builds a better broad phase than one at a time.
      const n = created.size();
      const add = bi.AddBodiesPrepare(created.data(), n);
      bi.AddBodiesFinalize(created.data(), n, add, J.EActivation_Activate);
    }

    // Change detection marks whole Chunks, so only a bitwise difference from what the Physics
    // World last had counts as a change; anything else would wake bodies that did not move.
    const { last, r, q, v, w, ids } = s;
    moved.forEach((body, t, e) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind === "kinematic") return;
      const o = (h & INDEX) * LAST;
      if (same(t.translation, last, o) && same(t.rotation, last, o + 3)) return;
      last.set(t.translation, o);
      last.set(t.rotation, o + 3);
      r.Set(...t.translation);
      q.Set(...t.rotation);
      const activation =
        body.kind === "dynamic" ? J.EActivation_Activate : J.EActivation_DontActivate;
      bi.SetPositionAndRotation(ids[h & INDEX] as Jolt.BodyID, r, q, activation);
    });
    pushed.forEach((body, vel, e) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind !== "dynamic") return;
      const o = (h & INDEX) * LAST;
      if (same(vel.linear, last, o + 7) && same(vel.angular, last, o + 10)) return;
      last.set(vel.linear, o + 7);
      last.set(vel.angular, o + 10);
      v.Set(...vel.linear);
      w.Set(...vel.angular);
      bi.SetLinearAndAngularVelocity(ids[h & INDEX] as Jolt.BodyID, v, w);
    });
    forces.forEach((body, { force, torque }, e) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind !== "dynamic" || [...force, ...torque].every((x) => x === 0))
        return;
      v.Set(...force);
      w.Set(...torque);
      bi.AddForceAndTorque(ids[h & INDEX] as Jolt.BodyID, v, w, J.EActivation_Activate);
    });
    impulses.forEach((body, impulse, e) => {
      const h = s.handles.get(e);
      const { linear, angular } = impulse;
      if (
        h === undefined ||
        body.kind !== "dynamic" ||
        [...linear, ...angular].every((x) => x === 0)
      )
        return;
      const id = ids[h & INDEX] as Jolt.BodyID;
      v.Set(...linear);
      w.Set(...angular);
      bi.AddImpulse(id, v);
      bi.AddAngularImpulse(id, w);
      impulse.linear = impulse.angular = [0, 0, 0];
    });
    // Moving to where it already is stops a kinematic body without waking it.
    for (const e of s.kinematic) {
      const row = poses.get(e);
      if (!row) continue;
      const [t] = row;
      r.Set(...t.translation);
      q.Set(...t.rotation);
      bi.MoveKinematic(ids[(s.handles.get(e) as number) & INDEX] as Jolt.BodyID, r, q, fixed.step);
    }
  },
);

const step = system("icicle.jolt.step", { w: world() }, ({ w }) => {
  const s = w.resource(Backend) as State;
  s.joltInterface.Step(w.resource(FixedTime).step, w.resource(PhysicsSettings).collisionSteps);
});

const writeback = system(
  "icicle.jolt.writeback",
  { s: res(Backend), bodies: query([read(RigidBody), write(Transform), write(Velocity)]) },
  ({ s, bodies }) => {
    const { jolt: J, bodyInterface: bi, active, r, q, v, w, last } = s;
    active.clear();
    s.physicsSystem.GetActiveBodies(J.EBodyType_RigidBody, active);
    for (let i = 0; i < active.size(); i++) {
      const id = active.at(i);
      const index = id.GetIndex();
      const row = bodies.get(s.entities[index] as Entity);
      if (!row) continue;
      const [body, t, vel] = row;
      const o = index * LAST;
      if (body.kind === "dynamic") {
        bi.GetPositionAndRotation(id, r, q);
        t.translation = [r.GetX(), r.GetY(), r.GetZ()];
        t.rotation = [q.GetX(), q.GetY(), q.GetZ(), q.GetW()];
        last.set(t.translation, o);
        last.set(t.rotation, o + 3);
      }
      bi.GetLinearAndAngularVelocity(id, v, w);
      vel.linear = [v.GetX(), v.GetY(), v.GetZ()];
      vel.angular = [w.GetX(), w.GetY(), w.GetZ()];
      last.set(vel.linear, o + 7);
      last.set(vel.angular, o + 10);
    }
  },
);
