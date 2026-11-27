import {
  type App,
  type Entity,
  IcicleError,
  type InspectionMethod,
  inspectionMethod,
  type Optional,
  schema,
} from "@icicle-engine/core";
import { PhysicsQueries, type QueryFilter, type QueryHit, type QueryHit2D } from "./queries.ts";

const numbers = schema.array(schema.number());
const dim = schema.optional(schema.enum("3d", "2d"));
const filterParams = {
  /** Collision Layers to see; all by default. */
  mask: schema.optional(schema.integer()),
  exclude: schema.optional(schema.array(schema.integer())),
};
const shapeParams = {
  shape: schema.object({
    shape: schema.enum("box", "sphere", "capsule", "cylinder", "circle", "polygon"),
    halfExtents: schema.optional(numbers),
    radius: schema.optional(schema.number()),
    halfHeight: schema.optional(schema.number()),
    vertices: schema.optional(schema.array(numbers)),
  }),
  /** `rotation` is a 3D pose's quaternion and `angle` a 2D pose's radians; both default to none. */
  pose: schema.object({
    translation: numbers,
    rotation: schema.optional(numbers),
    angle: schema.optional(schema.number()),
  }),
};
const hits = schema.object({
  hits: schema.array(
    schema.object({
      entity: schema.integer(),
      distance: schema.number(),
      point: numbers,
      normal: numbers,
    }),
  ),
});

type Dim = Optional<"3d" | "2d">;

const plain = (h: QueryHit | QueryHit2D) => ({ ...h, point: [...h.point], normal: [...h.normal] });
type Filter = { mask?: Optional<number>; exclude?: Optional<number[]> };

/** The Backend's Physics Queries, which answer only in Play Mode once a Backend has started. */
function queriesOf(app: App): PhysicsQueries {
  if (app.mode === "edit")
    throw new IcicleError("icicle.bad_state", "Physics Queries do not run in Edit Mode.");
  const pq = app.world.resource(PhysicsQueries);
  if (!pq)
    throw new IcicleError("icicle.bad_state", "No physics Backend has started.", {
      hint: "Add a Plugin that provides icicle.physics, such as icicle.jolt.",
    });
  return pq;
}

const invalid = (path: string, must: string) =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" must ${must}.`, { path });

/** A vector param of the length its dimension needs, typed to pass as either. */
function vec(v: readonly number[], d: Dim, path: string): never {
  const n = d === "2d" ? 2 : 3;
  if (v.length !== n) throw invalid(path, `have ${n} numbers`);
  return v as never;
}

const filterOf = ({ mask = 2 ** 32 - 1, exclude }: Filter): QueryFilter =>
  exclude ? { mask, exclude } : { mask };

/** A query shape of the dimension; sizes left out are a Collider's defaults. */
const shapeOf = (
  s: { shape: string; halfExtents?: Optional<number[]>; vertices?: Optional<number[][]> },
  d: Dim,
): never => {
  const shapes =
    d === "2d" ? ["circle", "box", "capsule", "polygon"] : ["box", "sphere", "capsule", "cylinder"];
  if (!shapes.includes(s.shape)) throw invalid("shape.shape", `be one of ${shapes.join(", ")}`);
  const halfExtents = vec(
    s.halfExtents ?? Array(d === "2d" ? 2 : 3).fill(0.5),
    d,
    "shape.halfExtents",
  );
  return { radius: 0.5, halfHeight: 0.5, ...s, halfExtents } as never;
};

const poseOf = (
  p: { translation: number[]; rotation?: Optional<number[]>; angle?: Optional<number> },
  d: Dim,
): never => {
  const translation = vec(p.translation, d, "pose.translation");
  if (d === "2d") return { translation, angle: p.angle ?? 0 } as never;
  const rotation = p.rotation ?? [0, 0, 0, 1];
  if (rotation.length !== 4) throw invalid("pose.rotation", "have 4 numbers");
  return { translation, rotation } as never;
};

const raycast = inspectionMethod({
  id: "physics.raycast",
  summary:
    "Casts a ray through the Physics World; gives the nearest hit, or with `all` every hit by distance.",
  effect: "read",
  params: schema.object({
    dim,
    origin: numbers,
    direction: numbers,
    maxDistance: schema.number(),
    all: schema.optional(schema.boolean()),
    ...filterParams,
  }),
  result: hits,
  handle: ({ dim: d, origin, direction, maxDistance, all, ...filter }, app) => {
    const pq = queriesOf(app);
    const o = vec(origin, d, "origin");
    const dir = vec(direction, d, "direction");
    const f = filterOf(filter);
    const found =
      d === "2d"
        ? all
          ? pq.raycastAll2d(o, dir, maxDistance, f)
          : pq.raycast2d(o, dir, maxDistance, f)
        : all
          ? pq.raycastAll(o, dir, maxDistance, f)
          : pq.raycast(o, dir, maxDistance, f);
    return { hits: (found === null ? [] : [found].flat()).map(plain) };
  },
});

const shapeCast = inspectionMethod({
  id: "physics.shape_cast",
  summary: "Sweeps a shape through the Physics World; gives the first hit, if any.",
  effect: "read",
  params: schema.object({
    dim,
    ...shapeParams,
    direction: numbers,
    maxDistance: schema.number(),
    ...filterParams,
  }),
  result: hits,
  handle: ({ dim: d, shape, pose, direction, maxDistance, ...filter }, app) => {
    const pq = queriesOf(app);
    const s = shapeOf(shape, d);
    const p = poseOf(pose, d);
    const f = filterOf(filter);
    const hit =
      d === "2d"
        ? pq.shapeCast2d(s, p, vec(direction, d, "direction"), maxDistance, f)
        : pq.shapeCast(s, p, vec(direction, d, "direction"), maxDistance, f);
    return { hits: hit ? [plain(hit)] : [] };
  },
});

const overlap = inspectionMethod({
  id: "physics.overlap",
  summary: "Gives the Entities whose Colliders overlap a shape, in ascending order.",
  effect: "read",
  params: schema.object({ dim, ...shapeParams, ...filterParams }),
  result: schema.object({ entities: schema.array(schema.integer()) }),
  handle: ({ dim: d, shape, pose, ...filter }, app) => {
    const pq = queriesOf(app);
    const s = shapeOf(shape, d);
    const p = poseOf(pose, d);
    return {
      entities:
        d === "2d" ? pq.overlap2d(s, p, filterOf(filter)) : pq.overlap(s, p, filterOf(filter)),
    };
  },
});

const xyz = schema.array(schema.number());
/** A Rigid Body as the Physics World has it. */
export interface PhysicsBody {
  readonly entity: Entity;
  /** Its PhysicsHandle. */
  readonly handle: number;
  readonly sleeping: boolean;
  /** Kilograms; 0 for static and kinematic bodies. */
  readonly mass: number;
  readonly translation: readonly number[];
  readonly rotation: readonly number[];
  readonly linear: readonly number[];
  readonly angular: readonly number[];
}

/** Counts that show how loaded the Physics World is. */
export interface PhysicsStats {
  readonly bodies: number;
  readonly activeBodies: number;
  /** Pairs of bodies in contact whose collisions are reported. */
  readonly contacts: number;
  /** Contact records a Physics Step had no room for, since start. */
  readonly droppedEvents: number;
  readonly heapBytes: number;
  /** Which build of the Backend runs, such as `multithread`. */
  readonly build: string;
  /** The Backend's worker threads that are running, besides the App Thread. */
  readonly workerThreads: number;
}

const undescribed = (what: string) => () => {
  throw new IcicleError("icicle.bad_state", `The physics Backend does not describe ${what}.`);
};

/** `physics.body`; a Backend replaces it with one whose handler describes its bodies. */
export const physicsBody: InspectionMethod<{ entity: number }, PhysicsBody> = {
  id: "physics.body",
  summary:
    "Describes an Entity's Rigid Body as the Physics World has it: handle, sleep, mass, pose and velocity.",
  effect: "read",
  params: schema.object({ entity: schema.integer() }),
  result: schema.object({
    entity: schema.integer(),
    handle: schema.integer(),
    sleeping: schema.boolean(),
    mass: schema.number(),
    translation: xyz,
    rotation: xyz,
    linear: xyz,
    angular: xyz,
  }),
  handle: undescribed("bodies"),
};

/** `physics.stats`; a Backend replaces it with one whose handler counts its Physics World. */
export const physicsStats: InspectionMethod<Record<never, never>, PhysicsStats> = {
  id: "physics.stats",
  summary:
    "Counts bodies, active bodies, reported contacts and dropped events, and gives heap use, build and worker threads.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    bodies: schema.integer(),
    activeBodies: schema.integer(),
    contacts: schema.integer(),
    droppedEvents: schema.integer(),
    heapBytes: schema.integer(),
    build: schema.string(),
    workerThreads: schema.integer(),
  }),
  handle: undescribed("its Physics World"),
};

export const physicsMethods: readonly InspectionMethod<never, unknown>[] = [
  raycast,
  shapeCast,
  overlap,
  physicsBody,
  physicsStats,
] as never;
