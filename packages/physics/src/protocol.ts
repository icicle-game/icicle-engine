import type { Entity, EntityRef, Optional } from "@icicle-engine/core";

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
  /** Active virtual character controllers (`CharacterController` + `CharacterController2D`). */
  readonly characters?: Optional<number>;
  /** Active Jolt constraints built from `PhysicsJoint` entities. */
  readonly joints?: Optional<number>;
}

/** One hit returned by `physics.raycast` or `physics.shape_cast`. */
export interface PhysicsQueryHit {
  readonly entity: Entity;
  readonly distance: number;
  readonly point: readonly number[];
  readonly normal: readonly number[];
}

/** Query shape argument for `physics.shape_cast` and `physics.overlap`. */
export interface PhysicsQueryShape {
  readonly shape: "box" | "sphere" | "capsule" | "cylinder" | "circle" | "polygon";
  readonly halfExtents?: Optional<readonly number[]>;
  readonly radius?: Optional<number>;
  readonly halfHeight?: Optional<number>;
  readonly vertices?: Optional<readonly (readonly number[])[]>;
}

/** Pose argument for `physics.shape_cast` and `physics.overlap`. */
export interface PhysicsQueryPose {
  readonly translation: readonly number[];
  readonly rotation?: Optional<readonly number[]>;
  readonly angle?: Optional<number>;
}

/** Optional collision filtering shared by physics query methods. */
export interface PhysicsQueryFilterParams {
  readonly dim?: Optional<"3d" | "2d">;
  readonly mask?: Optional<number>;
  readonly exclude?: Optional<readonly EntityRef[]>;
}

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "physics.raycast": {
      params: PhysicsQueryFilterParams & {
        readonly origin: readonly number[];
        readonly direction: readonly number[];
        readonly maxDistance: number;
        readonly all?: Optional<boolean>;
      };
      result: { readonly hits: readonly PhysicsQueryHit[] };
    };
    "physics.shape_cast": {
      params: PhysicsQueryFilterParams & {
        readonly shape: PhysicsQueryShape;
        readonly pose: PhysicsQueryPose;
        readonly direction: readonly number[];
        readonly maxDistance: number;
      };
      result: { readonly hits: readonly PhysicsQueryHit[] };
    };
    "physics.overlap": {
      params: PhysicsQueryFilterParams & {
        readonly shape: PhysicsQueryShape;
        readonly pose: PhysicsQueryPose;
      };
      result: { readonly entities: readonly Entity[] };
    };
    "physics.point_query": {
      params: PhysicsQueryFilterParams & {
        readonly point: readonly number[];
      };
      result: { readonly entities: readonly Entity[] };
    };
    "physics.body": {
      params: { readonly entity: EntityRef };
      result: PhysicsBody;
    };
    "physics.stats": {
      params: Record<never, never>;
      result: PhysicsStats;
    };
  }
}
