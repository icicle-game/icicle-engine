import {
  type ComponentOf,
  defineComponent,
  defineSystem,
  defineSystemSet,
  defineTag,
  type Entity,
  enumOf,
  evaluateVolumeWeight,
  FixedUpdate,
  f32,
  GlobalTransform,
  globalMatrix,
  isVolumeEnabled,
  isVolumeUnbound,
  opt,
  type PlacedSystem,
  query,
  type ResourceOf,
  read,
  res,
  type SystemSet,
  signedDistanceToVolume,
  type Tag,
  Time,
  Transform,
  type Tuple,
  u32,
  Volume,
  vec3f,
  volumeMatrixOf,
  type World,
  write,
} from "@icicle-engine/core";
import { Collider, PhysicsSet, RigidBody, Velocity } from "./bodies.ts";
import { CharacterController, CharacterMove } from "./character.ts";

/** Bitmask flags stored in `PhysicsVolume.flags`. */
export const PhysicsVolumeFlag: {
  readonly OverrideGravity: 1;
  readonly Fluid: 2;
  readonly AffectCharacters: 4;
} = {
  OverrideGravity: 1,
  Fluid: 2,
  AffectCharacters: 4,
} as const;

/**
 * Spatial region modifying gravity, fluid drag, buoyancy and directional acceleration
 * for overlapping dynamic `RigidBody` and (optionally) `CharacterController` Entities.
 * Applied via velocity deltas before `PhysicsSet` so physics backends never rebuild bodies.
 */
export interface PhysicsVolume {
  gravity: Tuple<number, 3>;
  gravityScale: number;
  linearDrag: number;
  angularDrag: number;
  /** World-space directional acceleration in m/s² (e.g. wind tunnel, updraft, water current). */
  force: Tuple<number, 3>;
  /** Upward multiplier opposing world gravity when `PhysicsVolumeFlag.Fluid` is set. */
  buoyancy: number;
  flags: number;
  /** Bitmask matched against `Collider.layers` (or `CharacterController.layers`). */
  filterMask: number;
}

export const PhysicsVolume: ComponentOf<PhysicsVolume> = defineComponent(
  "icicle.PhysicsVolume",
  {
    gravity: vec3f.default([0, -9.81, 0]),
    gravityScale: f32.default(1),
    linearDrag: f32.default(0).bounds({ min: 0 }),
    angularDrag: f32.default(0).bounds({ min: 0 }),
    force: vec3f.default([0, 0, 0]),
    buoyancy: f32.default(0).bounds({ min: 0 }),
    flags: u32.default(PhysicsVolumeFlag.AffectCharacters),
    filterMask: u32.default(0xffffffff),
  },
  { requires: [Volume] },
);

/** Invisible static barrier whose `RigidBody` and `Collider` stay synchronized with its `Volume`. */
export const BlockingVolume: Tag = defineTag("icicle.BlockingVolume", {
  requires: [Volume, RigidBody, Collider],
});

/** Restricts `NavMesh` baking geometry collection to static geometry inside one or more bounds volumes. */
export const NavBoundsVolume: Tag = defineTag("icicle.NavBoundsVolume", {
  requires: [Volume],
});

/** Excludes (or re-includes at higher `Volume.priority`) static triangles during `NavMesh` baking. */
export interface NavModifierVolume {
  mode: "exclude" | "include";
}

export const NavModifierVolume: ComponentOf<NavModifierVolume> = defineComponent(
  "icicle.NavModifierVolume",
  { mode: enumOf("exclude", "include") },
  { requires: [Volume] },
);

interface ActivePhysicsVol {
  readonly entity: Entity;
  readonly priority: number;
  readonly volume: Volume;
  readonly matrix: Tuple<number, 12>;
  readonly physics: PhysicsVolume;
}

/** System set executing `PhysicsVolume` forces right before `PhysicsSet` (and after `NavPlugin`). */
export const PhysicsVolumeSet: SystemSet = defineSystemSet("icicle.physics.volume", {
  before: [PhysicsSet],
});

function matrixOf(gt: GlobalTransform, tf: Transform): Tuple<number, 12> {
  const m = gt.matrix;
  for (let i = 0; i < 12; i++) {
    if ((m[i] ?? 0) !== 0) return [...m] as Tuple<number, 12>;
  }
  return globalMatrix(tf);
}

function lerp(a: number, b: number, t: number): number {
  return a + (b - a) * t;
}

/** Creates the `FixedUpdate` system applying active `PhysicsVolume` forces and drag without rebuilding bodies. */
export function createApplyPhysicsVolumesSystem(
  gravityResource: ResourceOf<{ value: Tuple<number, 3> }>,
): PlacedSystem {
  return defineSystem({
    id: "icicle.physics.volumes",
    on: FixedUpdate,
    in: [PhysicsVolumeSet],
    edit: "skip",
    params: {
      time: res(Time),
      gravity: res(gravityResource),
      volumeQuery: query([
        read(PhysicsVolume),
        read(Volume),
        read(GlobalTransform),
        read(Transform),
      ]),
      bodies: query([
        read(RigidBody),
        opt(Collider),
        read(GlobalTransform),
        read(Transform),
        write(Velocity),
      ]),
      characters: query([
        read(CharacterController),
        read(GlobalTransform),
        read(Transform),
        write(CharacterMove),
      ]),
    },
    run({ time, gravity, volumeQuery, bodies, characters }) {
      const volumes: ActivePhysicsVol[] = [];
      volumeQuery.forEach((phys, vol, gt, tf, e) => {
        if (!isVolumeEnabled(vol)) return;
        volumes.push({
          entity: e,
          priority: vol.priority,
          volume: {
            shape: vol.shape,
            halfExtents: [vol.halfExtents[0], vol.halfExtents[1], vol.halfExtents[2]],
            radius: vol.radius,
            halfHeight: vol.halfHeight,
            priority: vol.priority,
            blendRadius: vol.blendRadius,
            weight: vol.weight,
            channel: vol.channel,
            flags: vol.flags,
          },
          matrix: matrixOf(gt, tf),
          physics: {
            gravity: [phys.gravity[0], phys.gravity[1], phys.gravity[2]],
            gravityScale: phys.gravityScale,
            linearDrag: phys.linearDrag,
            angularDrag: phys.angularDrag,
            force: [phys.force[0], phys.force[1], phys.force[2]],
            buoyancy: phys.buoyancy,
            flags: phys.flags,
            filterMask: phys.filterMask,
          },
        });
      });
      if (volumes.length === 0) return;
      volumes.sort((a, b) => a.priority - b.priority || a.entity - b.entity);
      const dt = time.dt;
      if (dt <= 0) return;
      const wg = gravity.value;

      // Dynamic RigidBodies: modify Velocity only; leave RigidBody fields immutable.
      bodies.forEach((rb, col, gt, tf, vel) => {
        if (rb.kind !== "dynamic") return;
        const layers = col ? col.layers : 0xffffffff;
        const m = matrixOf(gt, tf);
        const pos: readonly [number, number, number] = [m[3], m[7], m[11]];

        let gx = wg[0] * rb.gravityScale;
        let gy = wg[1] * rb.gravityScale;
        let gz = wg[2] * rb.gravityScale;
        let fx = 0;
        let fy = 0;
        let fz = 0;
        let linDrag = 0;
        let angDrag = 0;
        let touched = false;

        for (const av of volumes) {
          if ((layers & av.physics.filterMask) === 0) continue;
          const weight = evaluateVolumeWeight(pos, av.matrix, av.volume);
          if (weight <= 0) continue;
          touched = true;
          const p = av.physics;
          const override = (p.flags & PhysicsVolumeFlag.OverrideGravity) !== 0;
          const targetGx = override ? p.gravity[0] : wg[0] * p.gravityScale * rb.gravityScale;
          const targetGy = override ? p.gravity[1] : wg[1] * p.gravityScale * rb.gravityScale;
          const targetGz = override ? p.gravity[2] : wg[2] * p.gravityScale * rb.gravityScale;
          gx = lerp(gx, targetGx, weight);
          gy = lerp(gy, targetGy, weight);
          gz = lerp(gz, targetGz, weight);
          if ((p.flags & PhysicsVolumeFlag.Fluid) !== 0 && p.buoyancy > 0) {
            fx -= wg[0] * p.buoyancy * weight;
            fy -= wg[1] * p.buoyancy * weight;
            fz -= wg[2] * p.buoyancy * weight;
          }
          fx += p.force[0] * weight;
          fy += p.force[1] * weight;
          fz += p.force[2] * weight;
          linDrag = lerp(linDrag, p.linearDrag, weight);
          angDrag = lerp(angDrag, p.angularDrag, weight);
        }
        if (!touched) return;

        const dgx = gx - wg[0] * rb.gravityScale;
        const dgy = gy - wg[1] * rb.gravityScale;
        const dgz = gz - wg[2] * rb.gravityScale;
        const linDecay = linDrag > 0 ? Math.exp(-linDrag * dt) : 1;
        const angDecay = angDrag > 0 ? Math.exp(-angDrag * dt) : 1;
        vel.linear = [
          (vel.linear[0] + (dgx + fx) * dt) * linDecay,
          (vel.linear[1] + (dgy + fy) * dt) * linDecay,
          (vel.linear[2] + (dgz + fz) * dt) * linDecay,
        ];
        vel.angular = [
          vel.angular[0] * angDecay,
          vel.angular[1] * angDecay,
          vel.angular[2] * angDecay,
        ];
      });

      // CharacterControllers: apply force, buoyancy and drag onto CharacterMove.velocity.
      characters.forEach((cc, gt, tf, cm) => {
        const m = matrixOf(gt, tf);
        const pos: readonly [number, number, number] = [m[3], m[7], m[11]];

        let fx = 0;
        let fy = 0;
        let fz = 0;
        let linDrag = 0;
        let touched = false;

        for (const av of volumes) {
          if ((av.physics.flags & PhysicsVolumeFlag.AffectCharacters) === 0) continue;
          if ((cc.layers & av.physics.filterMask) === 0) continue;
          const weight = evaluateVolumeWeight(pos, av.matrix, av.volume);
          if (weight <= 0) continue;
          touched = true;
          const p = av.physics;
          if ((p.flags & PhysicsVolumeFlag.Fluid) !== 0 && p.buoyancy > 0) {
            fx -= wg[0] * p.buoyancy * weight;
            fy -= wg[1] * p.buoyancy * weight;
            fz -= wg[2] * p.buoyancy * weight;
          }
          fx += p.force[0] * weight;
          fy += p.force[1] * weight;
          fz += p.force[2] * weight;
          linDrag = lerp(linDrag, p.linearDrag, weight);
        }
        if (!touched) return;

        const decay = linDrag > 0 ? Math.exp(-linDrag * dt) : 1;
        cm.velocity = [
          (cm.velocity[0] + fx * dt) * decay,
          (cm.velocity[1] + fy * dt) * decay,
          (cm.velocity[2] + fz * dt) * decay,
        ];
      });
    },
  });
}

/** Keeps each `BlockingVolume`'s static `RigidBody` and `Collider` in sync with its `Volume` shape. */
export const syncBlockingVolumes: PlacedSystem = defineSystem({
  id: "icicle.physics.blocking_volumes",
  on: FixedUpdate,
  in: [PhysicsSet],
  before: ["icicle.physics.prepare"],
  params: {
    blockers: query([read(Volume), write(RigidBody), write(Collider)], { with: [BlockingVolume] }),
  },
  run({ blockers }) {
    blockers.forEach((vol, rb, col) => {
      if (rb.kind !== "static") {
        rb.kind = "static";
      }
      const needSync =
        col.shape !== vol.shape ||
        col.halfExtents[0] !== vol.halfExtents[0] ||
        col.halfExtents[1] !== vol.halfExtents[1] ||
        col.halfExtents[2] !== vol.halfExtents[2] ||
        col.radius !== vol.radius ||
        col.halfHeight !== vol.halfHeight;
      if (needSync) {
        col.shape = vol.shape;
        col.halfExtents = [vol.halfExtents[0], vol.halfExtents[1], vol.halfExtents[2]];
        col.radius = vol.radius;
        col.halfHeight = vol.halfHeight;
      }
    });
  },
});

type Vec3 = readonly [number, number, number];

function clipPolygonPlane(poly: Vec3[], nx: number, ny: number, nz: number, d: number): Vec3[] {
  if (poly.length === 0) return poly;
  const out: Vec3[] = [];
  let prev = poly[poly.length - 1] as Vec3;
  let prevDist = prev[0] * nx + prev[1] * ny + prev[2] * nz - d;
  for (const curr of poly) {
    const currDist = curr[0] * nx + curr[1] * ny + curr[2] * nz - d;
    const prevIn = prevDist <= 1e-5;
    const currIn = currDist <= 1e-5;
    if (prevIn !== currIn) {
      const denom = prevDist - currDist;
      const t = Math.abs(denom) > 1e-9 ? prevDist / denom : 0;
      out.push([
        prev[0] + (curr[0] - prev[0]) * t,
        prev[1] + (curr[1] - prev[1]) * t,
        prev[2] + (curr[2] - prev[2]) * t,
      ]);
    }
    if (currIn) out.push(curr);
    prev = curr;
    prevDist = currDist;
  }
  return out;
}

function clipTriangleToBoxVolume(
  a: Vec3,
  b: Vec3,
  c: Vec3,
  m: readonly number[],
  halfExtents: readonly [number, number, number],
): Vec3[] {
  const tx = m[3] ?? 0;
  const ty = m[7] ?? 0;
  const tz = m[11] ?? 0;
  const ax: Vec3 = [m[0] ?? 0, m[4] ?? 0, m[8] ?? 0];
  const ay: Vec3 = [m[1] ?? 0, m[5] ?? 0, m[9] ?? 0];
  const az: Vec3 = [m[2] ?? 0, m[6] ?? 0, m[10] ?? 0];
  const sx = Math.hypot(ax[0], ax[1], ax[2]);
  const sy = Math.hypot(ay[0], ay[1], ay[2]);
  const sz = Math.hypot(az[0], az[1], az[2]);
  if (sx <= 1e-8 || sy <= 1e-8 || sz <= 1e-8) return [];
  const ux: Vec3 = [ax[0] / sx, ax[1] / sx, ax[2] / sx];
  const uy: Vec3 = [ay[0] / sy, ay[1] / sy, ay[2] / sy];
  const uz: Vec3 = [az[0] / sz, az[1] / sz, az[2] / sz];
  const hx = Math.max(0, halfExtents[0]) * sx;
  const hy = Math.max(0, halfExtents[1]) * sy;
  const hz = Math.max(0, halfExtents[2]) * sz;
  let poly: Vec3[] = [a, b, c];
  const axes: ReadonlyArray<readonly [Vec3, number]> = [
    [ux, hx],
    [uy, hy],
    [uz, hz],
  ];
  for (const [[nx, ny, nz], h] of axes) {
    const cDot = tx * nx + ty * ny + tz * nz;
    poly = clipPolygonPlane(poly, nx, ny, nz, cDot + h);
    if (poly.length < 3) return [];
    poly = clipPolygonPlane(poly, -nx, -ny, -nz, -cDot + h);
    if (poly.length < 3) return [];
  }
  return poly;
}

/** Filters and clips raw world-space triangle floats against active `NavBoundsVolume` and `NavModifierVolume` Entities. */
export function filterNavTrianglesByVolumes(w: World, raw: readonly number[]): Float32Array {
  const bounds: Array<{ readonly volume: Volume; readonly matrix: Tuple<number, 12> }> = [];
  const modifiers: Array<{
    readonly entity: Entity;
    readonly priority: number;
    readonly mode: "exclude" | "include";
    readonly volume: Volume;
    readonly matrix: Tuple<number, 12>;
  }> = [];

  for (const arch of w.archetypes) {
    if (!arch.has(Volume)) continue;
    const isBound = arch.has(NavBoundsVolume);
    const isMod = arch.has(NavModifierVolume);
    if (!isBound && !isMod) continue;
    for (const chunk of arch.chunks) {
      for (let i = 0; i < chunk.length; i++) {
        const e = chunk.entities[i] as Entity;
        const vol = w.get(e, Volume);
        if (!vol || !isVolumeEnabled(vol)) continue;
        const mat = volumeMatrixOf(w, e);
        if (isBound) bounds.push({ volume: vol, matrix: mat });
        if (isMod) {
          const mod = w.get(e, NavModifierVolume);
          if (mod) {
            modifiers.push({
              entity: e,
              priority: vol.priority,
              mode: mod.mode,
              volume: vol,
              matrix: mat,
            });
          }
        }
      }
    }
  }

  if (bounds.length === 0 && modifiers.length === 0) return new Float32Array(raw);
  modifiers.sort((a, b) => a.priority - b.priority || a.entity - b.entity);

  const bounded: number[] = [];
  if (bounds.length === 0 || bounds.some((b) => isVolumeUnbound(b.volume))) {
    for (let i = 0; i < raw.length; i++) bounded.push(raw[i] as number);
  } else {
    for (let i = 0; i < raw.length; i += 9) {
      const a: Vec3 = [raw[i] as number, raw[i + 1] as number, raw[i + 2] as number];
      const b: Vec3 = [raw[i + 3] as number, raw[i + 4] as number, raw[i + 5] as number];
      const c: Vec3 = [raw[i + 6] as number, raw[i + 7] as number, raw[i + 8] as number];
      for (const bv of bounds) {
        if (bv.volume.shape === "box") {
          const poly = clipTriangleToBoxVolume(a, b, c, bv.matrix, bv.volume.halfExtents);
          for (let k = 1; k + 1 < poly.length; k++) {
            const p0 = poly[0] as Vec3;
            const p1 = poly[k] as Vec3;
            const p2 = poly[k + 1] as Vec3;
            bounded.push(p0[0], p0[1], p0[2], p1[0], p1[1], p1[2], p2[0], p2[1], p2[2]);
          }
        } else {
          const cx = (a[0] + b[0] + c[0]) / 3;
          const cy = (a[1] + b[1] + c[1]) / 3;
          const cz = (a[2] + b[2] + c[2]) / 3;
          if (
            signedDistanceToVolume([cx, cy, cz], bv.matrix, bv.volume) <= 0 ||
            signedDistanceToVolume(a, bv.matrix, bv.volume) <= 0 ||
            signedDistanceToVolume(b, bv.matrix, bv.volume) <= 0 ||
            signedDistanceToVolume(c, bv.matrix, bv.volume) <= 0
          ) {
            bounded.push(a[0], a[1], a[2], b[0], b[1], b[2], c[0], c[1], c[2]);
            break;
          }
        }
      }
    }
  }

  if (modifiers.length === 0) return new Float32Array(bounded);

  const out: number[] = [];
  for (let i = 0; i < bounded.length; i += 9) {
    const cx =
      ((bounded[i] as number) + (bounded[i + 3] as number) + (bounded[i + 6] as number)) / 3;
    const cy =
      ((bounded[i + 1] as number) + (bounded[i + 4] as number) + (bounded[i + 7] as number)) / 3;
    const cz =
      ((bounded[i + 2] as number) + (bounded[i + 5] as number) + (bounded[i + 8] as number)) / 3;
    const centroid: Vec3 = [cx, cy, cz];
    let excluded = false;
    for (const mod of modifiers) {
      if (
        isVolumeUnbound(mod.volume) ||
        signedDistanceToVolume(centroid, mod.matrix, mod.volume) <= 0
      ) {
        excluded = mod.mode === "exclude";
      }
    }
    if (!excluded) {
      for (let k = 0; k < 9; k++) out.push(bounded[i + k] as number);
    }
  }
  return new Float32Array(out);
}
