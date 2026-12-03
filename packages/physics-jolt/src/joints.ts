import type { Entity, Optional } from "@icicle-engine/core";
import { type PhysicsJoint, PhysicsJointFlags } from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;

export interface JointContext {
  readonly jolt: JoltModule;
  readonly joltInterface: Jolt.JoltInterface;
  readonly physicsSystem: Jolt.PhysicsSystem;
  bodyOf(entity: Entity): Optional<Jolt.Body>;
}

interface JointEntry {
  readonly kind: PhysicsJoint["kind"];
  readonly constraint: Jolt.Constraint;
  readonly bodyA: Entity;
  readonly bodyB: Entity;
  readonly structuralKey: string;
  motorTarget: number;
  motorPosition: boolean;
}

export interface JoltJoints {
  /** Active Jolt constraints currently attached to the PhysicsSystem. */
  readonly count: number;
  /** Number of Jolt constraints constructed over this store's lifetime (monotonic, for diagnostics/tests). */
  readonly buildCount: number;
  /** Must be called before destroying a Jolt body so no constraint retains a dangling body reference. */
  onBodyRemoving(bodyEntity: Entity): void;
  /**
   * Reconciles `touched` joint entities (plus any previously pending joints whose bodies may now
   * exist when `retryPending` is true). Live motor targets update in place without rebuilding.
   */
  sync(
    touched: Iterable<Entity>,
    lookup: (entity: Entity) => Optional<Readonly<PhysicsJoint>>,
    retryPending: boolean,
  ): void;
  dispose(): void;
}

/** Structural key excluding live motorTarget and motorPosition mode (which update in place). */
function structuralKey(j: Readonly<PhysicsJoint>): string {
  const fixedToWorld = (j.flags & PhysicsJointFlags.fixedToWorld) !== 0 ? 1 : 0;
  return [
    j.kind,
    j.bodyA,
    j.bodyB,
    j.anchorA[0],
    j.anchorA[1],
    j.anchorA[2],
    j.anchorB[0],
    j.anchorB[1],
    j.anchorB[2],
    j.axisA[0],
    j.axisA[1],
    j.axisA[2],
    j.axisB[0],
    j.axisB[1],
    j.axisB[2],
    j.minLimit,
    j.maxLimit,
    j.motorMaxForce,
    j.springFrequency,
    j.springDamping,
    fixedToWorld,
  ].join("|");
}

function normalizeAxis(a: readonly [number, number, number]): [number, number, number] {
  const len = Math.hypot(a[0], a[1], a[2]);
  if (len < 1e-6) return [0, 1, 0];
  return [a[0] / len, a[1] / len, a[2] / len];
}

function perpendicularAxis(a: readonly [number, number, number]): [number, number, number] {
  const [ax, ay, az] = normalizeAxis(a);
  const ref: [number, number, number] = Math.abs(ay) < 0.9 ? [0, 1, 0] : [1, 0, 0];
  const cx = ay * ref[2] - az * ref[1];
  const cy = az * ref[0] - ax * ref[2];
  const cz = ax * ref[1] - ay * ref[0];
  return normalizeAxis([cx, cy, cz]);
}

/**
 * Manages native Jolt `TwoBodyConstraint` instances (`fixed`, `point`, `distance`, `hinge`, `slider`)
 * with in-place motor updates and safe pre-body-destruction cleanup.
 */
export function createJoltJoints(ctx: JointContext): JoltJoints {
  const { jolt: J, joltInterface, physicsSystem } = ctx;
  const entries = new Map<Entity, JointEntry>();
  /** Joint entities waiting for one or both attached bodies to exist in Jolt. */
  const pending = new Set<Entity>();
  let builds = 0;

  function removeJoint(entity: Entity): void {
    pending.delete(entity);
    const entry = entries.get(entity);
    if (!entry) return;
    entries.delete(entity);
    physicsSystem.RemoveConstraint(entry.constraint);
    entry.constraint.Release();
  }

  function applyMotor(
    kind: PhysicsJoint["kind"],
    constraint: Jolt.Constraint,
    j: Readonly<PhysicsJoint>,
  ): void {
    if (j.motorMaxForce <= 0) return;
    const posMode = (j.flags & PhysicsJointFlags.motorPosition) !== 0;
    if (kind === "hinge") {
      const hinge = J.castObject(constraint, J.HingeConstraint);
      hinge.SetMotorState(posMode ? J.EMotorState_Position : J.EMotorState_Velocity);
      if (posMode) hinge.SetTargetAngle(j.motorTarget);
      else hinge.SetTargetAngularVelocity(j.motorTarget);
    } else if (kind === "slider") {
      const slider = J.castObject(constraint, J.SliderConstraint);
      slider.SetMotorState(posMode ? J.EMotorState_Position : J.EMotorState_Velocity);
      if (posMode) slider.SetTargetPosition(j.motorTarget);
      else slider.SetTargetVelocity(j.motorTarget);
    }
  }

  function buildConstraint(j: Readonly<PhysicsJoint>): Optional<Jolt.Constraint> {
    const bodyB = ctx.bodyOf(j.bodyB);
    if (!bodyB) return undefined;
    const toWorld = (j.flags & PhysicsJointFlags.fixedToWorld) !== 0;
    const bodyA = toWorld ? joltInterface.sGetFixedToWorldBody() : ctx.bodyOf(j.bodyA);
    if (!bodyA) return undefined;
    if (!toWorld && j.bodyA === j.bodyB) return undefined;

    const p1 = new J.RVec3(j.anchorA[0], j.anchorA[1], j.anchorA[2]);
    const p2 = new J.RVec3(j.anchorB[0], j.anchorB[1], j.anchorB[2]);
    const hasLimits = j.minLimit <= j.maxLimit;
    let constraint: Optional<Jolt.Constraint>;

    switch (j.kind) {
      case "fixed": {
        const s = new J.FixedConstraintSettings();
        s.mSpace = J.EConstraintSpace_LocalToBodyCOM;
        s.mAutoDetectPoint = false;
        s.mPoint1 = p1;
        s.mPoint2 = p2;
        constraint = s.Create(bodyA, bodyB);
        J.destroy(s);
        break;
      }
      case "point": {
        const s = new J.PointConstraintSettings();
        s.mSpace = J.EConstraintSpace_LocalToBodyCOM;
        s.mPoint1 = p1;
        s.mPoint2 = p2;
        constraint = s.Create(bodyA, bodyB);
        J.destroy(s);
        break;
      }
      case "distance": {
        const s = new J.DistanceConstraintSettings();
        s.mSpace = J.EConstraintSpace_LocalToBodyCOM;
        s.mPoint1 = p1;
        s.mPoint2 = p2;
        if (hasLimits) {
          s.mMinDistance = Math.max(0, j.minLimit);
          s.mMaxDistance = Math.max(s.mMinDistance, j.maxLimit);
        }
        if (j.springFrequency > 0) {
          s.mLimitsSpringSettings.mMode = J.ESpringMode_FrequencyAndDamping;
          s.mLimitsSpringSettings.mFrequency = j.springFrequency;
          s.mLimitsSpringSettings.mDamping = j.springDamping;
        }
        constraint = s.Create(bodyA, bodyB);
        J.destroy(s);
        break;
      }
      case "hinge": {
        const axA = normalizeAxis(j.axisA);
        const axB = normalizeAxis(j.axisB);
        const nA = perpendicularAxis(axA);
        const nB = perpendicularAxis(axB);
        const vAxA = new J.Vec3(axA[0], axA[1], axA[2]);
        const vAxB = new J.Vec3(axB[0], axB[1], axB[2]);
        const vNA = new J.Vec3(nA[0], nA[1], nA[2]);
        const vNB = new J.Vec3(nB[0], nB[1], nB[2]);
        const s = new J.HingeConstraintSettings();
        s.mSpace = J.EConstraintSpace_LocalToBodyCOM;
        s.mPoint1 = p1;
        s.mPoint2 = p2;
        s.mHingeAxis1 = vAxA;
        s.mHingeAxis2 = vAxB;
        s.mNormalAxis1 = vNA;
        s.mNormalAxis2 = vNB;
        if (hasLimits) {
          s.mLimitsMin = j.minLimit;
          s.mLimitsMax = j.maxLimit;
        }
        if (j.springFrequency > 0) {
          s.mLimitsSpringSettings.mMode = J.ESpringMode_FrequencyAndDamping;
          s.mLimitsSpringSettings.mFrequency = j.springFrequency;
          s.mLimitsSpringSettings.mDamping = j.springDamping;
        }
        if (j.motorMaxForce > 0) {
          s.mMotorSettings.mMinTorqueLimit = -j.motorMaxForce;
          s.mMotorSettings.mMaxTorqueLimit = j.motorMaxForce;
        }
        constraint = s.Create(bodyA, bodyB);
        applyMotor("hinge", constraint, j);
        for (const o of [s, vAxA, vAxB, vNA, vNB]) J.destroy(o);
        break;
      }
      case "slider": {
        const axA = normalizeAxis(j.axisA);
        const axB = normalizeAxis(j.axisB);
        const nA = perpendicularAxis(axA);
        const nB = perpendicularAxis(axB);
        const vAxA = new J.Vec3(axA[0], axA[1], axA[2]);
        const vAxB = new J.Vec3(axB[0], axB[1], axB[2]);
        const vNA = new J.Vec3(nA[0], nA[1], nA[2]);
        const vNB = new J.Vec3(nB[0], nB[1], nB[2]);
        const s = new J.SliderConstraintSettings();
        s.mSpace = J.EConstraintSpace_LocalToBodyCOM;
        s.mAutoDetectPoint = false;
        s.mPoint1 = p1;
        s.mPoint2 = p2;
        s.mSliderAxis1 = vAxA;
        s.mSliderAxis2 = vAxB;
        s.mNormalAxis1 = vNA;
        s.mNormalAxis2 = vNB;
        if (hasLimits) {
          s.mLimitsMin = j.minLimit;
          s.mLimitsMax = j.maxLimit;
        }
        if (j.springFrequency > 0) {
          s.mLimitsSpringSettings.mMode = J.ESpringMode_FrequencyAndDamping;
          s.mLimitsSpringSettings.mFrequency = j.springFrequency;
          s.mLimitsSpringSettings.mDamping = j.springDamping;
        }
        if (j.motorMaxForce > 0) {
          s.mMotorSettings.mMinForceLimit = -j.motorMaxForce;
          s.mMotorSettings.mMaxForceLimit = j.motorMaxForce;
        }
        constraint = s.Create(bodyA, bodyB);
        applyMotor("slider", constraint, j);
        for (const o of [s, vAxA, vAxB, vNA, vNB]) J.destroy(o);
        break;
      }
    }

    J.destroy(p1);
    J.destroy(p2);
    if (constraint) {
      constraint.AddRef();
      physicsSystem.AddConstraint(constraint);
      builds++;
    }
    return constraint;
  }

  return {
    get buildCount() {
      return builds;
    },
    onBodyRemoving(bodyEntity) {
      for (const [e, entry] of [...entries]) {
        if (entry.bodyA === bodyEntity || entry.bodyB === bodyEntity) {
          removeJoint(e);
          // Body may be rebuilt on the same prepare; retry attaching after new bodies are created.
          pending.add(e);
        }
      }
    },
    sync(touched, lookup, retryPending) {
      const work = new Set<Entity>();
      for (const e of touched) work.add(e);
      if (retryPending) {
        for (const e of pending) work.add(e);
      }
      if (work.size === 0) return;

      const ordered = [...work].sort((a, b) => a - b);
      for (const entity of ordered) {
        const j = lookup(entity);
        if (!j) {
          removeJoint(entity);
          continue;
        }
        const key = structuralKey(j);
        const existing = entries.get(entity);
        if (existing && existing.structuralKey === key) {
          const posMode = (j.flags & PhysicsJointFlags.motorPosition) !== 0;
          if (
            !Object.is(existing.motorTarget, j.motorTarget) ||
            existing.motorPosition !== posMode
          ) {
            applyMotor(existing.kind, existing.constraint, j);
            existing.motorTarget = j.motorTarget;
            existing.motorPosition = posMode;
          }
          continue;
        }
        if (existing) removeJoint(entity);
        const constraint = buildConstraint(j);
        if (constraint) {
          pending.delete(entity);
          const toWorld = (j.flags & PhysicsJointFlags.fixedToWorld) !== 0;
          entries.set(entity, {
            kind: j.kind,
            constraint,
            bodyA: toWorld ? -1 : j.bodyA,
            bodyB: j.bodyB,
            structuralKey: key,
            motorTarget: j.motorTarget,
            motorPosition: (j.flags & PhysicsJointFlags.motorPosition) !== 0,
          });
        } else {
          pending.add(entity);
        }
      }
    },
    get count() {
      return entries.size;
    },
    dispose() {
      for (const e of [...entries.keys()]) removeJoint(e);
      pending.clear();
    },
  };
}
