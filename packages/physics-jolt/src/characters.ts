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
  /** Last position applied to or written back from Jolt (f32-rounded to match Transform storage). */
  lastX: number;
  lastY: number;
  lastZ: number;
  /** Current FixedUpdate input latched during prepare. */
  posX: number;
  posY: number;
  posZ: number;
  velX: number;
  velY: number;
  velZ: number;
  moveFlags: number;
  stepUpHeight: number;
  stickToFloorDistance: number;
  gravityScale: number;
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
  /** Active virtual characters managed by this store. */
  readonly count: number;
  /** Removes a character's Jolt `CharacterVirtual` if present. */
  remove(entity: Entity): void;
  /** Ensures the character exists for `entity` and latches its current-step Transform & move input. */
  prepare(
    entity: Entity,
    planar: boolean,
    config: Readonly<CharacterController>,
    position: readonly [number, number, number],
    moveX: number,
    moveY: number,
    moveZ: number,
    moveFlags: number,
  ): void;
  /** Advances all prepared characters in deterministic ascending-Entity order. */
  step(dt: number, gravity: readonly [number, number, number]): CharacterStepResult[];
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
 * `CharacterController2D` entities with bitwise Teleport detection and deterministic stepping.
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

  function createEntry(
    entity: Entity,
    planar: boolean,
    config: Readonly<CharacterController>,
    position: readonly [number, number, number],
  ): Optional<CharacterEntry> {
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
      lastX: Math.fround(position[0]),
      lastY: Math.fround(position[1]),
      lastZ: planar ? 0 : Math.fround(position[2]),
      posX: position[0],
      posY: position[1],
      posZ: position[2],
      velX: 0,
      velY: 0,
      velZ: 0,
      moveFlags: 0,
      stepUpHeight: config.stepUpHeight,
      stickToFloorDistance: config.stickToFloorDistance,
      gravityScale: config.gravityScale,
    };
    entries.set(entity, entry);
    return entry;
  }

  return {
    remove: destroyEntry,
    prepare(entity, planar, config, position, moveX, moveY, moveZ, moveFlags) {
      const key = configKey(planar, config);
      let entry = entries.get(entity);
      if (entry && entry.builtKey !== key) {
        destroyEntry(entity);
        entry = undefined;
      }
      if (!entry) {
        entry = createEntry(entity, planar, config, position);
        if (!entry) return;
      }
      entry.posX = position[0];
      entry.posY = position[1];
      entry.posZ = position[2];
      entry.velX = moveX;
      entry.velY = moveY;
      entry.velZ = planar ? 0 : moveZ;
      entry.moveFlags = moveFlags;
      entry.stepUpHeight = config.stepUpHeight;
      entry.stickToFloorDistance = config.stickToFloorDistance;
      entry.gravityScale = config.gravityScale;
    },
    step(dt, gravity) {
      if (entries.size === 0) return [];
      const ordered = [...entries.keys()].sort((a, b) => a - b);
      const results: CharacterStepResult[] = [];
      const tempAlloc = joltInterface.GetTempAllocator();

      for (const entity of ordered) {
        const entry = entries.get(entity);
        if (!entry) continue;
        const { cv, planar } = entry;
        const px = entry.posX;
        const py = entry.posY;
        const pz = entry.posZ;
        const effZ = planar ? 0 : pz;
        const teleport = (entry.moveFlags & CharacterMoveFlags.teleport) !== 0;
        const movedExternally =
          teleport ||
          !Object.is(Math.fround(px), entry.lastX) ||
          !Object.is(Math.fround(py), entry.lastY) ||
          (!planar && !Object.is(Math.fround(effZ), entry.lastZ));
        if (movedExternally) {
          tmpPos.Set(px, py, effZ);
          cv.SetPosition(tmpPos);
        }

        cv.UpdateGroundVelocity();
        const gState = cv.GetGroundState();
        const isGrounded = gState === J.EGroundState_OnGround;
        const curVel = cv.GetLinearVelocity();
        const gVel = cv.GetGroundVelocity();

        const jumping = (entry.moveFlags & CharacterMoveFlags.jump) !== 0;
        const gx = gravity[0] * entry.gravityScale;
        const gy = gravity[1] * entry.gravityScale;
        const gz = planar ? 0 : gravity[2] * entry.gravityScale;

        let vy: number;
        if (jumping) {
          vy = entry.velY;
        } else if (isGrounded && curVel.GetY() <= gVel.GetY() + 0.01 && entry.velY <= 0) {
          vy = gVel.GetY();
        } else {
          vy = curVel.GetY() + gy * dt;
        }

        const vx = entry.velX + (isGrounded ? gVel.GetX() : 0);
        const vz = planar ? 0 : entry.velZ + (isGrounded ? gVel.GetZ() : 0);
        tmpVel.Set(vx, vy, vz);
        cv.SetLinearVelocity(tmpVel);

        tmpGrav.Set(gx, gy, gz);
        tmpStepUp.Set(0, entry.stepUpHeight, 0);
        const stickDist = jumping || vy > 0.05 ? 0 : entry.stickToFloorDistance;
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
        entry.lastX = Math.fround(nx);
        entry.lastY = Math.fround(ny);
        entry.lastZ = planar ? 0 : Math.fround(nz);

        results.push({
          entity,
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
    get count() {
      return entries.size;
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
