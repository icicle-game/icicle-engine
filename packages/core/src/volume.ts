import type { Optional } from "@icicle-engine/types";
import {
  type AnyComponent,
  type ComponentOf,
  defineComponent,
  type Entity,
  entity,
  enumOf,
  f32,
  i32,
  type Tuple,
  u32,
  vec3f,
} from "./component.ts";
import { defineMethod, type MethodOf } from "./inspection.ts";
import { defineMessage, type MessageOf } from "./message.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { resolveEntity } from "./prepared-write.ts";
import { invalidParams } from "./protocol-error.ts";
import { query, read } from "./query.ts";
import { defineObjectResource, type ObjectResource, ResourceKind } from "./resource.ts";
import { PostUpdate } from "./schedule.ts";
import { type Schema, schema } from "./schema.ts";
import { defineSystem, defineSystemSet, res, type SystemSet, writeMessages } from "./system.ts";
import { Time } from "./time.ts";
import { GlobalTransform, globalMatrix, Transform, TransformPlugin } from "./transform.ts";
import type { World, WorldData } from "./world.ts";
import { entityRef } from "./world-methods.ts";

/** Supported primitive shapes for a spatial `Volume`. */
export const VOLUME_SHAPES: readonly ["box", "sphere", "capsule"] = [
  "box",
  "sphere",
  "capsule",
] as const;

/** Primitive shape of a spatial `Volume`. */
export type VolumeShape = (typeof VOLUME_SHAPES)[number];

/** Bitmask flags stored in `Volume.flags`. */
export const VolumeFlag: { readonly Enabled: 1; readonly Unbound: 2 } = {
  Enabled: 1,
  Unbound: 2,
} as const;

/** Bitmask flags stored in `TriggerVolume.flags`. */
export const TriggerVolumeFlag: { readonly Once: 1 } = {
  Once: 1,
} as const;

/** Shared spatial region component composed with domain components across subsystems. */
export interface Volume {
  shape: VolumeShape;
  halfExtents: Tuple<number, 3>;
  radius: number;
  halfHeight: number;
  priority: number;
  blendRadius: number;
  weight: number;
  channel: number;
  flags: number;
}

/** Shared spatial region component (`box`, `sphere`, or Y-axis `capsule`). */
export const Volume: ComponentOf<Volume> = defineComponent(
  "icicle.Volume",
  {
    shape: enumOf("box", "sphere", "capsule"),
    halfExtents: vec3f.default([1, 1, 1]).unit("m"),
    radius: f32.default(1).unit("m").bounds({ min: 0 }),
    halfHeight: f32.default(1).unit("m").bounds({ min: 0 }),
    priority: i32.default(0),
    blendRadius: f32.default(0).unit("m").bounds({ min: 0 }),
    weight: f32.default(1).slider({ min: 0, max: 1 }),
    channel: u32.default(1),
    flags: u32.default(VolumeFlag.Enabled),
  },
  { requires: [Transform], track: true },
);

/** Marks an Entity tracked by `TriggerVolume` and `KillVolume` overlap checks. */
export interface VolumeTarget {
  mask: number;
}

export const VolumeTarget: ComponentOf<VolumeTarget> = defineComponent(
  "icicle.VolumeTarget",
  { mask: u32.default(0xffffffff) },
  { requires: [Transform] },
);

/** Emits `VolumeEntered`, `VolumeStayed` and `VolumeExited` when a matching `VolumeTarget` overlaps. */
export interface TriggerVolume {
  filterMask: number;
  flags: number;
  cooldown: number;
}

export const TriggerVolume: ComponentOf<TriggerVolume> = defineComponent(
  "icicle.TriggerVolume",
  {
    filterMask: u32.default(0xffffffff),
    flags: u32.default(0),
    cooldown: f32.default(0).unit("s").bounds({ min: 0 }),
  },
  { requires: [Volume] },
);

/** Emits `VolumeHazard` each Step for matching `VolumeTarget` Entities inside the `Volume`. */
export interface KillVolume {
  filterMask: number;
  /** `0` marks an instant lethal hazard (`lethal = 1`); `> 0` emits damage scaled by step delta. */
  damagePerSecond: number;
}

export const KillVolume: ComponentOf<KillVolume> = defineComponent(
  "icicle.KillVolume",
  {
    filterMask: u32.default(0xffffffff),
    damagePerSecond: f32.default(0).bounds({ min: 0 }),
  },
  { requires: [Volume] },
);

/** Payload emitted for `TriggerVolume` overlap transitions. */
export interface VolumeOverlapMessage {
  volume: Entity;
  target: Entity;
  channel: number;
}

/** Emitted on the Step a `VolumeTarget` enters an enabled `TriggerVolume`. */
export const VolumeEntered: MessageOf<VolumeOverlapMessage> = defineMessage(
  "icicle.VolumeEntered",
  { volume: entity, target: entity, channel: u32 },
);

/** Emitted on each subsequent Step a `VolumeTarget` remains inside a `TriggerVolume`. */
export const VolumeStayed: MessageOf<VolumeOverlapMessage> = defineMessage("icicle.VolumeStayed", {
  volume: entity,
  target: entity,
  channel: u32,
});

/** Emitted when a `VolumeTarget` leaves a `TriggerVolume`, or either Entity is disabled/despawned. */
export const VolumeExited: MessageOf<VolumeOverlapMessage> = defineMessage("icicle.VolumeExited", {
  volume: entity,
  target: entity,
  channel: u32,
});

/** Emitted by `KillVolume` for each overlapping `VolumeTarget`. */
export interface VolumeHazard {
  volume: Entity;
  target: Entity;
  damage: number;
  /** `1` for instant lethal hazards (`damagePerSecond <= 0`), `0` for continuous damage. */
  lethal: number;
}

export const VolumeHazard: MessageOf<VolumeHazard> = defineMessage("icicle.VolumeHazard", {
  volume: entity,
  target: entity,
  damage: f32,
  lethal: u32,
});

/** Serializable description of a `Volume` returned by `volume.list`. */
export interface VolumeInfo {
  readonly entity: Entity;
  readonly shape: VolumeShape;
  readonly halfExtents: readonly [number, number, number];
  readonly radius: number;
  readonly halfHeight: number;
  readonly priority: number;
  readonly blendRadius: number;
  readonly weight: number;
  readonly channel: number;
  readonly enabled: boolean;
  readonly unbound: boolean;
  readonly matrix: readonly number[];
  /** Sorted ids of domain Components attached alongside `icicle.Volume`. */
  readonly kinds: readonly string[];
}

/** An active `Volume` evaluated at a query point, ordered by `(priority asc, entity asc)`. */
export interface ActiveVolume {
  readonly entity: Entity;
  readonly volume: Volume;
  readonly matrix: Tuple<number, 12>;
  readonly distance: number;
  readonly weight: number;
}

/** Options filtering `collectActiveVolumes`. */
export interface VolumeQueryOptions {
  readonly channelMask?: Optional<number>;
  readonly includeUnbound?: Optional<boolean>;
  readonly predicate?: Optional<(entity: Entity, volume: Volume) => boolean>;
}

/** Returns whether `VolumeFlag.Enabled` is set. */
export function isVolumeEnabled(volume: Readonly<Pick<Volume, "flags">>): boolean {
  return (volume.flags & VolumeFlag.Enabled) !== 0;
}

/** Returns whether `VolumeFlag.Unbound` is set. */
export function isVolumeUnbound(volume: Readonly<Pick<Volume, "flags">>): boolean {
  return (volume.flags & VolumeFlag.Unbound) !== 0;
}

const IDENTITY_MATRIX: Tuple<number, 12> = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
const EPS = 1e-8;

interface DecomposedAffine {
  readonly tx: number;
  readonly ty: number;
  readonly tz: number;
  readonly sx: number;
  readonly sy: number;
  readonly sz: number;
  // Normalized column axes of the 3x3 linear block.
  readonly xx: number;
  readonly xy: number;
  readonly xz: number;
  readonly yx: number;
  readonly yy: number;
  readonly yz: number;
  readonly zx: number;
  readonly zy: number;
  readonly zz: number;
}

function decomposeMatrix(m: readonly number[]): Optional<DecomposedAffine> {
  const m0 = m[0] ?? 0;
  const m1 = m[1] ?? 0;
  const m2 = m[2] ?? 0;
  const tx = m[3] ?? 0;
  const m4 = m[4] ?? 0;
  const m5 = m[5] ?? 0;
  const m6 = m[6] ?? 0;
  const ty = m[7] ?? 0;
  const m8 = m[8] ?? 0;
  const m9 = m[9] ?? 0;
  const m10 = m[10] ?? 0;
  const tz = m[11] ?? 0;
  const sx = Math.hypot(m0, m4, m8);
  const sy = Math.hypot(m1, m5, m9);
  const sz = Math.hypot(m2, m6, m10);
  if (sx <= EPS || sy <= EPS || sz <= EPS) return undefined;
  return {
    tx,
    ty,
    tz,
    sx,
    sy,
    sz,
    xx: m0 / sx,
    xy: m4 / sx,
    xz: m8 / sx,
    yx: m1 / sy,
    yy: m5 / sy,
    yz: m9 / sy,
    zx: m2 / sz,
    zy: m6 / sz,
    zz: m10 / sz,
  };
}

/**
 * Signed distance in world meters from `point` to a `Volume` positioned by row-major 3x4 `matrix`.
 * Negative inside, `0` on the boundary, positive outside, and `+Infinity` for degenerate scale.
 */
export function signedDistanceToVolume(
  point: readonly [number, number, number],
  matrix: readonly number[],
  volume: Readonly<Pick<Volume, "shape" | "halfExtents" | "radius" | "halfHeight">>,
): number {
  const d = decomposeMatrix(matrix);
  if (!d) return Number.POSITIVE_INFINITY;
  const dx = point[0] - d.tx;
  const dy = point[1] - d.ty;
  const dz = point[2] - d.tz;
  // Unscaled rotated local coordinates in world meters.
  const lx = dx * d.xx + dy * d.xy + dz * d.xz;
  const ly = dx * d.yx + dy * d.yy + dz * d.yz;
  const lz = dx * d.zx + dy * d.zy + dz * d.zz;

  if (volume.shape === "box") {
    const hx = Math.max(0, volume.halfExtents[0]) * d.sx;
    const hy = Math.max(0, volume.halfExtents[1]) * d.sy;
    const hz = Math.max(0, volume.halfExtents[2]) * d.sz;
    const qx = Math.abs(lx) - hx;
    const qy = Math.abs(ly) - hy;
    const qz = Math.abs(lz) - hz;
    const outside = Math.hypot(Math.max(qx, 0), Math.max(qy, 0), Math.max(qz, 0));
    const inside = Math.min(Math.max(qx, qy, qz), 0);
    return outside + inside;
  }

  if (volume.shape === "sphere") {
    const r = Math.max(0, volume.radius);
    if (r <= EPS) return Math.hypot(lx, ly, lz);
    const rx = r * d.sx;
    const ry = r * d.sy;
    const rz = r * d.sz;
    if (Math.abs(rx - ry) <= 1e-6 && Math.abs(rx - rz) <= 1e-6) {
      return Math.hypot(lx, ly, lz) - rx;
    }
    const k0 = Math.hypot(lx / rx, ly / ry, lz / rz);
    if (k0 <= EPS) return -Math.min(rx, ry, rz);
    const k1 = Math.hypot(lx / (rx * rx), ly / (ry * ry), lz / (rz * rz));
    return (k0 * (k0 - 1)) / Math.max(k1, EPS);
  }

  // Y-axis capsule.
  const r = Math.max(0, volume.radius) * Math.max(d.sx, d.sz);
  const hh = Math.max(0, volume.halfHeight) * d.sy;
  const cy = Math.max(-hh, Math.min(hh, ly));
  return Math.hypot(lx, ly - cy, lz) - r;
}

/**
 * Evaluates the smooth blend weight in `[0, 1]` of `volume` at `point`.
 * Returns `0` when disabled or beyond `blendRadius`, `weight` inside or when `unbound`,
 * and cubic smoothstep falloff across `(0, blendRadius)`.
 */
export function evaluateVolumeWeight(
  point: readonly [number, number, number],
  matrix: readonly number[],
  volume: Readonly<Volume>,
): number {
  if (!isVolumeEnabled(volume)) return 0;
  const w = Math.max(0, Math.min(1, volume.weight));
  if (w <= 0) return 0;
  if (isVolumeUnbound(volume)) return w;
  const dist = signedDistanceToVolume(point, matrix, volume);
  if (dist <= 0) return w;
  if (volume.blendRadius <= 0 || dist >= volume.blendRadius) return 0;
  const t = 1 - dist / volume.blendRadius;
  return w * t * t * (3 - 2 * t);
}

/** Tight world-space AABB `[minX, minY, minZ, maxX, maxY, maxZ]` enclosing a bounded `Volume`. */
export function volumeWorldAabb(
  matrix: readonly number[],
  volume: Readonly<Pick<Volume, "shape" | "halfExtents" | "radius" | "halfHeight">>,
): Tuple<number, 6> {
  const tx = matrix[3] ?? 0;
  const ty = matrix[7] ?? 0;
  const tz = matrix[11] ?? 0;
  const hx =
    volume.shape === "box" ? Math.max(0, volume.halfExtents[0]) : Math.max(0, volume.radius);
  const hy =
    volume.shape === "box"
      ? Math.max(0, volume.halfExtents[1])
      : volume.shape === "sphere"
        ? Math.max(0, volume.radius)
        : Math.max(0, volume.halfHeight) + Math.max(0, volume.radius);
  const hz =
    volume.shape === "box" ? Math.max(0, volume.halfExtents[2]) : Math.max(0, volume.radius);
  const ex =
    Math.abs(matrix[0] ?? 0) * hx + Math.abs(matrix[1] ?? 0) * hy + Math.abs(matrix[2] ?? 0) * hz;
  const ey =
    Math.abs(matrix[4] ?? 0) * hx + Math.abs(matrix[5] ?? 0) * hy + Math.abs(matrix[6] ?? 0) * hz;
  const ez =
    Math.abs(matrix[8] ?? 0) * hx + Math.abs(matrix[9] ?? 0) * hy + Math.abs(matrix[10] ?? 0) * hz;
  return [tx - ex, ty - ey, tz - ez, tx + ex, ty + ey, tz + ez];
}

/** Returns every live Entity carrying `component`, sorted in ascending Entity order. */
function sortedEntitiesWith(w: World, component: AnyComponent): Entity[] {
  const out: Entity[] = [];
  for (const arch of w.archetypes) {
    if (!arch.has(component)) continue;
    for (const chunk of arch.chunks) {
      for (let i = 0; i < chunk.length; i++) {
        out.push(chunk.entities[i] as Entity);
      }
    }
  }
  out.sort((a, b) => a - b);
  return out;
}

/** Reads an Entity's world matrix, falling back to its local `Transform` before the first transform pass. */
export function volumeMatrixOf(w: World, e: Entity): Tuple<number, 12> {
  const gt = w.get(e, GlobalTransform);
  if (gt) {
    const m = gt.matrix;
    for (let i = 0; i < 12; i++) {
      if ((m[i] ?? 0) !== 0) return [...m] as Tuple<number, 12>;
    }
  }
  const t = w.get(e, Transform);
  return t ? globalMatrix(t) : ([...IDENTITY_MATRIX] as Tuple<number, 12>);
}

/** Returns a world-space 3x4 matrix from component refs before/after the transform pass. */
function matrixFromComponents(gt: GlobalTransform, tf: Transform): Tuple<number, 12> {
  const m = gt.matrix;
  for (let i = 0; i < 12; i++) {
    if ((m[i] ?? 0) !== 0) return [...m] as Tuple<number, 12>;
  }
  return globalMatrix(tf);
}

/** Collects all enabled `Volume` Entities with `weight > 0` at `point`, sorted by `(priority asc, entity asc)`. */
export function collectActiveVolumes(
  w: World,
  point: readonly [number, number, number],
  options: VolumeQueryOptions = {},
): ActiveVolume[] {
  const includeUnbound = options.includeUnbound ?? true;
  const channelMask = options.channelMask;
  const predicate = options.predicate;
  const out: ActiveVolume[] = [];
  for (const e of sortedEntitiesWith(w, Volume)) {
    const vol = w.get(e, Volume);
    if (!vol || !isVolumeEnabled(vol)) continue;
    const unbound = isVolumeUnbound(vol);
    if (unbound && !includeUnbound) continue;
    if (channelMask !== undefined && (vol.channel & channelMask) === 0) continue;
    if (predicate && !predicate(e, vol)) continue;
    const mat = volumeMatrixOf(w, e);
    const weight = evaluateVolumeWeight(point, mat, vol);
    if (weight <= 0) continue;
    const distance = unbound ? Number.NEGATIVE_INFINITY : signedDistanceToVolume(point, mat, vol);
    out.push({ entity: e, volume: vol, matrix: mat, distance, weight });
  }
  out.sort((a, b) => a.volume.priority - b.volume.priority || a.entity - b.entity);
  return out;
}

interface OverlapStore {
  elapsed: number;
  readonly active: Map<string, VolumeOverlapMessage>;
  readonly firedOnce: Set<Entity>;
  readonly lastEnter: Map<string, number>;
}

function createOverlapStore(): OverlapStore {
  return {
    elapsed: 0,
    active: new Map(),
    firedOnce: new Set(),
    lastEnter: new Map(),
  };
}

const VolumeOverlapState: ObjectResource<OverlapStore> = defineObjectResource<OverlapStore>(
  "icicle.VolumeOverlapState",
  { state: false },
);

const BASE_COMPONENT_IDS = new Set([
  "icicle.Volume",
  "icicle.Transform",
  "icicle.GlobalTransform",
  "icicle.ChildOf",
  "icicle.Children",
  "icicle.Name",
  "icicle.Visibility",
  "icicle.InheritedVisibility",
  "icicle.EditorMetadata",
]);

function domainKindsOf(w: World, e: Entity): string[] {
  const [archetype] = (w as WorldData).locate(e);
  const kinds: string[] = [];
  for (const c of archetype.components) {
    if (!BASE_COMPONENT_IDS.has(c.id)) kinds.push(c.id);
  }
  kinds.sort();
  return kinds;
}

function pairKey(vol: Entity, target: Entity): string {
  return `${vol}:${target}`;
}

/** System set owning `TriggerVolume` and `KillVolume` overlap updates in `PostUpdate`. */
export const VolumeSet: SystemSet = defineSystemSet("icicle.volume", {
  after: ["icicle.transform"],
});

const updateVolumes = defineSystem({
  id: "icicle.volume.update",
  on: PostUpdate,
  in: [VolumeSet],
  edit: "skip",
  params: {
    time: res(Time),
    overlapState: res(VolumeOverlapState),
    targetQuery: query([read(VolumeTarget), read(GlobalTransform), read(Transform)]),
    triggerQuery: query([
      read(TriggerVolume),
      read(Volume),
      read(GlobalTransform),
      read(Transform),
    ]),
    killQuery: query([read(KillVolume), read(Volume), read(GlobalTransform), read(Transform)]),
    entered: writeMessages(VolumeEntered),
    stayed: writeMessages(VolumeStayed),
    exited: writeMessages(VolumeExited),
    hazard: writeMessages(VolumeHazard),
  },
  run({
    time,
    overlapState,
    targetQuery,
    triggerQuery,
    killQuery,
    entered,
    stayed,
    exited,
    hazard,
  }) {
    if (!overlapState) return;
    const state = overlapState;
    const dt = time.dt;
    state.elapsed += dt;

    const targets: Array<{
      readonly entity: Entity;
      readonly mask: number;
      readonly pos: Tuple<number, 3>;
    }> = [];
    targetQuery.forEach((vt, gt, tf, te) => {
      const m = matrixFromComponents(gt, tf);
      targets.push({ entity: te, mask: vt.mask, pos: [m[3], m[7], m[11]] });
    });
    targets.sort((a, b) => a.entity - b.entity);

    const triggerRows: Array<{
      readonly entity: Entity;
      readonly trig: TriggerVolume;
      readonly vol: Volume;
      readonly mat: Tuple<number, 12>;
    }> = [];
    triggerQuery.forEach((trig, vol, gt, tf, ve) => {
      triggerRows.push({
        entity: ve,
        trig: { filterMask: trig.filterMask, flags: trig.flags, cooldown: trig.cooldown },
        vol: {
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
        mat: matrixFromComponents(gt, tf),
      });
    });
    triggerRows.sort((a, b) => a.entity - b.entity);

    const liveTriggers = new Set(triggerRows.map((r) => r.entity));
    for (const fired of state.firedOnce) {
      if (!liveTriggers.has(fired)) state.firedOnce.delete(fired);
    }

    const nextActive = new Map<string, VolumeOverlapMessage>();
    const enters: VolumeOverlapMessage[] = [];
    const stays: VolumeOverlapMessage[] = [];

    for (const { entity: ve, trig, vol, mat } of triggerRows) {
      if (!isVolumeEnabled(vol)) continue;
      const unbound = isVolumeUnbound(vol);
      const once = (trig.flags & TriggerVolumeFlag.Once) !== 0;

      for (const t of targets) {
        if ((t.mask & trig.filterMask) === 0) continue;
        const inside = unbound || signedDistanceToVolume(t.pos, mat, vol) <= 0;
        if (!inside) continue;
        const key = pairKey(ve, t.entity);
        if (state.active.has(key)) {
          const entry: VolumeOverlapMessage = {
            volume: ve,
            target: t.entity,
            channel: vol.channel,
          };
          nextActive.set(key, entry);
          stays.push(entry);
          continue;
        }
        if (once && state.firedOnce.has(ve)) continue;
        const prevEnter = state.lastEnter.get(key);
        if (
          trig.cooldown > 0 &&
          prevEnter !== undefined &&
          state.elapsed - prevEnter < trig.cooldown
        ) {
          continue;
        }
        const entry: VolumeOverlapMessage = { volume: ve, target: t.entity, channel: vol.channel };
        nextActive.set(key, entry);
        state.lastEnter.set(key, state.elapsed);
        if (once) state.firedOnce.add(ve);
        enters.push(entry);
      }
    }

    const exits: VolumeOverlapMessage[] = [];
    for (const [key, prev] of state.active) {
      if (!nextActive.has(key)) exits.push(prev);
    }
    exits.sort((a, b) => a.volume - b.volume || a.target - b.target);

    state.active.clear();
    for (const [k, v] of nextActive) state.active.set(k, v);
    for (const k of state.lastEnter.keys()) {
      const ve = Number(k.slice(0, k.indexOf(":")));
      if (!liveTriggers.has(ve)) state.lastEnter.delete(k);
    }

    for (const m of enters) entered.write(m);
    for (const m of stays) stayed.write(m);
    for (const m of exits) exited.write(m);

    const killRows: Array<{
      readonly entity: Entity;
      readonly kill: KillVolume;
      readonly vol: Volume;
      readonly mat: Tuple<number, 12>;
    }> = [];
    killQuery.forEach((kill, vol, gt, tf, ke) => {
      killRows.push({
        entity: ke,
        kill: { filterMask: kill.filterMask, damagePerSecond: kill.damagePerSecond },
        vol: {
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
        mat: matrixFromComponents(gt, tf),
      });
    });
    killRows.sort((a, b) => a.entity - b.entity);
    for (const { entity: ke, kill, vol, mat } of killRows) {
      if (!isVolumeEnabled(vol)) continue;
      const unbound = isVolumeUnbound(vol);
      const lethal = kill.damagePerSecond <= 0 ? 1 : 0;
      const damage = lethal === 1 ? 0 : kill.damagePerSecond * dt;
      for (const t of targets) {
        if ((t.mask & kill.filterMask) === 0) continue;
        if (unbound || signedDistanceToVolume(t.pos, mat, vol) <= 0) {
          hazard.write({ volume: ke, target: t.entity, damage, lethal });
        }
      }
    }
  },
});

const vec3Schema: Schema<readonly [number, number, number]> = schema.raw(
  { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3 },
  (v, path) => {
    if (!Array.isArray(v) || v.length !== 3) {
      return { path, message: "must be a 3-number array [x, y, z]" };
    }
    for (let i = 0; i < 3; i++) {
      if (typeof v[i] !== "number" || !Number.isFinite(v[i])) {
        return { path: `${path}[${i}]`, message: "must be a finite number" };
      }
    }
    return undefined;
  },
);

const volumeInfoSchema = schema.object({
  entity: schema.integer(),
  shape: schema.enum(...VOLUME_SHAPES),
  halfExtents: vec3Schema,
  radius: schema.number(),
  halfHeight: schema.number(),
  priority: schema.integer(),
  blendRadius: schema.number(),
  weight: schema.number(),
  channel: schema.integer(),
  enabled: schema.boolean(),
  unbound: schema.boolean(),
  matrix: schema.array(schema.number()),
  kinds: schema.array(schema.string()),
});

const volumeListMethod: MethodOf<"volume.list"> = defineMethod({
  id: "volume.list",
  summary:
    "Every Volume Entity in deterministic Entity order, with shape dimensions, priority, blendRadius, world matrix and attached domain Component ids.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({ volumes: schema.array(volumeInfoSchema) }),
  handle: (_params, app) => {
    const entities = sortedEntitiesWith(app.world, Volume);
    const volumes: VolumeInfo[] = [];
    for (const e of entities) {
      const v = app.world.get(e, Volume);
      if (!v) continue;
      volumes.push({
        entity: e,
        shape: v.shape,
        halfExtents: [v.halfExtents[0], v.halfExtents[1], v.halfExtents[2]],
        radius: v.radius,
        halfHeight: v.halfHeight,
        priority: v.priority,
        blendRadius: v.blendRadius,
        weight: v.weight,
        channel: v.channel,
        enabled: isVolumeEnabled(v),
        unbound: isVolumeUnbound(v),
        matrix: [...volumeMatrixOf(app.world, e)],
        kinds: domainKindsOf(app.world, e),
      });
    }
    return { volumes };
  },
});

const volumeQueryPointMethod: MethodOf<"volume.query_point"> = defineMethod({
  id: "volume.query_point",
  summary:
    "All enabled Volumes affecting a world-space point (inside or within blendRadius, plus unbound Volumes by default), sorted by ascending (priority, entity).",
  effect: "read",
  params: schema.object({
    point: vec3Schema,
    channelMask: schema.optional(schema.integer()),
    includeUnbound: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    volumes: schema.array(
      schema.object({
        entity: schema.integer(),
        priority: schema.integer(),
        channel: schema.integer(),
        distance: schema.union(schema.number(), schema.literal(null)),
        weight: schema.number(),
        unbound: schema.boolean(),
        kinds: schema.array(schema.string()),
      }),
    ),
  }),
  handle: ({ point, channelMask, includeUnbound }, app) => {
    const active = collectActiveVolumes(app.world, point, {
      ...(channelMask !== undefined ? { channelMask } : {}),
      ...(includeUnbound !== undefined ? { includeUnbound } : {}),
    });
    return {
      volumes: active.map((a) => ({
        entity: a.entity,
        priority: a.volume.priority,
        channel: a.volume.channel,
        distance: Number.isFinite(a.distance) ? a.distance : null,
        weight: a.weight,
        unbound: isVolumeUnbound(a.volume),
        kinds: domainKindsOf(app.world, a.entity),
      })),
    };
  },
});

const volumeOverlapsMethod: MethodOf<"volume.overlaps"> = defineMethod({
  id: "volume.overlaps",
  summary:
    "Active TriggerVolume / VolumeTarget overlaps tracked on the last Step, sorted by ascending (volume, target).",
  effect: "read",
  params: schema.object({
    volume: schema.optional(entityRef),
    target: schema.optional(entityRef),
  }),
  result: schema.object({
    overlaps: schema.array(
      schema.object({
        volume: schema.integer(),
        target: schema.integer(),
        channel: schema.integer(),
      }),
    ),
  }),
  handle: ({ volume, target }, app) => {
    const filterVol = volume !== undefined ? resolveEntity(app.world, volume, "volume") : undefined;
    const filterTarget =
      target !== undefined ? resolveEntity(app.world, target, "target") : undefined;
    const store = app.registry.entry(ResourceKind, VolumeOverlapState.id)
      ? app.world.resource(VolumeOverlapState)
      : undefined;
    const list: VolumeOverlapMessage[] = [];
    if (store) {
      for (const entry of store.active.values()) {
        if (filterVol !== undefined && entry.volume !== filterVol) continue;
        if (filterTarget !== undefined && entry.target !== filterTarget) continue;
        list.push({ volume: entry.volume, target: entry.target, channel: entry.channel });
      }
    }
    list.sort((a, b) => a.volume - b.volume || a.target - b.target);
    return { overlaps: list };
  },
});

const volumeEvaluateMethod: MethodOf<"volume.evaluate"> = defineMethod({
  id: "volume.evaluate",
  summary:
    "Evaluates signed distance and smooth blend weight of a single Volume Entity at a world-space point.",
  effect: "read",
  params: schema.object({
    entity: entityRef,
    point: vec3Schema,
  }),
  result: schema.object({
    entity: schema.integer(),
    distance: schema.union(schema.number(), schema.literal(null)),
    inside: schema.boolean(),
    weight: schema.number(),
    enabled: schema.boolean(),
    unbound: schema.boolean(),
  }),
  handle: ({ entity: ref, point }, app) => {
    const e = resolveEntity(app.world, ref, "entity");
    const vol = app.world.get(e, Volume);
    if (!vol) throw invalidParams("entity", "Entity does not have an icicle.Volume Component");
    const enabled = isVolumeEnabled(vol);
    const unbound = isVolumeUnbound(vol);
    const mat = volumeMatrixOf(app.world, e);
    const dist = unbound ? Number.NEGATIVE_INFINITY : signedDistanceToVolume(point, mat, vol);
    const inside = enabled && (unbound || dist <= 0);
    return {
      entity: e,
      distance: Number.isFinite(dist) ? dist : null,
      inside,
      weight: evaluateVolumeWeight(point, mat, vol),
      enabled,
      unbound,
    };
  },
});

/** Registers shared `Volume` geometry, `TriggerVolume`, `KillVolume`, overlap Messages and `volume.*` methods. */
export const VolumePlugin: Plugin = definePlugin({
  name: "icicle.volume",
  requires: [TransformPlugin],
  register: [
    Volume,
    VolumeTarget,
    TriggerVolume,
    KillVolume,
    VolumeEntered,
    VolumeStayed,
    VolumeExited,
    VolumeHazard,
    VolumeOverlapState,
    VolumeSet,
    volumeListMethod,
    volumeQueryPointMethod,
    volumeOverlapsMethod,
    volumeEvaluateMethod,
    updateVolumes,
  ],
  start(ctx) {
    ctx.world.insertResource(VolumeOverlapState, createOverlapStore());
  },
});
