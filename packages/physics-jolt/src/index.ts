import {
  added,
  angle2d,
  ChildOf,
  defineObjectResource,
  definePlugin,
  defineSystem,
  disable,
  type Entity,
  First,
  FixedTime,
  logger,
  type Nullable,
  type ObjectResource,
  type Optional,
  opt,
  type Plugin,
  query,
  read,
  readMessages,
  removed,
  replace,
  res,
  SystemKind,
  Transform,
  world,
  write,
  writeMessages,
} from "@icicle-engine/core";
import {
  CharacterController,
  CharacterController2D,
  CharacterMove,
  CharacterMove2D,
  CharacterState,
  CharacterState2D,
  Collider,
  Collider2D,
  ColliderFlags,
  CollisionEnded,
  CollisionStarted,
  ExternalForce,
  ExternalForce2D,
  ExternalImpulse,
  ExternalImpulse2D,
  Gravity,
  type PhysicsBody,
  PhysicsHandle,
  PhysicsJoint,
  PhysicsPlugin,
  PhysicsQueries,
  PhysicsSettings,
  type PhysicsStats,
  RigidBody,
  RigidBody2D,
  RigidBodyFlags,
  Velocity,
  Velocity2D,
} from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";
import {
  type CharacterStepResult,
  createJoltCharacters,
  type JoltCharacters,
} from "./characters.ts";
import { type ContactChannel, createContactChannel } from "./collector.ts";
import { createJoltJoints, type JoltJoints } from "./joints.ts";
import { aboutZ, joltQueries, shape2dOf, shapeOf } from "./queries.ts";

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
  entityOf(handle: number): Optional<Entity>;
  /** Number of Jolt constraints built over this Physics World's lifetime. */
  readonly jointBuildCount: number;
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
  readonly ids: Optional<Jolt.BodyID>[];
  /** By body index. */
  readonly entities: Optional<Entity>[];
  /** By body index: the RigidBody and Collider it was built from. */
  readonly built: Optional<string>[];
  /** By body index: whether it is a 2D Rigid Body. */
  readonly planar: boolean[];
  readonly handles: Map<Entity, number>;
  /** By body index: the values last applied to or written back from the Physics World. */
  readonly last: Float32Array;
  readonly kinematic: Set<Entity>;
  /** Entities that gained or lost a Rigid Body since the latest prepare; bodies are built in this order. */
  readonly touched: Set<Entity>;
  /** Entities that gained, lost, or modified a PhysicsJoint since the latest prepare. */
  readonly touchedJoints: Set<Entity>;
  /** Entities that gained or lost a CharacterController(2D) since the latest prepare. */
  readonly touchedChars: Set<Entity>;
  /** Why the Physics World holds no body for a Rigid Body that is otherwise complete. */
  readonly refused: Map<Entity, string>;
  /** Why a CharacterController(2D) could not be created (logged once per Entity). */
  readonly refusedChars: Map<Entity, string>;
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
  readonly channel: ContactChannel;
  readonly disposeQueries: () => void;
  characters: JoltCharacters;
  joints: JoltJoints;
  characterResults: CharacterStepResult[];
}

const Backend: ObjectResource<State> = defineObjectResource<State>("icicle.jolt.Jolt", {
  state: false,
});
/** The Physics World the Jolt Backend loaded at start. */
export const JoltWorld: ObjectResource<JoltPhysics> = Backend;

// Destroying a JoltInterface tears down its Wasm instance's global Factory, so an instance serves one
// App at a time. A disposed App's instance goes to the next App: a multithread instance starts 16
// pthreads that never exit, so a fresh one per App costs a second of CPU and leaks the threads.
const idle: Record<JoltPhysics["build"], JoltModule[]> = {
  multithread: [],
  singlethread: [],
};

const NO_BODY = 2 ** 32 - 1;
/** The bits of a Jolt BodyID that are its index. */
const INDEX = 0x7fffff;

/** Whether the numbers equal `last` from `at` on, bit for bit. */
const same = (values: readonly number[], last: Float32Array, at: number): boolean =>
  values.every((x, i) => Object.is(x, last[at + i]));

/**
 * The object layer for a body's Collision Layers. Each (layers, mask) combination gets four object
 * layers: 3D static, 3D moving, 2D static, 2D moving; undefined once the combinations run out.
 */
function objectLayer(
  s: State,
  planar: boolean,
  moving: boolean,
  layers: number,
  mask: number,
): Optional<number> {
  const key = `${layers} ${mask}`;
  let c = s.combos.get(key);
  if (c === undefined) {
    if (s.combos.size === s.maxCombos) return undefined;
    c = s.combos.size;
    s.combos.set(key, c);
    s.collisionLayers.push([layers, mask]);
    for (const [d, [ls, ms]] of s.collisionLayers.entries()) {
      if ((layers & ms) === 0 || (ls & mask) === 0) continue;
      // Static bodies never meet static bodies, and 2D bodies never meet 3D ones.
      for (const p of [0, 2]) {
        s.pairs.EnableCollision(4 * c + p + 1, 4 * d + p);
        s.pairs.EnableCollision(4 * c + p, 4 * d + p + 1);
        s.pairs.EnableCollision(4 * c + p + 1, 4 * d + p + 1);
      }
    }
  }
  return 4 * c + 2 * +planar + +moving;
}

/** What a body is to be built from. */
interface Wanted {
  readonly planar: boolean;
  readonly body: Readonly<RigidBody>;
  readonly collider: Readonly<Collider> | Readonly<Collider2D>;
  readonly t: Readonly<Transform>;
  /** Linear and angular. */
  readonly velocity: readonly [readonly number[], readonly number[]];
  /** Its PhysicsHandle. */
  readonly handle: number;
  readonly parent: Optional<unknown>;
}

const FULL = "The Physics World is full; this Rigid Body gets no body.";

/** The values a change to which needs the body built again, to compare with later ones. */
const builtFrom = ({ planar, body, collider }: Wanted): string =>
  JSON.stringify([
    Object.keys(RigidBody.fields).map((k) => body[k as keyof typeof body]),
    Object.keys((planar ? Collider2D : Collider).fields).map(
      (k) => collider[k as keyof typeof collider],
    ),
  ]);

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
  register: (config) => [
    Backend,
    collect,
    replace(SystemKind, "icicle.physics.prepare", prepare),
    replace(SystemKind, "icicle.physics.step", step),
    replace(SystemKind, "icicle.physics.writeback", writeback),
    !config.interpolate && [
      disable(SystemKind, "icicle.physics.record"),
      disable(SystemKind, "icicle.physics.interpolate"),
    ],
  ],
  async start({ world, host }, config) {
    const multithread =
      config.build === "multithread" ||
      (config.build === "auto" && typeof Bun === "undefined" && host.sharedMemory && host.threads);
    const build = multithread ? "multithread" : "singlethread";
    const J =
      idle[build].pop() ??
      ((await (multithread
        ? await import("jolt-physics/wasm-multithread")
        : await import("jolt-physics/wasm")
      ).default()) as JoltModule);
    const workerThreads = !multithread
      ? 0
      : config.workerThreads === "auto"
        ? Math.min(15, Math.max(0, host.coreBudget - 2))
        : config.workerThreads;

    // An object layer's two low bits say whether it is 2D and whether it moves, and pick its
    // broad phase layer, so the broad phase can split them up front; which layers meet is filled
    // in as Collider combinations appear.
    const n = 4 * config.maxLayerCombos;
    const pairs = new J.ObjectLayerPairFilterTable(n);
    const anyMoving = new J.ObjectLayerPairFilterTable(n);
    const broadPhase = new J.BroadPhaseLayerInterfaceTable(n, 4);
    const broadPhaseLayers = [0, 1, 2, 3].map((i) => new J.BroadPhaseLayer(i));
    for (let a = 0; a < n; a++) {
      broadPhase.MapObjectToBroadPhaseLayer(a, broadPhaseLayers[a % 4] as Jolt.BroadPhaseLayer);
      for (let b = a; b < n; b++)
        if ((a & 2) === (b & 2) && (a % 2 || b % 2)) anyMoving.EnableCollision(a, b);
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
      4,
      anyMoving,
      n,
    );
    // Jolt threads load the collector as they start, which creating the JoltInterface does.
    const channel = createContactChannel(J, config.maxBodies);
    const joltInterface = new J.JoltInterface(settings);
    for (const o of [settings, anyMoving, ...broadPhaseLayers]) J.destroy(o);

    const physicsSystem = joltInterface.GetPhysicsSystem();
    channel.install(physicsSystem);
    // Jolt lets resting bodies sink 2 cm by default; keep it under 1 cm.
    const tuning = physicsSystem.GetPhysicsSettings();
    tuning.mPenetrationSlop = 0.005;
    physicsSystem.SetPhysicsSettings(tuning);
    const bodyInterface = physicsSystem.GetBodyInterface();
    const entities: Optional<Entity>[] = [];
    const handles = new Map<Entity, number>();
    const collisionLayers: [number, number][] = [];
    const planar: boolean[] = [];
    const entityOf = (handle: number): Optional<Entity> => {
      const e = entities[handle & INDEX];
      return e !== undefined && handles.get(e) === handle ? e : undefined;
    };
    const { queries, dispose: disposeQueries } = joltQueries({
      jolt: J,
      physicsSystem,
      entityOf,
      // Each (layers, mask) combination has four object layers.
      layersOf: (id) => collisionLayers[bodyInterface.GetObjectLayer(id) >> 2]?.[0] ?? 0,
      planar: (id) => planar[id.GetIndex()] === true,
    });
    const state: State = {
      jolt: J,
      physicsSystem,
      bodyInterface,
      build,
      workerThreads,
      entityOf,
      get jointBuildCount() {
        return state.joints?.buildCount ?? 0;
      },
      joltInterface,
      ids: [],
      entities,
      built: [],
      planar,
      handles,
      last: new Float32Array(config.maxBodies * LAST),
      kinematic: new Set(),
      touched: new Set(),
      touchedJoints: new Set(),
      touchedChars: new Set(),
      refused: new Map(),
      refusedChars: new Map(),
      combos: new Map(),
      collisionLayers,
      maxCombos: config.maxLayerCombos,
      pairs,
      active: new J.BodyIDVector(),
      created: new J.ArrayBodyID(),
      r: new J.RVec3(),
      q: new J.Quat(),
      v: new J.Vec3(),
      w: new J.Vec3(),
      channel,
      disposeQueries,
      characters: undefined as unknown as JoltCharacters,
      joints: undefined as unknown as JoltJoints,
      characterResults: [],
    };
    state.characters = createJoltCharacters({
      jolt: J,
      joltInterface,
      physicsSystem,
      objectLayer: (pl, moving, layers, mask) => objectLayer(state, pl, moving, layers, mask),
    });
    state.joints = createJoltJoints({
      jolt: J,
      joltInterface,
      physicsSystem,
      bodyOf(entity) {
        const h = handles.get(entity);
        if (h === undefined) return undefined;
        const id = state.ids[h & INDEX];
        if (!id) return undefined;
        return physicsSystem.GetBodyLockInterfaceNoLock().TryGetBody(id);
      },
    });
    world.insertResource(Backend, state);
    world.insertResource(PhysicsQueries, {
      ...queries,
      body: (entity) => describeBody(state, entity),
      stats: () => statsOf(state),
    });
  },
  dispose({ world }) {
    const s = world.resource(Backend);
    if (!s) return;
    const J = s.jolt;
    s.joints.dispose();
    s.characters.dispose();
    for (const id of s.ids) if (id) J.destroy(id);
    s.disposeQueries();
    for (const o of [s.active, s.created, s.r, s.q, s.v, s.w, s.joltInterface]) J.destroy(o);
    s.channel.dispose();
    idle[s.build].push(J);
  },
});

function describeBody(s: State, entity: Entity): Nullable<PhysicsBody> {
  const h = s.handles.get(entity);
  if (h === undefined) return null;
  const { bodyInterface: bi, r, q, v, w } = s;
  const id = s.ids[h & INDEX] as Jolt.BodyID;
  const body = s.physicsSystem.GetBodyLockInterfaceNoLock().TryGetBody(id);
  bi.GetPositionAndRotation(id, r, q);
  bi.GetLinearAndAngularVelocity(id, v, w);
  return {
    entity,
    handle: h,
    sleeping: !body.IsActive(),
    mass: body.IsDynamic() ? 1 / body.GetMotionProperties().GetInverseMass() : 0,
    translation: [r.GetX(), r.GetY(), r.GetZ()],
    rotation: [q.GetX(), q.GetY(), q.GetZ(), q.GetW()],
    linear: [v.GetX(), v.GetY(), v.GetZ()],
    angular: [w.GetX(), w.GetY(), w.GetZ()],
  };
}

function statsOf(s: State): PhysicsStats {
  const ji = s.joltInterface;
  const channel = s.channel.stats();
  return {
    bodies: s.physicsSystem.GetNumBodies(),
    activeBodies: s.physicsSystem.GetNumActiveBodies(s.jolt.EBodyType_RigidBody),
    contacts: channel.contacts,
    droppedEvents: channel.droppedEvents,
    heapBytes: ji.sGetTotalMemory() - ji.sGetFreeMemory(),
    build: s.build,
    workerThreads: channel.workerThreads,
    characters: s.characters.count,
    joints: s.joints.count,
  };
}

const bodies = query([
  read(RigidBody),
  read(Collider),
  read(Transform),
  read(Velocity),
  read(PhysicsHandle),
  opt(ChildOf),
]);
const bodies2d = query([
  read(RigidBody2D),
  read(Collider2D),
  read(Transform),
  read(Velocity2D),
  read(PhysicsHandle),
  opt(ChildOf),
]);

// Messages expire after two Steps, which can pass without a fixed update; this runs every Step.
const collect = defineSystem({
  id: "icicle.jolt.collect",
  on: First,
  params: {
    s: res(Backend),
    added3d: readMessages(added(RigidBody)),
    added2d: readMessages(added(RigidBody2D)),
    removed3d: readMessages(removed(RigidBody)),
    removed2d: readMessages(removed(RigidBody2D)),
    addedJoints: readMessages(added(PhysicsJoint)),
    removedJoints: readMessages(removed(PhysicsJoint)),
    addedChars: readMessages(added(CharacterController)),
    removedChars: readMessages(removed(CharacterController)),
    addedChars2d: readMessages(added(CharacterController2D)),
    removedChars2d: readMessages(removed(CharacterController2D)),
  },
  run({
    s,
    added3d,
    added2d,
    removed3d,
    removed2d,
    addedJoints,
    removedJoints,
    addedChars,
    removedChars,
    addedChars2d,
    removedChars2d,
  }) {
    for (const messages of [added3d, added2d, removed3d, removed2d])
      for (const { entity } of messages) s.touched.add(entity);
    for (const messages of [addedJoints, removedJoints])
      for (const { entity } of messages) s.touchedJoints.add(entity);
    for (const messages of [addedChars, removedChars, addedChars2d, removedChars2d])
      for (const { entity } of messages) s.touchedChars.add(entity);
  },
});

/** Tears down a Jolt body after detaching any dependent joints so no dangling body pointer remains. */
function removeBody(
  s: State,
  entity: Entity,
  handle: number,
  resetHandle: (entity: Entity) => void,
): void {
  const index = handle & INDEX;
  const id = s.ids[index] as Jolt.BodyID;
  s.joints.onBodyRemoving(entity);
  s.bodyInterface.RemoveBody(id);
  s.bodyInterface.DestroyBody(id);
  s.jolt.destroy(id);
  s.ids[index] = s.entities[index] = s.built[index] = undefined;
  s.handles.delete(entity);
  s.kinematic.delete(entity);
  s.channel.removeBody(handle);
  resetHandle(entity);
}

type XYZ = [number, number, number];
type RigidBodyValue = { readonly kind: string };

/** Puts a Transform's pose in the Physics World's terms into `s.r` and `s.q`; 2D ones lie at z = 0. */
function poseOf(s: State, t: Readonly<Transform>, planar: boolean): void {
  const [x, y, z] = t.translation;
  s.r.Set(x, y, planar ? 0 : z);
  s.q.Set(...(planar ? aboutZ(angle2d(t)) : t.rotation));
}

/** A 2D vector and an amount about Z, as 3D linear and angular vectors. */
const lift = (xy: readonly number[], about: number): [XYZ, XYZ] => [
  [xy[0] as number, xy[1] as number, 0],
  [0, 0, about],
];

const prepare = defineSystem({
  id: "icicle.jolt.prepare",
  params: {
    s: res(Backend),
    log: logger(),
    gravity: res(Gravity),
    bodies,
    bodies2d,
    handles: query([write(PhysicsHandle)]),
    // Moving to another Archetype counts as a change, so these see any Component come or go.
    changedBodies: query([], { changed: [RigidBody] }),
    changedColliders: query([], { with: [RigidBody], changed: [Collider] }),
    changedBodies2d: query([], { changed: [RigidBody2D] }),
    changedColliders2d: query([], { with: [RigidBody2D], changed: [Collider2D] }),
    moved: query([read(RigidBody), read(Transform)], { changed: [Transform] }),
    moved2d: query([read(RigidBody2D), read(Transform)], { changed: [Transform] }),
    pushed: query([read(RigidBody), read(Velocity)], { changed: [Velocity] }),
    pushed2d: query([read(RigidBody2D), read(Velocity2D)], { changed: [Velocity2D] }),
    poses: query([read(Transform)]),
    forces: query([read(RigidBody), read(ExternalForce)]),
    forces2d: query([read(RigidBody2D), read(ExternalForce2D)]),
    impulses: query([read(RigidBody), write(ExternalImpulse)], { changed: [ExternalImpulse] }),
    impulses2d: query([read(RigidBody2D), write(ExternalImpulse2D)], {
      changed: [ExternalImpulse2D],
    }),
    chars: query([read(CharacterController), read(CharacterMove), read(Transform), opt(ChildOf)]),
    chars2d: query([
      read(CharacterController2D),
      read(CharacterMove2D),
      read(Transform),
      opt(ChildOf),
    ]),
    jointRows: query([read(PhysicsJoint)]),
    changedJoints: query([], { changed: [PhysicsJoint] }),
    fixed: res(FixedTime),
  },
  run({ s, log, gravity, handles, poses, fixed, ...q }) {
    const J = s.jolt;
    const bi = s.bodyInterface;
    const [gx, gy, gz] = gravity.value;
    s.v.Set(gx, gy, gz);
    s.physicsSystem.SetGravity(s.v);

    const { touched, refused, created } = s;
    q.changedBodies.forEach((e) => void touched.add(e));
    q.changedColliders.forEach((e) => void touched.add(e));
    q.changedBodies2d.forEach((e) => void touched.add(e));
    q.changedColliders2d.forEach((e) => void touched.add(e));
    /** What the Entity's Components say its body is; undefined while they do not make one up. */
    const wanted = (e: Entity): Optional<Wanted> => {
      const row = q.bodies.get(e);
      if (row) {
        const [body, collider, t, vel, { handle }, parent] = row;
        const velocity = [vel.linear, vel.angular] as const;
        return { planar: false, body, collider, t, velocity, handle, parent };
      }
      const row2d = q.bodies2d.get(e);
      if (!row2d) return undefined;
      const [body, collider, t, vel, { handle }, parent] = row2d;
      const velocity = lift(vel.linear, vel.angular);
      return { planar: true, body, collider, t, velocity, handle, parent };
    };

    // A body goes when its Components no longer make it up, or make up another one.
    let removedAnyBody = false;
    for (const entity of touched) {
      const handle = s.handles.get(entity);
      if (handle === undefined) continue;
      const index = handle & INDEX;
      const now = wanted(entity);
      if (now && !now.parent && s.built[index] === builtFrom(now)) {
        // Taken away and added again, it names no body.
        if (now.handle !== handle) (handles.get(entity) as [PhysicsHandle])[0].handle = handle;
        continue;
      }
      removeBody(s, entity, handle, (e) => {
        const row = handles.get(e);
        if (row) row[0].handle = NO_BODY;
      });
      removedAnyBody = true;
    }

    created.clear();
    const full = () => s.physicsSystem.GetNumBodies() >= s.physicsSystem.GetMaxBodies();
    /** Builds the Entity's body; gives why it does not, if so. */
    const build = (entity: Entity, from: Wanted): Optional<string> => {
      const { planar, body, collider, t, parent } = from;
      const [linear, angular] = from.velocity;
      if (parent)
        return "A Rigid Body must be a root Entity; it gets no body in the Physics World.";
      if (full()) return FULL;
      const layer = objectLayer(s, planar, body.kind !== "static", collider.layers, collider.mask);
      if (layer === undefined)
        return `The Physics World has no object layer left for layers ${collider.layers} with mask ${collider.mask}.`;
      const shape =
        "vertices" in collider ? shape2dOf(J, collider, s.v) : shapeOf(J, collider, s.v);
      if (!shape)
        return "A polygon Collider2D needs at least three corners that are not on one line.";
      poseOf(s, t, planar);
      const motion =
        body.kind === "dynamic"
          ? J.EMotionType_Dynamic
          : body.kind === "kinematic"
            ? J.EMotionType_Kinematic
            : J.EMotionType_Static;
      shape.SetDensity(collider.density);
      const settings = new J.BodyCreationSettings(shape, s.r, s.q, motion, layer);
      s.v.Set(...(linear as XYZ));
      settings.mLinearVelocity = s.v;
      s.v.Set(...(angular as XYZ));
      settings.mAngularVelocity = s.v;
      if (planar) settings.mAllowedDOFs = J.EAllowedDOFs_Plane2D;
      settings.mFriction = collider.friction;
      settings.mRestitution = collider.restitution;
      const sensor = (collider.flags & ColliderFlags.sensor) !== 0;
      settings.mIsSensor = sensor;
      // A Sensor also sees static and kinematic bodies.
      settings.mCollideKinematicVsNonDynamic = sensor;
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
      shape.Release();
      const id = made.GetID();
      const index = id.GetIndex();
      const h = id.GetIndexAndSequenceNumber();
      s.ids[index] = new J.BodyID(h);
      s.entities[index] = entity;
      s.built[index] = builtFrom(from);
      s.planar[index] = planar;
      s.handles.set(entity, h);
      s.channel.setReported(h, collider.flags);
      if (body.kind === "kinematic") s.kinematic.add(entity);
      (handles.get(entity) as [PhysicsHandle])[0].handle = h;
      s.last.set([...t.translation, ...t.rotation, ...linear, ...angular], index * LAST);
      created.push_back(s.ids[index] as Jolt.BodyID);
      return undefined;
    };
    // Nothing touches a Rigid Body that waits for room.
    if (!full()) for (const [entity, why] of refused) if (why === FULL) touched.add(entity);
    for (const entity of touched) {
      if (s.handles.has(entity)) continue;
      const now = wanted(entity);
      const why = now && build(entity, now);
      if (why === undefined) refused.delete(entity);
      else if (refused.get(entity) !== why) {
        refused.set(entity, why);
        log.warn(why, { entity });
      }
    }
    touched.clear();
    if (!created.empty()) {
      // Adding the new bodies as one batch builds a better broad phase than one at a time.
      const n = created.size();
      const add = bi.AddBodiesPrepare(created.data(), n);
      bi.AddBodiesFinalize(created.data(), n, add, J.EActivation_Activate);
    }

    // Change detection marks whole Chunks, so only a bitwise difference from what the Physics
    // World last had counts as a change; anything else would wake bodies that did not move.
    const { last, v, w, ids } = s;
    const move = (body: RigidBodyValue, t: Readonly<Transform>, e: Entity) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind === "kinematic") return;
      const o = (h & INDEX) * LAST;
      if (same(t.translation, last, o) && same(t.rotation, last, o + 3)) return;
      last.set(t.translation, o);
      last.set(t.rotation, o + 3);
      poseOf(s, t, s.planar[h & INDEX] as boolean);
      const activation =
        body.kind === "dynamic" ? J.EActivation_Activate : J.EActivation_DontActivate;
      bi.SetPositionAndRotation(ids[h & INDEX] as Jolt.BodyID, s.r, s.q, activation);
    };
    q.moved.forEach(move);
    q.moved2d.forEach(move);
    const push = (body: RigidBodyValue, [linear, angular]: [XYZ, XYZ], e: Entity) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind !== "dynamic") return;
      const o = (h & INDEX) * LAST;
      if (same(linear, last, o + 7) && same(angular, last, o + 10)) return;
      last.set(linear, o + 7);
      last.set(angular, o + 10);
      v.Set(...linear);
      w.Set(...angular);
      bi.SetLinearAndAngularVelocity(ids[h & INDEX] as Jolt.BodyID, v, w);
    };
    q.pushed.forEach((body, vel, e) => {
      push(body, [vel.linear, vel.angular], e);
    });
    q.pushed2d.forEach((body, vel, e) => {
      push(body, lift(vel.linear, vel.angular), e);
    });
    const force = (body: RigidBodyValue, [f, torque]: [XYZ, XYZ], e: Entity) => {
      const h = s.handles.get(e);
      if (h === undefined || body.kind !== "dynamic" || [...f, ...torque].every((x) => x === 0))
        return;
      v.Set(...f);
      w.Set(...torque);
      bi.AddForceAndTorque(ids[h & INDEX] as Jolt.BodyID, v, w, J.EActivation_Activate);
    };
    q.forces.forEach((body, f, e) => {
      force(body, [f.force, f.torque], e);
    });
    q.forces2d.forEach((body, f, e) => {
      force(body, lift(f.force, f.torque), e);
    });
    /** Gives whether it applied a nonzero impulse, which the caller then clears. */
    const impulse = (body: RigidBodyValue, [linear, angular]: [XYZ, XYZ], e: Entity) => {
      const h = s.handles.get(e);
      if (
        h === undefined ||
        body.kind !== "dynamic" ||
        [...linear, ...angular].every((x) => x === 0)
      )
        return false;
      const id = ids[h & INDEX] as Jolt.BodyID;
      v.Set(...linear);
      w.Set(...angular);
      bi.AddImpulse(id, v);
      bi.AddAngularImpulse(id, w);
      return true;
    };
    q.impulses.forEach((body, i, e) => {
      if (impulse(body, [i.linear, i.angular], e)) i.linear = i.angular = [0, 0, 0];
    });
    q.impulses2d.forEach((body, i, e) => {
      if (!impulse(body, lift(i.linear, i.angular), e)) return;
      i.linear = [0, 0];
      i.angular = 0;
    });
    // Moving to where it already is stops a kinematic body without waking it.
    for (const e of s.kinematic) {
      const row = poses.get(e);
      if (!row) continue;
      const h = s.handles.get(e) as number;
      poseOf(s, row[0], s.planar[h & INDEX] as boolean);
      bi.MoveKinematic(ids[h & INDEX] as Jolt.BodyID, s.r, s.q, fixed.step);
    }

    // Reconcile joints after all new/rebuilt bodies exist in Jolt.
    q.changedJoints.forEach((e) => void s.touchedJoints.add(e));
    const bodiesChanged = removedAnyBody || !created.empty();
    s.joints.sync(s.touchedJoints, (e) => q.jointRows.get(e)?.[0], bodiesChanged);
    s.touchedJoints.clear();

    // Remove characters that despawned or lost their component, then latch live root characters.
    for (const e of s.touchedChars) {
      if (!q.chars.get(e) && !q.chars2d.get(e)) {
        s.characters.remove(e);
        s.refusedChars.delete(e);
      }
    }
    s.touchedChars.clear();

    const childCharWarning =
      "A CharacterController must be a root Entity; it gets no character in the Physics World.";
    q.chars.forEach((c, m, t, parent, e) => {
      if (parent) {
        s.characters.remove(e);
        if (s.refusedChars.get(e) !== childCharWarning) {
          s.refusedChars.set(e, childCharWarning);
          log.warn(childCharWarning, { entity: e });
        }
        return;
      }
      s.refusedChars.delete(e);
      s.characters.prepare(
        e,
        false,
        c,
        t.translation,
        m.velocity[0],
        m.velocity[1],
        m.velocity[2],
        m.flags,
      );
    });
    q.chars2d.forEach((c, m, t, parent, e) => {
      if (parent) {
        s.characters.remove(e);
        if (s.refusedChars.get(e) !== childCharWarning) {
          s.refusedChars.set(e, childCharWarning);
          log.warn(childCharWarning, { entity: e });
        }
        return;
      }
      s.refusedChars.delete(e);
      s.characters.prepare(e, true, c, t.translation, m.velocity[0], m.velocity[1], 0, m.flags);
    });
  },
});

const step = defineSystem({
  id: "icicle.jolt.step",
  params: { w: world() },
  run({ w }) {
    const s = w.resource(Backend) as State;
    const dt = w.resource(FixedTime).step;
    const grav = w.resource(Gravity).value;
    s.characterResults = s.characters.step(dt, [grav[0], grav[1], grav[2]]);
    s.joltInterface.Step(dt, w.resource(PhysicsSettings).collisionSteps);
  },
});

const writeback = defineSystem({
  id: "icicle.jolt.writeback",
  params: {
    s: res(Backend),
    bodies: query([read(RigidBody), write(Transform), write(Velocity)]),
    bodies2d: query([read(RigidBody2D), write(Transform), write(Velocity2D)]),
    chars: query([
      read(CharacterController),
      write(Transform),
      write(CharacterState),
      write(CharacterMove),
    ]),
    chars2d: query([
      read(CharacterController2D),
      write(Transform),
      write(CharacterState2D),
      write(CharacterMove2D),
    ]),
    started: writeMessages(CollisionStarted),
    ended: writeMessages(CollisionEnded),
  },
  run({ s, bodies, bodies2d, chars, chars2d, started, ended }) {
    for (const resChar of s.characterResults) {
      if (resChar.planar) {
        const row = chars2d.get(resChar.entity);
        if (!row) continue;
        const [, t, st, mv] = row;
        t.translation = resChar.position;
        st.groundState = resChar.groundState;
        st.groundNormal = [resChar.groundNormal[0], resChar.groundNormal[1]];
        st.groundVelocity = [resChar.groundVelocity[0], resChar.groundVelocity[1]];
        st.velocity = [resChar.velocity[0], resChar.velocity[1]];
        if (mv.flags !== 0) mv.flags = 0;
      } else {
        const row = chars.get(resChar.entity);
        if (!row) continue;
        const [, t, st, mv] = row;
        t.translation = resChar.position;
        st.groundState = resChar.groundState;
        st.groundNormal = resChar.groundNormal;
        st.groundVelocity = resChar.groundVelocity;
        st.velocity = resChar.velocity;
        if (mv.flags !== 0) mv.flags = 0;
      }
    }
    const { started: starts, ended: ends, asleep } = s.channel.drain(s.entityOf);
    for (const m of starts) started.write(m);
    for (const m of ends) ended.write(m);
    const { jolt: J, bodyInterface: bi, active, r, q, v, w, last } = s;
    const writeBack = (id: Jolt.BodyID) => {
      const index = id.GetIndex();
      const e = s.entities[index] as Entity;
      const o = index * LAST;
      bi.GetLinearAndAngularVelocity(id, v, w);
      if (s.planar[index]) {
        const row = bodies2d.get(e);
        if (!row) return;
        const [body, t, vel] = row;
        if (body.kind === "dynamic") {
          // A 2D body keeps its depth: the Physics World holds it at z = 0.
          bi.GetPositionAndRotation(id, r, q);
          t.translation = [r.GetX(), r.GetY(), t.translation[2]];
          t.rotation = [0, 0, q.GetZ(), q.GetW()];
          last.set(t.translation, o);
          last.set(t.rotation, o + 3);
        }
        vel.linear = [v.GetX(), v.GetY()];
        vel.angular = w.GetZ();
        last.set([...vel.linear, 0, 0, 0, vel.angular], o + 7);
        return;
      }
      const row = bodies.get(e);
      if (!row) return;
      const [body, t, vel] = row;
      if (body.kind === "dynamic") {
        bi.GetPositionAndRotation(id, r, q);
        t.translation = [r.GetX(), r.GetY(), r.GetZ()];
        t.rotation = [q.GetX(), q.GetY(), q.GetZ(), q.GetW()];
        last.set(t.translation, o);
        last.set(t.rotation, o + 3);
      }
      vel.linear = [v.GetX(), v.GetY(), v.GetZ()];
      vel.angular = [w.GetX(), w.GetY(), w.GetZ()];
      last.set(vel.linear, o + 7);
      last.set(vel.angular, o + 10);
    };
    active.clear();
    s.physicsSystem.GetActiveBodies(J.EBodyType_RigidBody, active);
    for (let i = 0; i < active.size(); i++) writeBack(active.at(i));
    // Bodies that fell asleep in this step moved in it too; Jolt has stopped them.
    for (const h of asleep)
      if (s.entityOf(h) !== undefined) writeBack(s.ids[h & INDEX] as Jolt.BodyID);
  },
});
