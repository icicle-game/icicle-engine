import {
  type ComponentOf,
  defineComponent,
  defineSystemSet,
  enumOf,
  type FieldsFor,
  f32,
  type SystemSet,
  type Tuple,
  u32,
  vec3f,
} from "@icicle-engine/core";
import { StepPoses } from "./step-poses.ts";

/** Bits of `RigidBody.flags` and `RigidBody2D.flags`. */
export const RigidBodyFlags = { canSleep: 1, ccd: 2 } as const;
/** Bits of `Collider.flags` and `Collider2D.flags`. */
export const ColliderFlags = { sensor: 1, events: 2 } as const;

/** Every Collision Layer bit. */
export const allLayers: number = 2 ** 32 - 1;

/** A 3D Rigid Body; its Entity must be a root, and its Transform is its pose. */
export interface RigidBody {
  /** static never moves; dynamic is moved by the simulation; kinematic is moved by gameplay. */
  kind: "static" | "dynamic" | "kinematic";
  /** Kilograms; zero computes it from the Colliders' density. */
  mass: number;
  linearDamping: number;
  angularDamping: number;
  gravityScale: number;
  /** `RigidBodyFlags` bits. */
  flags: number;
}

export const rigidBodyFields = (): FieldsFor<RigidBody> => ({
  kind: enumOf("static", "dynamic", "kinematic"),
  mass: f32.bounds({ min: 0 }),
  linearDamping: f32.default(0.05).bounds({ min: 0 }),
  angularDamping: f32.default(0.05).bounds({ min: 0 }),
  gravityScale: f32.default(1),
  flags: u32.default(RigidBodyFlags.canSleep),
});

/** Surface and filtering shared by 2D and 3D Colliders. */
export interface Surface {
  friction: number;
  restitution: number;
  /** kg/m³, for Rigid Bodies whose mass is computed. */
  density: number;
  /** Collision Layers: two Colliders interact when each one's `layers` meets the other's `mask`. */
  layers: number;
  mask: number;
  /** `ColliderFlags` bits. */
  flags: number;
}

export const surfaceFields = (): FieldsFor<Surface> => ({
  friction: f32.default(0.2).bounds({ min: 0 }).slider({ min: 0, max: 1 }),
  restitution: f32.bounds({ min: 0, max: 1 }).slider({ min: 0, max: 1 }),
  density: f32.default(1000).bounds({ min: 0 }),
  layers: u32.default(1),
  mask: u32.default(allLayers),
  flags: u32,
});

/** The Backend's id of the body it built for this Entity; all bits set until it has built one. */
export interface PhysicsHandle {
  handle: number;
}

export const PhysicsHandle: ComponentOf<PhysicsHandle> = defineComponent(
  "icicle.PhysicsHandle",
  { handle: u32.default(allLayers) },
  { derived: true },
);

/** Linear velocity in m/s and angular velocity in rad/s, both in world space. */
export interface Velocity {
  linear: Tuple<number, 3>;
  angular: Tuple<number, 3>;
}

export const Velocity: ComponentOf<Velocity> = defineComponent("icicle.Velocity", {
  linear: vec3f,
  angular: vec3f,
});

export const RigidBody: ComponentOf<RigidBody> = defineComponent(
  "icicle.RigidBody",
  rigidBodyFields(),
  { requires: [Velocity, PhysicsHandle, StepPoses], track: true },
);

/** A 3D Collider of a Rigid Body on the same Entity; changing the shape rebuilds it. */
export interface Collider extends Surface {
  shape: "box" | "sphere" | "capsule" | "cylinder";
  halfExtents: Tuple<number, 3>;
  /** Of a sphere, or of a capsule's or cylinder's cross-section. */
  radius: number;
  /** Half the length of a capsule's or cylinder's straight part, along Y. */
  halfHeight: number;
}

export const Collider: ComponentOf<Collider> = defineComponent(
  "icicle.Collider",
  {
    shape: enumOf("box", "sphere", "capsule", "cylinder"),
    halfExtents: vec3f.default([0.5, 0.5, 0.5]).bounds({ min: 0 }),
    radius: f32.default(0.5).bounds({ min: 0 }),
    halfHeight: f32.default(0.5).bounds({ min: 0 }),
    ...surfaceFields(),
  },
  { track: true },
);

/** The System Set in fixedUpdate that writes to the Physics World, runs the Physics Step, then writes back. */
export const PhysicsSet: SystemSet = defineSystemSet("icicle.physics");
