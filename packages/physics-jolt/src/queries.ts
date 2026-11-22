import type { Entity } from "@icicle-engine/core";
import type {
  PhysicsQueries,
  Pose,
  QueryFilter,
  QueryHit,
  QueryShape,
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
): Jolt.ConvexShape | undefined {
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
  entityOf(handle: number): Entity | undefined;
  /** The Collision Layers of the Collider of a body. */
  layersOf(id: Jolt.BodyID): number;
}

/**
 * Physics Queries over Jolt's narrow phase. Every query gathers all hits, then filters and sorts
 * them, since Jolt finds them in no fixed order.
 */
export function joltQueries(world: QueryWorld): PhysicsQueries {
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

  /** The Entity of a body the filter lets through. */
  const pass = (id: Jolt.BodyID, filter?: QueryFilter): Entity | undefined => {
    const e = world.entityOf(id.GetIndexAndSequenceNumber());
    if (e === undefined || !filter) return e;
    return (world.layersOf(id) & filter.mask) === 0 || filter.exclude?.includes(e) ? undefined : e;
  };
  const unit = ([x, y, z]: readonly number[]): XYZ => {
    const n = Math.hypot(x as number, y as number, z as number);
    return [(x as number) / n, (y as number) / n, (z as number) / n];
  };
  const sorted = (hits: QueryHit[]) =>
    hits.sort((a, b) => a.distance - b.distance || a.entity - b.entity);
  const ascending = (found: Set<Entity>) => [...found].sort((a, b) => a - b);
  /** Runs `use` with the Jolt shape and transform of a query shape at a pose. */
  const posed = <T>(
    shape: QueryShape,
    pose: Pose,
    use: (s: Jolt.Shape, m: Jolt.RMat44) => T,
  ): T => {
    const s = shapeOf(J, shape, v);
    const m = new J.RMat44();
    try {
      r.Set(...pose.translation);
      q.Set(...pose.rotation);
      return use(s, m.sRotationTranslation(q, r));
    } finally {
      J.destroy(m);
      s.Release();
    }
  };

  const raycastAll: PhysicsQueries["raycastAll"] = (origin, dir, maxDistance, filter) => {
    const d = unit(dir);
    r.Set(...origin);
    v.Set(d[0] * maxDistance, d[1] * maxDistance, d[2] * maxDistance);
    const ray = new J.RRayCast(r, v);
    const settings = new J.RayCastSettings();
    const collector = new J.CastRayAllHitCollisionCollector();
    try {
      npq.CastRay(ray, settings, collector, ...all);
      const hits: QueryHit[] = [];
      for (let i = 0; i < collector.mHits.size(); i++) {
        const hit = collector.mHits.at(i);
        const entity = pass(hit.mBodyID, filter);
        if (entity === undefined) continue;
        const distance = hit.mFraction * maxDistance;
        const point: XYZ = [
          origin[0] + d[0] * distance,
          origin[1] + d[1] * distance,
          origin[2] + d[2] * distance,
        ];
        r.Set(...point);
        const n = locks.TryGetBody(hit.mBodyID).GetWorldSpaceSurfaceNormal(hit.mSubShapeID2, r);
        hits.push({ entity, distance, point, normal: [n.GetX(), n.GetY(), n.GetZ()] });
      }
      return sorted(hits);
    } finally {
      for (const o of [ray, settings, collector]) J.destroy(o);
    }
  };

  const none = () => null;
  const nothing = () => [];
  return {
    raycast: (origin, dir, maxDistance, filter) =>
      raycastAll(origin, dir, maxDistance, filter)[0] ?? null,
    raycastAll,
    shapeCast: (shape, pose, dir, maxDistance, filter) =>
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
            const entity = pass(hit.mBodyID2, filter);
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
      }),
    overlap: (shape, pose, filter) =>
      posed(shape, pose, (s, m) => {
        const settings = new J.CollideShapeSettings();
        const collector = new J.CollideShapeAllHitCollisionCollector();
        try {
          npq.CollideShape(s, one, m, settings, zero, collector, ...all);
          const found = new Set<Entity>();
          for (let i = 0; i < collector.mHits.size(); i++) {
            const e = pass(collector.mHits.at(i).mBodyID2, filter);
            if (e !== undefined) found.add(e);
          }
          return ascending(found);
        } finally {
          J.destroy(settings);
          J.destroy(collector);
        }
      }),
    pointQuery: (point, filter) => {
      const collector = new J.CollidePointAllHitCollisionCollector();
      try {
        r.Set(...point);
        npq.CollidePoint(r, collector, ...all);
        const found = new Set<Entity>();
        for (let i = 0; i < collector.mHits.size(); i++) {
          const e = pass(collector.mHits.at(i).mBodyID, filter);
          if (e !== undefined) found.add(e);
        }
        return ascending(found);
      } finally {
        J.destroy(collector);
      }
    },
    // shortcut: the Physics World holds no 2D Rigid Bodies yet, so 2D queries find nothing;
    // they become real once 2D bodies are built.
    raycast2d: none,
    raycastAll2d: nothing,
    shapeCast2d: none,
    overlap2d: nothing,
    pointQuery2d: nothing,
  };
}
