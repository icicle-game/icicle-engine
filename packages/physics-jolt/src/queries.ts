import type { Entity, Nullable, Optional } from "@icicle-engine/core";
import type {
  PhysicsQueries,
  Pose,
  Pose2D,
  QueryFilter,
  QueryHit,
  QueryHit2D,
} from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;
type XYZ = [number, number, number];

/** A shape that its caller holds a reference to. */
const held = <S extends Jolt.Shape>(shape: S): S => {
  shape.AddRef();
  return shape;
};

/**
 * The convex Jolt shape of a 3D Collider or query shape. The caller holds a reference to it and
 * releases it once a body has taken its own.
 */
export function shapeOf(
  J: JoltModule,
  c: {
    readonly shape: string;
    readonly halfExtents?: readonly number[];
    readonly radius?: number;
    readonly halfHeight?: number;
  },
  v: Jolt.Vec3,
): Jolt.ConvexShape {
  const { radius = 0, halfHeight = 0 } = c;
  if (c.shape === "sphere") return held(new J.SphereShape(radius));
  if (c.shape === "capsule") return held(new J.CapsuleShape(halfHeight, radius));
  if (c.shape === "cylinder")
    return held(new J.CylinderShape(halfHeight, radius, Math.min(0.05, halfHeight, radius)));
  const [x = 0, y = 0, z = 0] = c.halfExtents ?? [];
  v.Set(x, y, z);
  return held(new J.BoxShape(v, Math.min(0.05, x, y, z)));
}

/** Half the depth along Z of the 3D shape that a 2D one becomes. */
const HALF_DEPTH = 0.5;

/**
 * The convex Jolt shape of a 2D Collider or query shape: a ball for a circle, otherwise the 2D shape
 * extruded 1 m along Z. Held like `shapeOf`; undefined for a polygon that is not one.
 */
export function shape2dOf(
  J: JoltModule,
  c: {
    readonly shape: string;
    readonly halfExtents?: readonly number[];
    readonly radius?: number;
    readonly halfHeight?: number;
    readonly vertices?: readonly (readonly number[])[];
    /** How many of `vertices` count; all of them when absent. */
    readonly vertexCount?: number;
  },
  v: Jolt.Vec3,
): Optional<Jolt.ConvexShape> {
  const { radius = 0, halfHeight = 0 } = c;
  if (c.shape === "circle") return shapeOf(J, { shape: "sphere", radius }, v);
  if (c.shape === "capsule") return shapeOf(J, { shape: "capsule", radius, halfHeight }, v);
  const [x = 0, y = 0] = c.halfExtents ?? [];
  if (c.shape === "box") return shapeOf(J, { shape: "box", halfExtents: [x, y, HALF_DEPTH] }, v);
  const corners = c.vertices?.slice(0, c.vertexCount) ?? [];
  const [x0 = 0, y0 = 0] = corners[0] ?? [];
  // Jolt builds a flat hull from corners on one line, which has no area to collide with.
  const area = (a: readonly number[], b: readonly number[]) =>
    Math.abs(
      ((a[0] as number) - x0) * ((b[1] as number) - y0) -
        ((a[1] as number) - y0) * ((b[0] as number) - x0),
    );
  if (!corners.some((a) => corners.some((b) => area(a, b) > 1e-6))) return undefined;
  const settings = new J.ConvexHullShapeSettings();
  for (const [x = 0, y = 0] of corners)
    for (const z of [-HALF_DEPTH, HALF_DEPTH]) {
      v.Set(x, y, z);
      settings.mPoints.push_back(v);
    }
  const result = settings.Create();
  const shape = result.IsValid() ? held(J.castObject(result.Get(), J.ConvexShape)) : undefined;
  J.destroy(settings);
  return shape;
}

/** A unit quaternion `[x, y, z, w]` for a rotation of `angle` radians about Z. */
export const aboutZ = (angle: number): [number, number, number, number] => [
  0,
  0,
  Math.sin(angle / 2),
  Math.cos(angle / 2),
];

/** What the queries need from the Backend. */
export interface QueryWorld {
  readonly jolt: JoltModule;
  readonly physicsSystem: Jolt.PhysicsSystem;
  entityOf(handle: number): Optional<Entity>;
  /** The Collision Layers of the Collider of a body. */
  layersOf(id: Jolt.BodyID): number;
  /** Whether a body is a 2D Rigid Body. */
  planar(id: Jolt.BodyID): boolean;
}

const flat = (h: QueryHit): QueryHit2D => ({
  entity: h.entity,
  distance: h.distance,
  point: [h.point[0], h.point[1]],
  normal: [h.normal[0], h.normal[1]],
});
const pose3d = (p: Pose2D): Pose => ({
  translation: [p.translation[0], p.translation[1], 0],
  rotation: aboutZ(p.angle),
});

/** Narrow-phase Physics Queries together with the cleanup for their Jolt scratch objects. */
export interface JoltQueries {
  readonly queries: Omit<PhysicsQueries, "body" | "stats">;
  dispose(): void;
}

/**
 * Physics Queries over Jolt's narrow phase. Every query gathers all hits, then filters and sorts
 * them, since Jolt finds them in no fixed order. 2D queries run in the plane z = 0, where every 2D
 * body lies.
 */
export function joltQueries(world: QueryWorld): JoltQueries {
  const { jolt: J, physicsSystem } = world;
  const npq = physicsSystem.GetNarrowPhaseQuery();
  const locks = physicsSystem.GetBodyLockInterfaceNoLock();
  const all = [
    new J.BroadPhaseLayerFilter(),
    new J.ObjectLayerFilter(),
    new J.BodyFilter(),
    new J.ShapeFilter(),
  ] as const;
  const r = new J.RVec3();
  const q = new J.Quat();
  const v = new J.Vec3();
  const zero = new J.RVec3(0, 0, 0);
  const one = new J.Vec3(1, 1, 1);

  /** The Entity of a body of the query's dimension that the filter lets through. */
  const pass = (id: Jolt.BodyID, planar: boolean, filter?: QueryFilter): Optional<Entity> => {
    const e = world.entityOf(id.GetIndexAndSequenceNumber());
    if (e === undefined || world.planar(id) !== planar) return undefined;
    if (!filter) return e;
    return (world.layersOf(id) & filter.mask) === 0 || filter.exclude?.includes(e) ? undefined : e;
  };
  const unit = ([x, y, z = 0]: readonly number[]): XYZ => {
    const n = Math.hypot(x as number, y as number, z);
    return [(x as number) / n, (y as number) / n, z / n];
  };
  const sorted = (hits: QueryHit[]) =>
    hits.sort((a, b) => a.distance - b.distance || a.entity - b.entity);
  const ascending = (found: Set<Entity>) => [...found].sort((a, b) => a - b);
  /** Runs `use` with a held Jolt shape and the transform of a pose, then releases the shape. */
  const posed = <T>(
    s: Optional<Jolt.Shape>,
    pose: Pose,
    use: (s: Jolt.Shape, m: Jolt.RMat44) => T,
  ): T => {
    if (!s)
      throw new RangeError(
        "A polygon query shape needs at least three corners that are not on one line.",
      );
    const m = new J.RMat44();
    try {
      r.Set(...pose.translation);
      q.Set(...pose.rotation);
      // Jolt places a query shape by its center of mass, which a hull keeps off its origin.
      return use(s, m.sRotationTranslation(q, r).PreTranslated(s.GetCenterOfMass()));
    } finally {
      J.destroy(m);
      s.Release();
    }
  };
  const in3d = ([x, y, z = 0]: readonly number[]): XYZ => [x as number, y as number, z];

  const raycastAll = (
    origin: readonly number[],
    dir: readonly number[],
    maxDistance: number,
    filter: Optional<QueryFilter>,
    planar: boolean,
  ): QueryHit[] => {
    const d = unit(dir);
    const o = in3d(origin);
    r.Set(...o);
    v.Set(d[0] * maxDistance, d[1] * maxDistance, d[2] * maxDistance);
    const ray = new J.RRayCast(r, v);
    const settings = new J.RayCastSettings();
    const collector = new J.CastRayAllHitCollisionCollector();
    try {
      npq.CastRay(ray, settings, collector, ...all);
      const hits: QueryHit[] = [];
      for (let i = 0; i < collector.mHits.size(); i++) {
        const hit = collector.mHits.at(i);
        const entity = pass(hit.mBodyID, planar, filter);
        if (entity === undefined) continue;
        const distance = hit.mFraction * maxDistance;
        const point: XYZ = [o[0] + d[0] * distance, o[1] + d[1] * distance, o[2] + d[2] * distance];
        r.Set(...point);
        const n = locks.TryGetBody(hit.mBodyID).GetWorldSpaceSurfaceNormal(hit.mSubShapeID2, r);
        hits.push({ entity, distance, point, normal: [n.GetX(), n.GetY(), n.GetZ()] });
      }
      return sorted(hits);
    } finally {
      for (const o of [ray, settings, collector]) J.destroy(o);
    }
  };
  const shapeCast = (
    shape: Optional<Jolt.Shape>,
    pose: Pose,
    dir: readonly number[],
    maxDistance: number,
    filter: Optional<QueryFilter>,
    planar: boolean,
  ): Nullable<QueryHit> =>
    posed(shape, pose, (s, m) => {
      const d = unit(dir);
      v.Set(d[0] * maxDistance, d[1] * maxDistance, d[2] * maxDistance);
      const cast = new J.RShapeCast(s, one, m, v);
      const settings = new J.ShapeCastSettings();
      const collector = new J.CastShapeAllHitCollisionCollector();
      try {
        npq.CastShape(cast, settings, zero, collector, ...all);
        const hits: QueryHit[] = [];
        for (let i = 0; i < collector.mHits.size(); i++) {
          const hit = collector.mHits.at(i);
          const entity = pass(hit.mBodyID2, planar, filter);
          if (entity === undefined) continue;
          const p = hit.mContactPointOn2;
          // The penetration axis points into the body that was hit.
          const [nx, ny, nz] = unit([
            hit.mPenetrationAxis.GetX(),
            hit.mPenetrationAxis.GetY(),
            hit.mPenetrationAxis.GetZ(),
          ]);
          hits.push({
            entity,
            distance: hit.mFraction * maxDistance,
            point: [p.GetX(), p.GetY(), p.GetZ()],
            normal: [-nx, -ny, -nz],
          });
        }
        return sorted(hits)[0] ?? null;
      } finally {
        for (const o of [cast, settings, collector]) J.destroy(o);
      }
    });
  const overlap = (
    shape: Optional<Jolt.Shape>,
    pose: Pose,
    filter: Optional<QueryFilter>,
    planar: boolean,
  ): Entity[] =>
    posed(shape, pose, (s, m) => {
      const settings = new J.CollideShapeSettings();
      const collector = new J.CollideShapeAllHitCollisionCollector();
      try {
        npq.CollideShape(s, one, m, settings, zero, collector, ...all);
        const found = new Set<Entity>();
        for (let i = 0; i < collector.mHits.size(); i++) {
          const e = pass(collector.mHits.at(i).mBodyID2, planar, filter);
          if (e !== undefined) found.add(e);
        }
        return ascending(found);
      } finally {
        J.destroy(settings);
        J.destroy(collector);
      }
    });
  const pointQuery = (
    point: readonly number[],
    filter: Optional<QueryFilter>,
    planar: boolean,
  ): Entity[] => {
    const collector = new J.CollidePointAllHitCollisionCollector();
    try {
      r.Set(...in3d(point));
      npq.CollidePoint(r, collector, ...all);
      const found = new Set<Entity>();
      for (let i = 0; i < collector.mHits.size(); i++) {
        const e = pass(collector.mHits.at(i).mBodyID, planar, filter);
        if (e !== undefined) found.add(e);
      }
      return ascending(found);
    } finally {
      J.destroy(collector);
    }
  };

  let disposed = false;
  const dispose = (): void => {
    if (disposed) return;
    disposed = true;
    for (const o of [...all, r, q, v, zero, one]) J.destroy(o);
  };

  return {
    queries: {
      raycast: (origin, dir, maxDistance, filter) =>
        raycastAll(origin, dir, maxDistance, filter, false)[0] ?? null,
      raycastAll: (origin, dir, maxDistance, filter) =>
        raycastAll(origin, dir, maxDistance, filter, false),
      shapeCast: (shape, pose, dir, maxDistance, filter) =>
        shapeCast(shapeOf(J, shape, v), pose, dir, maxDistance, filter, false),
      overlap: (shape, pose, filter) => overlap(shapeOf(J, shape, v), pose, filter, false),
      pointQuery: (point, filter) => pointQuery(point, filter, false),
      raycast2d: (origin, dir, maxDistance, filter) => {
        const hit = raycastAll(origin, dir, maxDistance, filter, true)[0];
        return hit ? flat(hit) : null;
      },
      raycastAll2d: (origin, dir, maxDistance, filter) =>
        raycastAll(origin, dir, maxDistance, filter, true).map(flat),
      shapeCast2d: (shape, pose, dir, maxDistance, filter) => {
        const hit = shapeCast(shape2dOf(J, shape, v), pose3d(pose), dir, maxDistance, filter, true);
        return hit ? flat(hit) : null;
      },
      overlap2d: (shape, pose, filter) =>
        overlap(shape2dOf(J, shape, v), pose3d(pose), filter, true),
      pointQuery2d: (point, filter) => pointQuery(point, filter, true),
    },
    dispose,
  };
}
