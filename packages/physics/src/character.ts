import {
  type ComponentOf,
  defineComponent,
  enumOf,
  f32,
  type Tuple,
  u32,
  vec2f,
  vec3f,
} from "@icicle-engine/core";
import { StepPoses } from "./step-poses.ts";

/** Every Collision Layer bit. */
const allLayers = 2 ** 32 - 1;

/** Ground contact classification reported by the physics character controller. */
export type CharacterGroundState = "inAir" | "onGround" | "onSteepGround" | "notSupported";

/** Bits of `CharacterMove.flags` and `CharacterMove2D.flags`. */
export const CharacterMoveFlags = {
  /** Overrides vertical velocity immediately instead of preserving gravity/floor sticking. */
  jump: 1,
  /** Teleports the character directly to its current `Transform.translation` before stepping. */
  teleport: 2,
} as const;

/** A 3D kinematic-virtual capsule character controller with slope limits, stair stepping, and wall sliding. */
export interface CharacterController {
  radius: number;
  /** Half the length of the capsule's straight cylinder section along Y. */
  halfHeight: number;
  /** Maximum walkable slope angle in radians (defaults to ~45 deg). */
  maxSlopeAngle: number;
  /** Maximum vertical step height the character can climb automatically, in meters. */
  stepUpHeight: number;
  /** Maximum downward distance to snap to the floor while walking downhill, in meters. */
  stickToFloorDistance: number;
  /** Mass in kg for pushing dynamic RigidBodies. */
  mass: number;
  /** Maximum push force in N applied to dynamic RigidBodies. */
  maxStrength: number;
  /** Multiplier on scene `Gravity` while airborne. */
  gravityScale: number;
  /** Collision layers this character belongs to. */
  layers: number;
  /** Collision mask of layers this character collides against. */
  mask: number;
}

/** Desired character movement for the next Physics Step (3D). */
export interface CharacterMove {
  /** Desired linear velocity in m/s (world space); Y is integrated with gravity unless `jump` flag is set. */
  velocity: Tuple<number, 3>;
  /** `CharacterMoveFlags` bitmask. */
  flags: number;
}

/** Derived contact and velocity state reported after each Physics Step (3D). */
export interface CharacterState {
  groundState: CharacterGroundState;
  groundNormal: Tuple<number, 3>;
  groundVelocity: Tuple<number, 3>;
  velocity: Tuple<number, 3>;
}

export const CharacterMove: ComponentOf<CharacterMove> = defineComponent("icicle.CharacterMove", {
  velocity: vec3f,
  flags: u32,
});

export const CharacterState: ComponentOf<CharacterState> = defineComponent(
  "icicle.CharacterState",
  {
    groundState: enumOf("inAir", "onGround", "onSteepGround", "notSupported"),
    groundNormal: vec3f,
    groundVelocity: vec3f,
    velocity: vec3f,
  },
  { derived: true },
);

export const CharacterController: ComponentOf<CharacterController> = defineComponent(
  "icicle.CharacterController",
  {
    radius: f32.default(0.35).bounds({ min: 0.01 }),
    halfHeight: f32.default(0.55).bounds({ min: 0.01 }),
    maxSlopeAngle: f32.default(0.7853982).bounds({ min: 0, max: 1.56 }),
    stepUpHeight: f32.default(0.4).bounds({ min: 0 }),
    stickToFloorDistance: f32.default(0.5).bounds({ min: 0 }),
    mass: f32.default(70).bounds({ min: 0 }),
    maxStrength: f32.default(100).bounds({ min: 0 }),
    gravityScale: f32.default(1),
    layers: u32.default(1),
    mask: u32.default(allLayers),
  },
  { requires: [CharacterMove, CharacterState, StepPoses], track: true },
);

/** Planar XY 2D character controller; moves in X/Y at z = 0 against 2D Colliders. */
export type CharacterController2D = CharacterController;

/** Desired character movement for the next Physics Step (2D XY plane). */
export interface CharacterMove2D {
  velocity: Tuple<number, 2>;
  flags: number;
}

/** Derived contact and velocity state reported after each Physics Step (2D XY plane). */
export interface CharacterState2D {
  groundState: CharacterGroundState;
  groundNormal: Tuple<number, 2>;
  groundVelocity: Tuple<number, 2>;
  velocity: Tuple<number, 2>;
}

export const CharacterMove2D: ComponentOf<CharacterMove2D> = defineComponent(
  "icicle.CharacterMove2D",
  { velocity: vec2f, flags: u32 },
);

export const CharacterState2D: ComponentOf<CharacterState2D> = defineComponent(
  "icicle.CharacterState2D",
  {
    groundState: enumOf("inAir", "onGround", "onSteepGround", "notSupported"),
    groundNormal: vec2f,
    groundVelocity: vec2f,
    velocity: vec2f,
  },
  { derived: true },
);

export const CharacterController2D: ComponentOf<CharacterController2D> = defineComponent(
  "icicle.CharacterController2D",
  {
    radius: f32.default(0.35).bounds({ min: 0.01 }),
    halfHeight: f32.default(0.55).bounds({ min: 0.01 }),
    maxSlopeAngle: f32.default(0.7853982).bounds({ min: 0, max: 1.56 }),
    stepUpHeight: f32.default(0.4).bounds({ min: 0 }),
    stickToFloorDistance: f32.default(0.5).bounds({ min: 0 }),
    mass: f32.default(70).bounds({ min: 0 }),
    maxStrength: f32.default(100).bounds({ min: 0 }),
    gravityScale: f32.default(1),
    layers: u32.default(1),
    mask: u32.default(allLayers),
  },
  { requires: [CharacterMove2D, CharacterState2D, StepPoses], track: true },
);
