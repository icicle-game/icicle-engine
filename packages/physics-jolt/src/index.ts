import {
  added,
  angle2d,
  ChildOf,
  type ComponentValue,
  definePlugin,
  type Entity,
  First,
  FixedTime,
  IcicleError,
  InspectionMethodKind,
  logger,
  type MessageWriter,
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
  writeMessages,
} from "@icicle-engine/core";
import {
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
  PhysicsHandle,
  PhysicsPlugin,
  PhysicsQueries,
  PhysicsSettings,
  physicsBody,
  physicsStats,
  RigidBody,
  RigidBody2D,
  RigidBodyFlags,
  Velocity,
  Velocity2D,
} from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";
import {
  ADDED,
  type CollectorParams,
  collectorScript,
  DEACTIVATED,
  installCollector,
  RECORD,
} from "./collector.ts";
import { aboutZ, joltQueries, shape2dOf, shapeOf } from "./queries.ts";

type JoltModule = typeof Jolt;
/** What the official builds have that their types leave out. */
type JoltExtras = {
  _webidl_malloc(bytes: number): number;
  _webidl_free(pointer: number): void;
  configureWorkerScripts(url: string, params: unknown): void;
};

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
/** How many contact and activation records one Physics Step keeps; more are dropped and counted. */
const RECORDS = 16384;

/** Two bodies in contact whose collision is reported, `a` < `b`. */
interface Touch {
  readonly a: Entity;
  readonly b: Entity;
  readonly flags: number;
  /** Handles of a and b. */
  readonly handles: readonly [number, number];
  /** Contacts between their sub-shapes. */
  contacts: number;
}

interface State extends JoltPhysics {
  readonly joltInterface: Jolt.JoltInterface;
  /** By body index. */
  readonly ids: (Jolt.BodyID | undefined)[];
  /** By body index. */
  readonly entities: (Entity | undefined)[];
  /** By body index: the RigidBody and Collider it was built from. */
  readonly built: (string | undefined)[];
  /** By body index: whether it is a 2D Rigid Body. */
  readonly planar: boolean[];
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
  readonly contacts: Jolt.ContactListenerJS;
  readonly activation: Jolt.BodyActivationListenerJS;
  readonly collector: CollectorParams;
  /** By the two handles, lower first. */
  readonly touching: Map<string, Touch>;
  /** Pairs whose body this prepare removed; they end at the next writeback. */
  readonly ended: Touch[];
  /** Records dropped because a Physics Step had more than the buffer holds. */
  dropped: number;
}

const Backend: ObjectResource<State> = objectResource<State>("icicle.jolt.Jolt", 1, {
  state: false,
});
/** The Physics World the Jolt Backend loaded at start. */
export const JoltWorld: ObjectResource<JoltPhysics> = Backend;

// Destroying a JoltInterface tears down its Wasm instance's global Factory, so an instance serves one
// App at a time. A disposed App's instance goes to the next App: a multithread instance starts 16
// pthreads that never exit, so a fresh one per App costs a second of CPU and leaks the threads.
const idle: Record<JoltPhysics["build"], (JoltModule & JoltExtras)[]> = {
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
): number | undefined {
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

/** The values a body is built from, to compare with later ones. */
const builtFrom = (body: object, collider: object, planar: boolean): string =>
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
  build(app, config) {
    app.add(ResourceKind, Backend);
    app.addSystems(First, [collect]);
    app.replace(SystemKind, "icicle.physics.prepare", prepare);
    app.replace(SystemKind, "icicle.physics.step", step);
    app.replace(SystemKind, "icicle.physics.writeback", writeback);
    if (!config.interpolate)
      for (const id of ["icicle.physics.record", "icicle.physics.interpolate"])
        app.disable(SystemKind, id);
    app.replace(InspectionMethodKind, physicsBody.id, { ...physicsBody, handle: describeBody });
    app.replace(InspectionMethodKind, physicsStats.id, { ...physicsStats, handle: stats });
  },
  async start({ world, host }, config) {
    const multithread =
      config.build === "multithread" ||
      (config.build === "auto" && host.sharedMemory && host.threads);
    const build = multithread ? "multithread" : "singlethread";
    const J =
      idle[build].pop() ??
      ((await (multithread
        ? await import("jolt-physics/wasm-multithread")
        : await import("jolt-physics/wasm")
      ).default()) as JoltModule & JoltExtras);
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
    const contacts = new J.ContactListenerJS();
    const activation = new J.BodyActivationListenerJS();
    const records = J._webidl_malloc(4 + RECORDS * RECORD * 4);
    const reports = J._webidl_malloc(config.maxBodies);
    const started = J._webidl_malloc(4);
    J.HEAPU32[records >> 2] = 0;
    J.HEAPU32[started >> 2] = 0;
    J.HEAPU8.fill(0, reports, reports + config.maxBodies);
    const collector: CollectorParams = {
      contacts: J.getPointer(contacts),
      activation: J.getPointer(activation),
      records,
      capacity: RECORDS,
      reports,
      started,
    };
    installCollector(J, collector);
    if (multithread) J.configureWorkerScripts(collectorScript, collector);
    const joltInterface = new J.JoltInterface(settings);
    for (const o of [settings, anyMoving, ...broadPhaseLayers]) J.destroy(o);
    // A Jolt thread that cannot import the collector never starts, and Jolt silently does without it.
    for (let tries = 0; Atomics.load(J.HEAPU32, started >> 2) < workerThreads + 1; tries++) {
      if (tries === 1500) {
        const ready = Atomics.load(J.HEAPU32, started >> 2) - 1;
        throw new Error(
          `Only ${ready} of ${workerThreads} Jolt worker threads started: each imports the contact collector from a data: URL, which a Content Security Policy without data: in script-src forbids.`,
        );
      }
      await new Promise((resolve) => setTimeout(resolve, 10));
    }

    const physicsSystem = joltInterface.GetPhysicsSystem();
    physicsSystem.SetContactListener(contacts);
    physicsSystem.SetBodyActivationListener(activation);
    // Jolt lets resting bodies sink 2 cm by default; keep it under 1 cm.
    const tuning = physicsSystem.GetPhysicsSettings();
    tuning.mPenetrationSlop = 0.005;
    physicsSystem.SetPhysicsSettings(tuning);
    const entities: (Entity | undefined)[] = [];
    const state: State = {
      jolt: J,
      physicsSystem,
      bodyInterface: physicsSystem.GetBodyInterface(),
      build,
      workerThreads,
      entityOf: (handle) => {
        const e = entities[handle & INDEX];
        return e !== undefined && state.handles.get(e) === handle ? e : undefined;
      },
      joltInterface,
      ids: [],
      entities,
      built: [],
      planar: [],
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
      contacts,
      activation,
      collector,
      touching: new Map(),
      ended: [],
      dropped: 0,
    };
    world.insertResource(Backend, state);
    world.insertResource(
      PhysicsQueries,
      joltQueries({
        jolt: J,
        physicsSystem,
        entityOf: state.entityOf,
        // Each (layers, mask) combination has four object layers.
        layersOf: (id) =>
          state.collisionLayers[state.bodyInterface.GetObjectLayer(id) >> 2]?.[0] ?? 0,
        planar: (id) => state.planar[id.GetIndex()] === true,
      }),
    );
  },
  dispose({ world }) {
    const s = world.resource(Backend);
    if (!s) return;
    const J = s.jolt as JoltModule & JoltExtras;
    for (const id of s.ids) if (id) J.destroy(id);
    for (const o of [s.active, s.created, s.r, s.q, s.v, s.w, s.joltInterface, s.contacts])
      J.destroy(o);
    J.destroy(s.activation);
    J._webidl_free(s.collector.records);
    J._webidl_free(s.collector.reports);
    idle[s.build].push(J);
  },
});

const describeBody: (typeof physicsBody)["handle"] = ({ entity }, { world }) => {
  const s = world.resource(Backend);
  const h = s?.handles.get(entity);
  if (!s || h === undefined)
    throw new IcicleError(
      "icicle.bad_state",
      `Entity ${entity} has no body in the Physics World.`,
      {
        hint: "A Rigid Body needs a Collider and must be a root Entity; log.read tells why one was skipped.",
      },
    );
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
};

const stats: (typeof physicsStats)["handle"] = (_, { world }) => {
  const s = world.resource(Backend);
  if (!s) throw new IcicleError("icicle.bad_state", "The Jolt Backend has not started.");
  const ji = s.joltInterface;
  return {
    bodies: s.physicsSystem.GetNumBodies(),
    activeBodies: s.physicsSystem.GetNumActiveBodies(s.jolt.EBodyType_RigidBody),
    contacts: s.touching.size,
    droppedEvents: s.dropped,
    heapBytes: ji.sGetTotalMemory() - ji.sGetFreeMemory(),
    build: s.build,
    workerThreads: s.workerThreads,
  };
};

const bodies = query([
  read(RigidBody),
  read(Collider),
  read(Transform),
  read(Velocity),
  write(PhysicsHandle),
  opt(ChildOf),
]);
const bodies2d = query([
  read(RigidBody2D),
  read(Collider2D),
  read(Transform),
  read(Velocity2D),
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
    addedBodies2d: readMessages(added(RigidBody2D)),
    addedColliders2d: readMessages(added(Collider2D)),
    removedBodies2d: readMessages(removed(RigidBody2D)),
    removedColliders2d: readMessages(removed(Collider2D)),
  },
  ({ s, ...messages }) => {
    const { addedBodies, addedColliders, removedBodies, removedColliders } = messages;
    const { addedBodies2d, addedColliders2d, removedBodies2d, removedColliders2d } = messages;
    for (const { entity } of [
      ...removedBodies,
      ...removedColliders,
      ...removedBodies2d,
      ...removedColliders2d,
    ])
      s.removed.add(entity);
    for (const { entity } of [
      ...addedBodies,
      ...addedColliders,
      ...addedBodies2d,
      ...addedColliders2d,
    ])
      s.added.add(entity);
  },
);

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

const prepare = system(
  "icicle.jolt.prepare",
  {
    s: res(Backend),
    log: logger(),
    gravity: res(Gravity),
    bodies,
    bodies2d,
    handles: query([write(PhysicsHandle)]),
    changedBodies: query([read(RigidBody), read(Collider)], { changed: [RigidBody] }),
    changedColliders: query([read(RigidBody), read(Collider)], { changed: [Collider] }),
    changedBodies2d: query([read(RigidBody2D), read(Collider2D)], { changed: [RigidBody2D] }),
    changedColliders2d: query([read(RigidBody2D), read(Collider2D)], { changed: [Collider2D] }),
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
    fixed: res(FixedTime),
  },
  ({ s, log, gravity, handles, poses, fixed, ...q }) => {
    const J = s.jolt;
    const bi = s.bodyInterface;
    const [gx, gy, gz] = gravity.value;
    s.v.Set(gx, gy, gz);
    s.physicsSystem.SetGravity(s.v);

    // A body built from other values than its components now have is built again.
    const rebuilt = new Set<Entity>();
    const check = (planar: boolean) => (body: object, collider: object, e: Entity) => {
      const h = s.handles.get(e);
      if (h !== undefined && s.built[h & INDEX] !== builtFrom(body, collider, planar))
        rebuilt.add(e);
    };
    q.changedBodies.forEach(check(false));
    q.changedColliders.forEach(check(false));
    q.changedBodies2d.forEach(check(true));
    q.changedColliders2d.forEach(check(true));
    for (const entity of [...s.removed, ...rebuilt]) {
      const handle = s.handles.get(entity);
      if (handle === undefined) continue;
      const index = handle & INDEX;
      const id = s.ids[index] as Jolt.BodyID;
      bi.RemoveBody(id);
      bi.DestroyBody(id);
      J.destroy(id);
      s.ids[index] = s.entities[index] = s.built[index] = undefined;
      s.handles.delete(entity);
      s.kinematic.delete(entity);
      J.HEAPU8[s.collector.reports + index] = 0;
      // Its collisions end now rather than whenever Jolt reports the contacts gone.
      for (const [key, touch] of s.touching) {
        if (!touch.handles.includes(handle)) continue;
        s.touching.delete(key);
        s.ended.push(touch);
      }
      const row = handles.get(entity);
      if (row) row[0].handle = NO_BODY;
    }

    const { created } = s;
    created.clear();
    s.removed.clear();
    /** Builds the body of a Rigid Body and its Collider; gives whether it did. */
    const build = (
      entity: Entity,
      planar: boolean,
      body: ComponentValue<typeof RigidBody>,
      collider: ComponentValue<typeof Collider> | ComponentValue<typeof Collider2D>,
      t: Readonly<Transform>,
      [linear, angular]: readonly [readonly number[], readonly number[]],
      handle: { handle: number },
      parent: unknown,
    ): void => {
      if (parent) {
        log.warn("A Rigid Body must be a root Entity; it gets no body in the Physics World.", {
          entity,
        });
        return;
      }
      const moving = body.kind !== "static";
      const layer = objectLayer(s, planar, moving, collider.layers, collider.mask);
      if (layer === undefined) {
        log.warn("The Physics World has no object layer left for this Collider combination.", {
          entity,
          layers: collider.layers,
          mask: collider.mask,
        });
        return;
      }
      const shape =
        "vertices" in collider ? shape2dOf(J, collider, s.v) : shapeOf(J, collider, s.v);
      if (!shape) {
        log.warn("A polygon Collider2D needs at least three corners that are not on one line.", {
          entity,
        });
        return;
      }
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
      if (J.getPointer(made) === 0) {
        log.warn("The Physics World is full; this Rigid Body gets no body.", { entity });
        return;
      }
      const id = made.GetID();
      const index = id.GetIndex();
      const h = id.GetIndexAndSequenceNumber();
      s.ids[index] = new J.BodyID(h);
      s.entities[index] = entity;
      s.built[index] = builtFrom(body, collider, planar);
      s.planar[index] = planar;
      s.handles.set(entity, h);
      J.HEAPU8[s.collector.reports + index] =
        collider.flags & (ColliderFlags.sensor | ColliderFlags.events);
      if (body.kind === "kinematic") s.kinematic.add(entity);
      handle.handle = h;
      s.last.set([...t.translation, ...t.rotation, ...linear, ...angular], index * LAST);
      created.push_back(s.ids[index] as Jolt.BodyID);
    };
    // Spawning gives both Lifecycle Messages; each Entity is tried once.
    const added = new Set([...s.added, ...rebuilt]);
    s.added.clear();
    for (const entity of added) {
      if (s.handles.has(entity)) continue;
      const row = q.bodies.get(entity);
      if (row) {
        const [body, collider, t, vel, handle, parent] = row;
        build(entity, false, body, collider, t, [vel.linear, vel.angular], handle, parent);
        continue;
      }
      const row2d = q.bodies2d.get(entity);
      if (!row2d) continue;
      const [body, collider, t, vel, handle, parent] = row2d;
      build(entity, true, body, collider, t, lift(vel.linear, vel.angular), handle, parent);
    }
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
  },
);

const step = system("icicle.jolt.step", { w: world() }, ({ w }) => {
  const s = w.resource(Backend) as State;
  s.joltInterface.Step(w.resource(FixedTime).step, w.resource(PhysicsSettings).collisionSteps);
});

/** Turns the step's contact records into sorted Collision Messages; gives the bodies that fell asleep. */
function collisions(
  s: State,
  started: MessageWriter<typeof CollisionStarted>,
  ended: MessageWriter<typeof CollisionEnded>,
): number[] {
  const { HEAPU32, HEAPF32, HEAPU8 } = s.jolt;
  const { records, capacity, reports } = s.collector;
  const count = Atomics.exchange(HEAPU32, records >> 2, 0);
  s.dropped += Math.max(0, count - capacity);
  // Net contacts gained by each pair, and where its first new contact is.
  const changes = new Map<string, { h1: number; h2: number; net: number; at: number }>();
  const asleep: number[] = [];
  for (let i = 0; i < Math.min(count, capacity); i++) {
    const at = (records >> 2) + 1 + i * RECORD;
    const [kind, h1, h2] = HEAPU32.subarray(at, at + 3) as unknown as [number, number, number];
    if (kind === DEACTIVATED) {
      asleep.push(h1);
      continue;
    }
    const key = h1 < h2 ? `${h1} ${h2}` : `${h2} ${h1}`;
    const change = changes.get(key) ?? { h1, h2, net: 0, at: -1 };
    changes.set(key, change);
    if (kind !== ADDED) {
      change.net--;
      continue;
    }
    change.net++;
    if (change.at < 0) Object.assign(change, { h1, h2, at });
  }

  type XYZ = [number, number, number];
  const xyz = (at: number, sign: number): XYZ => [
    sign * (HEAPF32[at] as number),
    sign * (HEAPF32[at + 1] as number),
    sign * (HEAPF32[at + 2] as number),
  ];
  const starts: { a: Entity; b: Entity; point: XYZ; normal: XYZ; flags: number }[] = [];
  const ends = s.ended.splice(0);
  for (const [key, { h1, h2, net, at }] of changes) {
    const touch = s.touching.get(key);
    if (touch) {
      touch.contacts += net;
      if (touch.contacts <= 0) {
        s.touching.delete(key);
        ends.push(touch);
      }
      continue;
    }
    const e1 = s.entityOf(h1);
    const e2 = s.entityOf(h2);
    // Gone bodies' pairs already ended when they were removed.
    if (net <= 0 || e1 === undefined || e2 === undefined) continue;
    const flags =
      ((HEAPU8[reports + (h1 & INDEX)] as number) | (HEAPU8[reports + (h2 & INDEX)] as number)) &
      ColliderFlags.sensor;
    const flip = e2 < e1 ? -1 : 1;
    const [a, b] = flip > 0 ? [e1, e2] : [e2, e1];
    s.touching.set(key, { a, b, flags, handles: [h1, h2], contacts: net });
    starts.push({
      a,
      b,
      // shortcut: with several new sub-shape contacts in one step, which one gives the point
      // depends on thread timing; compound Colliders will need the pick made deterministic.
      point: xyz(at + 3, 1),
      normal: xyz(at + 6, flip),
      flags,
    });
  }
  const byPair = (x: { a: Entity; b: Entity }, y: { a: Entity; b: Entity }) =>
    x.a - y.a || x.b - y.b;
  for (const m of starts.sort(byPair)) started.write(m);
  for (const { a, b, flags } of ends.sort(byPair)) ended.write({ a, b, flags });
  return asleep;
}

const writeback = system(
  "icicle.jolt.writeback",
  {
    s: res(Backend),
    bodies: query([read(RigidBody), write(Transform), write(Velocity)]),
    bodies2d: query([read(RigidBody2D), write(Transform), write(Velocity2D)]),
    started: writeMessages(CollisionStarted),
    ended: writeMessages(CollisionEnded),
  },
  ({ s, bodies, bodies2d, started, ended }) => {
    const asleep = collisions(s, started, ended);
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
);
