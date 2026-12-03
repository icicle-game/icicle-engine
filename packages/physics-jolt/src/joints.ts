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
  readonly constraint: Jolt.Constraint;
  readonly bodyA: Entity;
  readonly bodyB: Entity;
  readonly builtKey: string;
}

export interface JointRow {
  readonly entity: Entity;
  readonly joint: Readonly<PhysicsJoint>;
}

export interface JoltJoints {
  /** Must be called BEFORE removing/destroying a body so no Jolt constraint holds a dangling pointer. */
  onBodyRemoving(bodyEntity: Entity): void;
  /** Reconciles all active `PhysicsJoint` components against Jolt's `PhysicsSystem`. */
  sync(rows: readonly JointRow[]): void;
  dispose(): void;
}

function jointKey(j: Readonly<PhysicsJoint>): string {
  return [
    j.kind,
    j.bodyA,
    j.bodyB,
    ...j.anchorA,
    ...j.anchorB,
    ...j.axisA,
    ...j.axisB,
    j.minLimit,
    j.maxLimit,
    j.motorTarget,
    j.motorMaxForce,
    j.springFrequency,
    j.springDamping,
    j.flags,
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
  // cross(a, ref)
  const cx = ay * ref[2] - az * ref[1];
  const cy = az * ref[0] - ax * ref[2];
  const cz = ax * ref[1] - ay * ref[0];
  return normalizeAxis([cx, cy, cz]);
}

/**
 * Manages native Jolt `TwoBodyConstraint` instances (`fixed`, `point`, `distance`, `hinge`, `slider`)
 * with safe pre-body-destruction cleanup.
 */
export function createJoltJoints(ctx: JointContext): JoltJoints {
  const { jolt: J, joltInterface, physicsSystem } = ctx;
  const entries = new Map<Entity, JointEntry>();

  function removeJoint(entity: Entity): void {
    const entry = entries.get(entity);
    if (!entry) return;
    entries.delete(entity);
    physicsSystem.RemoveConstraint(entry.constraint);
    entry.constraint.Release();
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
        if (j.motorMaxForce > 0) {
          const hinge = J.castObject(constraint, J.HingeConstraint);
          const posMode = (j.flags & PhysicsJointFlags.motorPosition) !== 0;
          hinge.SetMotorState(posMode ? J.EMotorState_Position : J.EMotorState_Velocity);
          if (posMode) hinge.SetTargetAngle(j.motorTarget);
          else hinge.SetTargetAngularVelocity(j.motorTarget);
        }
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
        if (j.motorMaxForce > 0) {
          const slider = J.castObject(constraint, J.SliderConstraint);
          const posMode = (j.flags & PhysicsJointFlags.motorPosition) !== 0;
          slider.SetMotorState(posMode ? J.EMotorState_Position : J.EMotorState_Velocity);
          if (posMode) slider.SetTargetPosition(j.motorTarget);
          else slider.SetTargetVelocity(j.motorTarget);
        }
        for (const o of [s, vAxA, vAxB, vNA, vNB]) J.destroy(o);
        break;
      }
    }

    J.destroy(p1);
    J.destroy(p2);
    if (constraint) {
      constraint.AddRef();
      physicsSystem.AddConstraint(constraint);
    }
    return constraint;
  }

  return {
    onBodyRemoving(bodyEntity) {
      for (const [e, entry] of [...entries]) {
        if (entry.bodyA === bodyEntity || entry.bodyB === bodyEntity) {
          removeJoint(e);
        }
      }
    },
    sync(rows) {
      const alive = new Set<Entity>();
      for (const r of rows) alive.add(r.entity);
      for (const e of [...entries.keys()]) {
        if (!alive.has(e)) removeJoint(e);
      }

      const ordered = [...rows].sort((a, b) => a.entity - b.entity);
      for (const row of ordered) {
        const key = jointKey(row.joint);
        const existing = entries.get(row.entity);
        if (existing && existing.builtKey === key) continue;
        if (existing) removeJoint(row.entity);
        const constraint = buildConstraint(row.joint);
        if (constraint) {
          const toWorld = (row.joint.flags & PhysicsJointFlags.fixedToWorld) !== 0;
          entries.set(row.entity, {
            constraint,
            bodyA: toWorld ? -1 : row.joint.bodyA,
            bodyB: row.joint.bodyB,
            builtKey: key,
          });
        }
      }
    },
    dispose() {
      for (const e of [...entries.keys()]) removeJoint(e);
    },
  };
}
