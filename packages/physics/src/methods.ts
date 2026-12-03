import {
  type App,
  defineMethod,
  type EntityRef,
  entityRef,
  IcicleError,
  invalidParams,
  type Optional,
  type Registrable,
  resolveEntity,
  schema,
} from "@icicle-engine/core";
import type { PhysicsQueryPose, PhysicsQueryShape } from "./protocol.ts";
import {
  PhysicsQueries,
  type Pose,
  type Pose2D,
  type QueryFilter,
  type QueryHit,
  type QueryHit2D,
  type QueryShape,
  type QueryShape2D,
} from "./queries.ts";

const numbers = schema.array(schema.number());
const dim = schema.optional(schema.enum("3d", "2d"));
const filterParams = {
  /** Collision Layers to see; all by default. */
  mask: schema.optional(schema.integer()),
  exclude: schema.optional(schema.array(entityRef)),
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

type XY = readonly [number, number];
type XYZ = readonly [number, number, number];
type Quat = readonly [number, number, number, number];

const plain = (h: QueryHit | QueryHit2D) => ({ ...h, point: [...h.point], normal: [...h.normal] });
type Filter = { mask?: Optional<number>; exclude?: Optional<readonly EntityRef[]> };

/** The Backend's PhysicsQueries, which answer only in Play Mode once a Backend has started. */
function queriesOf(app: App): PhysicsQueries {
  if (app.mode === "edit")
    throw new IcicleError("icicle.bad_state", "Physics methods do not run in Edit Mode.");
  const pq = app.world.resource(PhysicsQueries);
  if (!pq)
    throw new IcicleError("icicle.bad_state", "No physics Backend has started.", {
      hint: "Add a Plugin that provides icicle.physics, such as icicle.jolt.",
    });
  return pq;
}

function vec2(v: readonly number[], path: string): XY {
  const [x, y] = v;
  if (v.length !== 2 || x === undefined || y === undefined)
    throw invalidParams(path, "must have 2 numbers");
  return [x, y];
}

function vec3(v: readonly number[], path: string): XYZ {
  const [x, y, z] = v;
  if (v.length !== 3 || x === undefined || y === undefined || z === undefined)
    throw invalidParams(path, "must have 3 numbers");
  return [x, y, z];
}

function quat(v: readonly number[], path: string): Quat {
  const [x, y, z, w] = v;
  if (v.length !== 4 || x === undefined || y === undefined || z === undefined || w === undefined)
    throw invalidParams(path, "must have 4 numbers");
  return [x, y, z, w];
}

const filterOf = ({ mask = 2 ** 32 - 1, exclude }: Filter, { world }: App): QueryFilter =>
  exclude
    ? { mask, exclude: exclude.map((ref, i) => resolveEntity(world, ref, `exclude[${i}]`)) }
    : { mask };

function polygonVertices(vertices: Optional<readonly (readonly number[])[]>): XY[] {
  if (!vertices || vertices.length < 3)
    throw invalidParams("shape.vertices", "must have at least 3 vertices");
  const corners = vertices.map((v, i) => vec2(v, `shape.vertices[${i}]`));
  const [x0, y0] = corners[0] as XY;
  const hasArea = corners.some(([ax, ay]) =>
    corners.some(([bx, by]) => Math.abs((ax - x0) * (by - y0) - (ay - y0) * (bx - x0)) > 1e-6),
  );
  if (!hasArea) throw invalidParams("shape.vertices", "must not all lie on one line");
  return corners;
}

/** Decodes a 3D query shape; omitted sizes take Collider defaults. */
function shape3d(s: PhysicsQueryShape): QueryShape {
  switch (s.shape) {
    case "box":
      return {
        shape: "box",
        halfExtents: vec3(s.halfExtents ?? [0.5, 0.5, 0.5], "shape.halfExtents"),
      };
    case "sphere":
      return { shape: "sphere", radius: s.radius ?? 0.5 };
    case "capsule":
    case "cylinder":
      return { shape: s.shape, radius: s.radius ?? 0.5, halfHeight: s.halfHeight ?? 0.5 };
    default:
      throw invalidParams("shape.shape", "must be one of box, sphere, capsule, cylinder");
  }
}

/** Decodes a 2D query shape; omitted sizes take Collider2D defaults. */
function shape2d(s: PhysicsQueryShape): QueryShape2D {
  switch (s.shape) {
    case "circle":
      return { shape: "circle", radius: s.radius ?? 0.5 };
    case "box":
      return { shape: "box", halfExtents: vec2(s.halfExtents ?? [0.5, 0.5], "shape.halfExtents") };
    case "capsule":
      return { shape: "capsule", radius: s.radius ?? 0.5, halfHeight: s.halfHeight ?? 0.5 };
    case "polygon":
      return { shape: "polygon", vertices: polygonVertices(s.vertices) };
    default:
      throw invalidParams("shape.shape", "must be one of circle, box, capsule, polygon");
  }
}

const pose3d = (p: PhysicsQueryPose): Pose => ({
  translation: vec3(p.translation, "pose.translation"),
  rotation: quat(p.rotation ?? [0, 0, 0, 1], "pose.rotation"),
});

const pose2d = (p: PhysicsQueryPose): Pose2D => ({
  translation: vec2(p.translation, "pose.translation"),
  angle: p.angle ?? 0,
});

const raycast = defineMethod({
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
    const f = filterOf(filter, app);
    const found =
      d === "2d"
        ? all
          ? pq.raycastAll2d(vec2(origin, "origin"), vec2(direction, "direction"), maxDistance, f)
          : pq.raycast2d(vec2(origin, "origin"), vec2(direction, "direction"), maxDistance, f)
        : all
          ? pq.raycastAll(vec3(origin, "origin"), vec3(direction, "direction"), maxDistance, f)
          : pq.raycast(vec3(origin, "origin"), vec3(direction, "direction"), maxDistance, f);
    return { hits: (found === null ? [] : [found].flat()).map(plain) };
  },
});

const shapeCast = defineMethod({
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
    const f = filterOf(filter, app);
    const hit =
      d === "2d"
        ? pq.shapeCast2d(shape2d(shape), pose2d(pose), vec2(direction, "direction"), maxDistance, f)
        : pq.shapeCast(shape3d(shape), pose3d(pose), vec3(direction, "direction"), maxDistance, f);
    return { hits: hit ? [plain(hit)] : [] };
  },
});

const overlap = defineMethod({
  id: "physics.overlap",
  summary: "Gives the Entities whose Colliders overlap a shape, in ascending order.",
  effect: "read",
  params: schema.object({ dim, ...shapeParams, ...filterParams }),
  result: schema.object({ entities: schema.array(schema.integer()) }),
  handle: ({ dim: d, shape, pose, ...filter }, app) => {
    const pq = queriesOf(app);
    const f = filterOf(filter, app);
    return {
      entities:
        d === "2d"
          ? pq.overlap2d(shape2d(shape), pose2d(pose), f)
          : pq.overlap(shape3d(shape), pose3d(pose), f),
    };
  },
});

const pointQuery = defineMethod({
  id: "physics.point_query",
  summary: "Gives the Entities whose Colliders contain a point, in ascending order.",
  effect: "read",
  params: schema.object({ dim, point: numbers, ...filterParams }),
  result: schema.object({ entities: schema.array(schema.integer()) }),
  handle: ({ dim: d, point, ...filter }, app) => {
    const pq = queriesOf(app);
    const f = filterOf(filter, app);
    return {
      entities:
        d === "2d"
          ? pq.pointQuery2d(vec2(point, "point"), f)
          : pq.pointQuery(vec3(point, "point"), f),
    };
  },
});

const xyz = schema.array(schema.number());

const body = defineMethod({
  id: "physics.body",
  summary:
    "Describes an Entity's Rigid Body as the Physics World has it: handle, sleep, mass, pose and velocity.",
  effect: "read",
  params: schema.object({ entity: entityRef }),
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
  handle: ({ entity: ref }, app) => {
    const queries = queriesOf(app);
    const entity = resolveEntity(app.world, ref, "entity");
    const found = queries.body(entity);
    if (!found)
      throw new IcicleError(
        "icicle.bad_state",
        `Entity ${entity} has no body in the Physics World.`,
        {
          hint: "A Rigid Body needs a Transform and a Collider and must be a root Entity; log.read tells what else kept it out.",
        },
      );
    return found;
  },
});

const stats = defineMethod({
  id: "physics.stats",
  summary:
    "Counts bodies, active bodies, reported contacts and dropped events, and gives heap use, build and worker threads.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    bodies: schema.integer(),
    activeBodies: schema.integer(),
    contacts: schema.integer(),
    droppedEvents: schema.integer(),
    heapBytes: schema.integer(),
    build: schema.string(),
    workerThreads: schema.integer(),
    characters: schema.optional(schema.integer()),
    joints: schema.optional(schema.integer()),
  }),
  handle: (_, app) => queriesOf(app).stats(),
});

export const physicsMethods: readonly Registrable[] = [
  raycast,
  shapeCast,
  overlap,
  pointQuery,
  body,
  stats,
];
