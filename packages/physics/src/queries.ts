import {
  defineObjectResource,
  type Entity,
  type Nullable,
  type ObjectResource,
} from "@icicle-engine/core";
import type { PhysicsBody, PhysicsStats } from "./protocol.ts";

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
  raycast(origin: XYZ, dir: XYZ, maxDistance: number, filter?: QueryFilter): Nullable<QueryHit>;
  raycastAll(origin: XYZ, dir: XYZ, maxDistance: number, filter?: QueryFilter): QueryHit[];
  shapeCast(
    shape: QueryShape,
    pose: Pose,
    dir: XYZ,
    maxDistance: number,
    filter?: QueryFilter,
  ): Nullable<QueryHit>;
  overlap(shape: QueryShape, pose: Pose, filter?: QueryFilter): Entity[];
  pointQuery(point: XYZ, filter?: QueryFilter): Entity[];
  raycast2d(origin: XY, dir: XY, maxDistance: number, filter?: QueryFilter): Nullable<QueryHit2D>;
  raycastAll2d(origin: XY, dir: XY, maxDistance: number, filter?: QueryFilter): QueryHit2D[];
  shapeCast2d(
    shape: QueryShape2D,
    pose: Pose2D,
    dir: XY,
    maxDistance: number,
    filter?: QueryFilter,
  ): Nullable<QueryHit2D>;
  overlap2d(shape: QueryShape2D, pose: Pose2D, filter?: QueryFilter): Entity[];
  pointQuery2d(point: XY, filter?: QueryFilter): Entity[];
  /** Describes an Entity's Rigid Body as the Physics World has it, or null if it has no body. */
  body(entity: Entity): Nullable<PhysicsBody>;
  /** Counts bodies, active bodies, reported contacts, dropped events, heap use, build and workers. */
  stats(): PhysicsStats;
}

/** The Backend inserts its PhysicsQueries here at start; Systems that use it are Pinned. */
export const PhysicsQueries: ObjectResource<PhysicsQueries> = defineObjectResource<PhysicsQueries>(
  "icicle.PhysicsQueries",
  { state: false },
);
