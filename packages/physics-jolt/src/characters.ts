import type { Entity, Optional, Tuple } from "@icicle-engine/core";
import {
  type CharacterController,
  type CharacterGroundState,
  CharacterMoveFlags,
} from "@icicle-engine/physics";
import type Jolt from "jolt-physics/wasm";

type JoltModule = typeof Jolt;

export interface CharacterContext {
  readonly jolt: JoltModule;
  readonly joltInterface: Jolt.JoltInterface;
  readonly physicsSystem: Jolt.PhysicsSystem;
  objectLayer(planar: boolean, moving: boolean, layers: number, mask: number): Optional<number>;
}

interface CharacterEntry {
  readonly planar: boolean;
  readonly cv: Jolt.CharacterVirtual;
  readonly bpFilter: Jolt.DefaultBroadPhaseLayerFilter;
  readonly objFilter: Jolt.DefaultObjectLayerFilter;
  readonly builtKey: string;
  readonly layer: number;
  lastX: number;
  lastY: number;
  lastZ: number;
}

export interface CharacterInputRow {
  readonly entity: Entity;
  readonly planar: boolean;
  readonly config: Readonly<CharacterController>;
  readonly position: readonly [number, number, number];
  readonly moveVelocity: readonly [number, number, number];
  readonly moveFlags: number;
}

export interface CharacterStepResult {
  readonly entity: Entity;
  readonly planar: boolean;
  readonly position: Tuple<number, 3>;
  readonly velocity: Tuple<number, 3>;
  readonly groundState: CharacterGroundState;
  readonly groundNormal: Tuple<number, 3>;
  readonly groundVelocity: Tuple<number, 3>;
}

export interface JoltCharacters {
  syncAndStep(
    rows: readonly CharacterInputRow[],
    dt: number,
    gravity: readonly [number, number, number],
  ): CharacterStepResult[];
  dispose(): void;
}

function groundStateOf(J: JoltModule, state: Jolt.EGroundState): CharacterGroundState {
  if (state === J.EGroundState_OnGround) return "onGround";
  if (state === J.EGroundState_OnSteepGround) return "onSteepGround";
  if (state === J.EGroundState_NotSupported) return "notSupported";
  return "inAir";
}

function configKey(planar: boolean, c: Readonly<CharacterController>): string {
  return `${planar ? 1 : 0}|${c.radius}|${c.halfHeight}|${c.maxSlopeAngle}|${c.mass}|${c.maxStrength}|${c.layers}|${c.mask}`;
}

/**
 * Manages native Jolt `CharacterVirtual` instances for both 3D `CharacterController` and 2D
 * `CharacterController2D` entities with deterministic ascending-entity stepping.
 */
export function createJoltCharacters(ctx: CharacterContext): JoltCharacters {
  const { jolt: J, joltInterface, physicsSystem } = ctx;
  const entries = new Map<Entity, CharacterEntry>();
  const vsChar = new J.CharacterVsCharacterCollisionSimple();
  const bodyFilter = new J.BodyFilter();
  const shapeFilter = new J.ShapeFilter();
  const extSettings = new J.ExtendedUpdateSettings();
  const tmpPos = new J.RVec3();
  const tmpRot = new J.Quat(0, 0, 0, 1);
  const tmpVel = new J.Vec3();
  const tmpGrav = new J.Vec3();
  const tmpStepUp = new J.Vec3();
  const tmpStick = new J.Vec3();

  function destroyEntry(entity: Entity): void {
    const entry = entries.get(entity);
    if (!entry) return;
    entries.delete(entity);
    vsChar.Remove(entry.cv);
    entry.cv.Release();
    J.destroy(entry.bpFilter);
    J.destroy(entry.objFilter);
  }

  function createEntry(row: CharacterInputRow): Optional<CharacterEntry> {
    const { planar, config, position } = row;
    const layer = ctx.objectLayer(planar, true, config.layers, config.mask);
    if (layer === undefined) return undefined;

    const capsule = new J.CapsuleShape(
      Math.max(0.01, config.halfHeight),
      Math.max(0.01, config.radius),
    );
    capsule.AddRef();

    const settings = new J.CharacterVirtualSettings();
    settings.mShape = capsule;
    settings.mMaxSlopeAngle = config.maxSlopeAngle;
    settings.mMass = config.mass;
    settings.mMaxStrength = config.maxStrength;
    settings.mSupportingVolume = new J.Plane(new J.Vec3(0, 1, 0), -Math.max(0.01, config.radius));

    tmpPos.Set(position[0], position[1], planar ? 0 : position[2]);
    tmpRot.Set(0, 0, 0, 1);
    const cv = new J.CharacterVirtual(settings, tmpPos, tmpRot, physicsSystem);
    cv.AddRef();
    cv.SetCharacterVsCharacterCollision(vsChar);
    vsChar.Add(cv);

    J.destroy(settings.mSupportingVolume);
    J.destroy(settings);
    capsule.Release();

    const bpFilter = new J.DefaultBroadPhaseLayerFilter(
      joltInterface.GetObjectVsBroadPhaseLayerFilter(),
      layer,
    );
    const objFilter = new J.DefaultObjectLayerFilter(
      joltInterface.GetObjectLayerPairFilter(),
      layer,
    );

    const entry: CharacterEntry = {
      planar,
      cv,
      bpFilter,
      objFilter,
      builtKey: configKey(planar, config),
      layer,
      lastX: position[0],
      lastY: position[1],
      lastZ: planar ? 0 : position[2],
    };
    entries.set(row.entity, entry);
    return entry;
  }

  return {
    syncAndStep(rows, dt, gravity) {
      // Remove characters that despawned or lost their component.
      const alive = new Set<Entity>();
      for (const r of rows) alive.add(r.entity);
      for (const e of [...entries.keys()]) {
        if (!alive.has(e)) destroyEntry(e);
      }

      // Deterministic ascending Entity order.
      const ordered = [...rows].sort((a, b) => a.entity - b.entity);
      const results: CharacterStepResult[] = [];
      const tempAlloc = joltInterface.GetTempAllocator();

      for (const row of ordered) {
        const key = configKey(row.planar, row.config);
        let entry = entries.get(row.entity);
        if (entry && entry.builtKey !== key) {
          destroyEntry(row.entity);
          entry = undefined;
        }
        if (!entry) {
          entry = createEntry(row);
          if (!entry) continue;
        }

        const { cv, planar } = entry;
        const [px, py, pz] = row.position;
        const effZ = planar ? 0 : pz;
        const teleport = (row.moveFlags & CharacterMoveFlags.teleport) !== 0;
        const movedExternally =
          teleport ||
          Math.abs(px - entry.lastX) > 1e-4 ||
          Math.abs(py - entry.lastY) > 1e-4 ||
          (!planar && Math.abs(effZ - entry.lastZ) > 1e-4);
        if (movedExternally) {
          tmpPos.Set(px, py, effZ);
          cv.SetPosition(tmpPos);
        }

        cv.UpdateGroundVelocity();
        const gState = cv.GetGroundState();
        const isGrounded = gState === J.EGroundState_OnGround;
        const curVel = cv.GetLinearVelocity();
        const gVel = cv.GetGroundVelocity();

        const jumping = (row.moveFlags & CharacterMoveFlags.jump) !== 0;
        const gx = gravity[0] * row.config.gravityScale;
        const gy = gravity[1] * row.config.gravityScale;
        const gz = planar ? 0 : gravity[2] * row.config.gravityScale;

        let vy: number;
        if (jumping) {
          vy = row.moveVelocity[1];
        } else if (isGrounded && curVel.GetY() <= gVel.GetY() + 0.01 && row.moveVelocity[1] <= 0) {
          vy = gVel.GetY();
        } else {
          vy = curVel.GetY() + gy * dt;
        }

        const vx = row.moveVelocity[0] + (isGrounded ? gVel.GetX() : 0);
        const vz = planar ? 0 : row.moveVelocity[2] + (isGrounded ? gVel.GetZ() : 0);
        tmpVel.Set(vx, vy, vz);
        cv.SetLinearVelocity(tmpVel);

        tmpGrav.Set(gx, gy, gz);
        tmpStepUp.Set(0, row.config.stepUpHeight, 0);
        // Disable floor snapping while jumping upward so jumps leave the ground cleanly.
        const stickDist = jumping || vy > 0.05 ? 0 : row.config.stickToFloorDistance;
        tmpStick.Set(0, -stickDist, 0);
        extSettings.mWalkStairsStepUp = tmpStepUp;
        extSettings.mStickToFloorStepDown = tmpStick;

        cv.ExtendedUpdate(
          dt,
          tmpGrav,
          extSettings,
          entry.bpFilter,
          entry.objFilter,
          bodyFilter,
          shapeFilter,
          tempAlloc,
        );

        const outPos = cv.GetPosition();
        const outVel = cv.GetLinearVelocity();
        const outNorm = cv.GetGroundNormal();
        const outGVel = cv.GetGroundVelocity();
        const outState = groundStateOf(J, cv.GetGroundState());

        const nx = outPos.GetX();
        const ny = outPos.GetY();
        const nz = planar ? pz : outPos.GetZ();
        entry.lastX = nx;
        entry.lastY = ny;
        entry.lastZ = planar ? 0 : nz;

        results.push({
          entity: row.entity,
          planar,
          position: [nx, ny, nz],
          velocity: [outVel.GetX(), outVel.GetY(), planar ? 0 : outVel.GetZ()],
          groundState: outState,
          groundNormal: [outNorm.GetX(), outNorm.GetY(), planar ? 0 : outNorm.GetZ()],
          groundVelocity: [outGVel.GetX(), outGVel.GetY(), planar ? 0 : outGVel.GetZ()],
        });
      }

      return results;
    },
    dispose() {
      for (const e of [...entries.keys()]) destroyEntry(e);
      for (const o of [
        vsChar,
        bodyFilter,
        shapeFilter,
        extSettings,
        tmpPos,
        tmpRot,
        tmpVel,
        tmpGrav,
        tmpStepUp,
        tmpStick,
      ]) {
        J.destroy(o);
      }
    },
  };
}
