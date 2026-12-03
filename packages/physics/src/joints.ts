import {
  type ComponentOf,
  defineComponent,
  type Entity,
  entity,
  enumOf,
  f32,
  type Tuple,
  u32,
  vec3f,
} from "@icicle-engine/core";

export type PhysicsJointKind = "fixed" | "point" | "distance" | "hinge" | "slider";

/** Bits of `PhysicsJoint.flags`. */
export const PhysicsJointFlags = {
  /** Drive motor toward a target position/angle instead of velocity. */
  motorPosition: 1,
  /** Attach `bodyB` directly to the fixed world (ignoring `bodyA`, using `anchorA` in world space). */
  fixedToWorld: 2,
} as const;

/**
 * Constraint linking `bodyA` (or the fixed world when `PhysicsJointFlags.fixedToWorld` is set)
 * to `bodyB`. Anchors and axes are in each body's local COM space (or world space for `anchorA`
 * when `fixedToWorld` is set).
 */
export interface PhysicsJoint {
  kind: PhysicsJointKind;
  /** First RigidBody Entity (ignored when `PhysicsJointFlags.fixedToWorld` is set). */
  bodyA: Entity;
  /** Second RigidBody Entity. */
  bodyB: Entity;
  anchorA: Tuple<number, 3>;
  anchorB: Tuple<number, 3>;
  /** Hinge rotation axis or slider translation axis in bodyA space. */
  axisA: Tuple<number, 3>;
  /** Hinge rotation axis or slider translation axis in bodyB space. */
  axisB: Tuple<number, 3>;
  /** Minimum distance (m), hinge angle (rad), or slider offset (m); when minLimit > maxLimit limits are off. */
  minLimit: number;
  /** Maximum distance (m), hinge angle (rad), or slider offset (m). */
  maxLimit: number;
  /** Target motor velocity (rad/s or m/s) or target angle/position when `motorPosition` flag is set. */
  motorTarget: number;
  /** Maximum motor torque (N·m) or force (N); 0 disables the motor. */
  motorMaxForce: number;
  /** Limit spring frequency in Hz (0 = rigid limit). */
  springFrequency: number;
  /** Limit spring damping ratio (0..1). */
  springDamping: number;
  /** `PhysicsJointFlags` bitmask. */
  flags: number;
}

export const PhysicsJoint: ComponentOf<PhysicsJoint> = defineComponent(
  "icicle.PhysicsJoint",
  {
    kind: enumOf("fixed", "point", "distance", "hinge", "slider"),
    bodyA: entity,
    bodyB: entity,
    anchorA: vec3f,
    anchorB: vec3f,
    axisA: vec3f.default([0, 1, 0]),
    axisB: vec3f.default([0, 1, 0]),
    minLimit: f32.default(1),
    maxLimit: f32.default(-1),
    motorTarget: f32,
    motorMaxForce: f32.bounds({ min: 0 }),
    springFrequency: f32.bounds({ min: 0 }),
    springDamping: f32.bounds({ min: 0 }),
    flags: u32,
  },
  { track: true },
);
