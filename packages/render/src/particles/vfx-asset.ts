import type { JsonObject, Optional } from "@icicle-engine/core";

export const VFX_FORMAT_V1 = "icicle.vfx@1" as const;
export const MAX_VFX_EMITTERS = 16;
export const MAX_VFX_CAPACITY = 262_144;
export const MAX_VFX_CURVE_STOPS = 8;

export type VfxSimulationSpace = "world" | "local";
export type VfxSubEmitterTrigger = "onDeath" | "onCollision";
export type VfxShapeKind = "point" | "sphere" | "hemisphere" | "box" | "cone" | "circle" | "ring";
export type VfxLocalForceKind = "none" | "attractor" | "vortex";
export type VfxCollisionMode = "none" | "plane" | "depthBuffer" | "globalSdf";
export type VfxRenderMode =
  | "billboard"
  | "stretchedBillboard"
  | "horizontalBillboard"
  | "ribbon"
  | "mesh";
export type VfxBlendMode = "alpha" | "additive" | "premultiplied";
export type VfxSortMode = "none" | "byDistance" | "byAge";
export type VfxRibbonUvMode = "stretch" | "tile";

export type Vec2 = readonly [number, number];
export type Vec3 = readonly [number, number, number];
export type Vec4 = readonly [number, number, number, number];
export type VfxSizeKey = readonly [number, number];
export type VfxColorKey = readonly [number, number, number, number, number];

export interface VfxBurst {
  readonly time: number;
  readonly count: number;
  readonly cycles: number;
  readonly interval: number;
}

export interface VfxSubEmitter {
  readonly source: number;
  readonly trigger: VfxSubEmitterTrigger;
  readonly count: number;
  readonly inheritVelocity: number;
  readonly inheritColor: boolean;
}

export interface VfxSpawnConfig {
  readonly rate: number;
  readonly bursts: readonly VfxBurst[];
  readonly subEmitter?: Optional<VfxSubEmitter>;
}

export interface VfxShapeConfig {
  readonly kind: VfxShapeKind;
  readonly radius: number;
  readonly angle: number;
  readonly thickness: number;
  readonly halfExtents: Vec3;
  readonly offset: Vec3;
}

export interface VfxInitConfig {
  readonly lifetime: Vec2;
  readonly speed: Vec2;
  readonly velocityBias: Vec3;
  readonly size: Vec2;
  readonly rotation: Vec2;
  readonly angularVelocity: Vec2;
  readonly color: Vec4;
  readonly colorB?: Optional<Vec4>;
  readonly flipbookFrame: Vec2;
}

export interface VfxTurbulenceConfig {
  readonly strength: number;
  readonly frequency: number;
  readonly scrollSpeed: number;
}

export interface VfxLocalForceConfig {
  readonly kind: VfxLocalForceKind;
  readonly center: Vec3;
  readonly axis: Vec3;
  readonly strength: number;
  readonly falloff: number;
}

export interface VfxCollisionConfig {
  readonly mode: VfxCollisionMode;
  readonly planeNormal: Vec3;
  readonly planeDistance: number;
  readonly bounce: number;
  readonly friction: number;
  readonly killOnHit: boolean;
  readonly thickness: number;
}

export interface VfxUpdateConfig {
  readonly gravity: Vec3;
  readonly drag: number;
  readonly alignToVelocity: boolean;
  readonly sizeOverLife: readonly VfxSizeKey[];
  readonly colorOverLife: readonly VfxColorKey[];
  readonly flipbookFps: number;
  readonly flipbookCycles: number;
  readonly turbulence: VfxTurbulenceConfig;
  readonly localForce: VfxLocalForceConfig;
  readonly collision: VfxCollisionConfig;
}

export interface VfxRibbonConfig {
  readonly width: number;
  readonly uvMode: VfxRibbonUvMode;
  readonly uvTileLength: number;
  readonly minVertexDistance: number;
}

export interface VfxRenderConfig {
  readonly mode: VfxRenderMode;
  readonly blend: VfxBlendMode;
  readonly texture?: Optional<string>;
  readonly flipbook: Vec2;
  readonly mesh?: Optional<string>;
  readonly softParticleFade: number;
  readonly lit: boolean;
  readonly sortMode: VfxSortMode;
  readonly velocityStretch: number;
  readonly minStretchLength: number;
  readonly ribbon?: Optional<VfxRibbonConfig>;
  readonly castShadow: boolean;
}

export interface VfxEmitter {
  readonly name: string;
  readonly capacity: number;
  readonly simulationSpace: VfxSimulationSpace;
  readonly duration: number;
  readonly looping: boolean;
  readonly startDelay: number;
  readonly prewarm: boolean;
  readonly spawn: VfxSpawnConfig;
  readonly shape: VfxShapeConfig;
  readonly init: VfxInitConfig;
  readonly update: VfxUpdateConfig;
  readonly render: VfxRenderConfig;
  /** Topological depth in the sub-emitter DAG (0 for root emitters). */
  readonly topoDepth: number;
}

export interface VfxEffect {
  readonly format: typeof VFX_FORMAT_V1;
  readonly boundsHalfExtent: Vec3;
  readonly emitters: readonly VfxEmitter[];
  /** Emitter indices ordered so every sub-emitter source precedes its children. */
  readonly topoOrder: readonly number[];
}

export interface VfxIssue {
  readonly path: string;
  readonly message: string;
}

export class VfxError extends Error {
  readonly issues: readonly VfxIssue[];
  constructor(issues: readonly VfxIssue[]) {
    super(issues.map((i) => (i.path ? `${i.path}: ${i.message}` : i.message)).join("\n"));
    this.name = "VfxError";
    this.issues = issues;
  }
}

export interface BakedSizeCurve {
  readonly count: number;
  readonly stops: readonly VfxSizeKey[];
}

export interface BakedColorCurve {
  readonly count: number;
  readonly stops: readonly VfxColorKey[];
}

/** Pads a 0..8 stop size curve into a fixed 8-stop array for GPU upload. */
export function bakeSizeCurve(keys: readonly VfxSizeKey[]): BakedSizeCurve {
  if (keys.length === 0) {
    const def: VfxSizeKey = [0, 1];
    return { count: 1, stops: Array.from({ length: MAX_VFX_CURVE_STOPS }, () => def) };
  }
  const count = Math.min(keys.length, MAX_VFX_CURVE_STOPS);
  const last = keys[count - 1] as VfxSizeKey;
  const stops: VfxSizeKey[] = [];
  for (let i = 0; i < MAX_VFX_CURVE_STOPS; i++) {
    stops.push(i < count ? (keys[i] as VfxSizeKey) : last);
  }
  return { count, stops };
}

/** Pads a 0..8 stop color curve into a fixed 8-stop array for GPU upload. */
export function bakeColorCurve(keys: readonly VfxColorKey[]): BakedColorCurve {
  if (keys.length === 0) {
    const def: VfxColorKey = [0, 1, 1, 1, 1];
    return { count: 1, stops: Array.from({ length: MAX_VFX_CURVE_STOPS }, () => def) };
  }
  const count = Math.min(keys.length, MAX_VFX_CURVE_STOPS);
  const last = keys[count - 1] as VfxColorKey;
  const stops: VfxColorKey[] = [];
  for (let i = 0; i < MAX_VFX_CURVE_STOPS; i++) {
    stops.push(i < count ? (keys[i] as VfxColorKey) : last);
  }
  return { count, stops };
}

const SIMULATION_SPACES: readonly VfxSimulationSpace[] = ["world", "local"];
const SUB_TRIGGERS: readonly VfxSubEmitterTrigger[] = ["onDeath", "onCollision"];
const SHAPE_KINDS: readonly VfxShapeKind[] = [
  "point",
  "sphere",
  "hemisphere",
  "box",
  "cone",
  "circle",
  "ring",
];
const LOCAL_FORCE_KINDS: readonly VfxLocalForceKind[] = ["none", "attractor", "vortex"];
const COLLISION_MODES: readonly VfxCollisionMode[] = ["none", "plane", "depthBuffer", "globalSdf"];
const RENDER_MODES: readonly VfxRenderMode[] = [
  "billboard",
  "stretchedBillboard",
  "horizontalBillboard",
  "ribbon",
  "mesh",
];
const BLEND_MODES: readonly VfxBlendMode[] = ["alpha", "additive", "premultiplied"];
const SORT_MODES: readonly VfxSortMode[] = ["none", "byDistance", "byAge"];
const RIBBON_UV_MODES: readonly VfxRibbonUvMode[] = ["stretch", "tile"];

const isRecord = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);

function num(
  issues: VfxIssue[],
  v: unknown,
  path: string,
  fallback: number,
  min?: number,
  max?: number,
): number {
  if (v === undefined) return fallback;
  if (typeof v !== "number" || !Number.isFinite(v)) {
    issues.push({ path, message: "must be a finite number" });
    return fallback;
  }
  if (min !== undefined && v < min) {
    issues.push({ path, message: `must be at least ${min}, got ${v}` });
  }
  if (max !== undefined && v > max) {
    issues.push({ path, message: `must be at most ${max}, got ${v}` });
  }
  return v;
}

function int(
  issues: VfxIssue[],
  v: unknown,
  path: string,
  fallback: number,
  min?: number,
  max?: number,
): number {
  if (v === undefined) return fallback;
  if (typeof v !== "number" || !Number.isInteger(v)) {
    issues.push({ path, message: "must be an integer" });
    return fallback;
  }
  if (min !== undefined && v < min) {
    issues.push({ path, message: `must be at least ${min}, got ${v}` });
  }
  if (max !== undefined && v > max) {
    issues.push({ path, message: `must be at most ${max}, got ${v}` });
  }
  return v;
}

function bool(issues: VfxIssue[], v: unknown, path: string, fallback: boolean): boolean {
  if (v === undefined) return fallback;
  if (typeof v !== "boolean") {
    issues.push({ path, message: "must be a boolean" });
    return fallback;
  }
  return v;
}

function oneOf<T extends string>(
  issues: VfxIssue[],
  v: unknown,
  path: string,
  allowed: readonly T[],
  fallback: T,
): T {
  if (v === undefined) return fallback;
  if (typeof v !== "string" || !allowed.includes(v as T)) {
    issues.push({ path, message: `must be one of ${allowed.join(", ")}` });
    return fallback;
  }
  return v as T;
}

function vecN(
  issues: VfxIssue[],
  v: unknown,
  path: string,
  len: number,
  fallback: readonly number[],
  min?: number,
): number[] {
  if (v === undefined) return [...fallback];
  if (!Array.isArray(v) || v.length !== len) {
    issues.push({ path, message: `must be an array of ${len} numbers` });
    return [...fallback];
  }
  const out: number[] = [];
  for (let i = 0; i < len; i++) {
    out.push(num(issues, v[i], `${path}[${i}]`, fallback[i] as number, min));
  }
  return out;
}

function range2(issues: VfxIssue[], v: unknown, path: string, fallback: Vec2, min?: number): Vec2 {
  const arr = vecN(issues, v, path, 2, fallback, min);
  if ((arr[0] as number) > (arr[1] as number)) {
    issues.push({ path, message: `min (${arr[0]}) must be <= max (${arr[1]})` });
  }
  return [arr[0] as number, arr[1] as number];
}

function parseCurve<K extends readonly number[]>(
  issues: VfxIssue[],
  raw: unknown,
  path: string,
  tupleLen: number,
): K[] {
  if (raw === undefined) return [];
  if (!Array.isArray(raw)) {
    issues.push({ path, message: "must be an array of keyframe tuples" });
    return [];
  }
  if (raw.length > MAX_VFX_CURVE_STOPS) {
    issues.push({
      path,
      message: `at most ${MAX_VFX_CURVE_STOPS} stops allowed, got ${raw.length}`,
    });
    return [];
  }
  const out: K[] = [];
  let prevT = -1;
  for (let i = 0; i < raw.length; i++) {
    const entry = raw[i];
    const p = `${path}[${i}]`;
    if (!Array.isArray(entry) || entry.length !== tupleLen) {
      issues.push({ path: p, message: `must be a tuple of ${tupleLen} numbers` });
      continue;
    }
    const vals: number[] = [];
    for (let j = 0; j < tupleLen; j++) {
      vals.push(num(issues, entry[j], `${p}[${j}]`, 0));
    }
    const t = vals[0] as number;
    if (t < 0 || t > 1) {
      issues.push({ path: `${p}[0]`, message: `time must be in [0, 1], got ${t}` });
    }
    if (t < prevT) {
      issues.push({
        path: `${p}[0]`,
        message: `stops must be sorted by ascending time (${t} < ${prevT})`,
      });
    }
    prevT = t;
    out.push(vals as unknown as K);
  }
  return out;
}

function readLit(issues: VfxIssue[], v: unknown, path: string): boolean {
  if (v === undefined) return false;
  if (typeof v === "boolean") return v;
  if (v === "lit") return true;
  if (v === "unlit") return false;
  issues.push({ path, message: 'must be a boolean or "lit" | "unlit"' });
  return false;
}

/** Validates and normalizes a raw parsed TOML/JSON document into a `VfxEffect`. */
export function readVfxEffect(raw: unknown): VfxEffect {
  const issues: VfxIssue[] = [];
  if (!isRecord(raw)) {
    throw new VfxError([{ path: "", message: "VFX document must be a table or object" }]);
  }
  if (raw.format !== VFX_FORMAT_V1) {
    issues.push({
      path: "format",
      message: `must be "${VFX_FORMAT_V1}", got ${JSON.stringify(raw.format)}`,
    });
  }
  const bounds = vecN(
    issues,
    raw.boundsHalfExtent,
    "boundsHalfExtent",
    3,
    [2, 2, 2],
    0,
  ) as unknown as Vec3;

  if (!Array.isArray(raw.emitters) || raw.emitters.length === 0) {
    issues.push({ path: "emitters", message: "must be a non-empty array of emitters" });
    throw new VfxError(issues);
  }
  if (raw.emitters.length > MAX_VFX_EMITTERS) {
    issues.push({
      path: "emitters",
      message: `at most ${MAX_VFX_EMITTERS} emitters allowed, got ${raw.emitters.length}`,
    });
  }

  const parsedEmitters: Omit<VfxEmitter, "topoDepth">[] = [];
  for (let i = 0; i < raw.emitters.length; i++) {
    const e = raw.emitters[i];
    const p = `emitters[${i}]`;
    if (!isRecord(e)) {
      issues.push({ path: p, message: "emitter must be an object" });
      continue;
    }
    const name = typeof e.name === "string" && e.name.length > 0 ? e.name : `emitter_${i}`;
    const capacity = int(issues, e.capacity, `${p}.capacity`, 256, 1, MAX_VFX_CAPACITY);
    const simulationSpace = oneOf(
      issues,
      e.simulationSpace,
      `${p}.simulationSpace`,
      SIMULATION_SPACES,
      "world",
    );
    const duration = num(issues, e.duration, `${p}.duration`, 2.0, 1e-4);
    const looping = bool(issues, e.looping, `${p}.looping`, true);
    const startDelay = num(issues, e.startDelay, `${p}.startDelay`, 0.0, 0);
    const prewarm = bool(issues, e.prewarm, `${p}.prewarm`, false);

    // spawn
    const sp = isRecord(e.spawn) ? e.spawn : {};
    if (e.spawn !== undefined && !isRecord(e.spawn)) {
      issues.push({ path: `${p}.spawn`, message: "must be an object" });
    }
    const rate = num(issues, sp.rate, `${p}.spawn.rate`, 10.0, 0);
    const bursts: VfxBurst[] = [];
    if (sp.bursts !== undefined) {
      if (!Array.isArray(sp.bursts)) {
        issues.push({ path: `${p}.spawn.bursts`, message: "must be an array" });
      } else {
        for (let b = 0; b < sp.bursts.length; b++) {
          const br = sp.bursts[b];
          const bp = `${p}.spawn.bursts[${b}]`;
          if (!isRecord(br)) {
            issues.push({ path: bp, message: "must be an object" });
            continue;
          }
          bursts.push({
            time: num(issues, br.time, `${bp}.time`, 0.0, 0),
            count: int(issues, br.count, `${bp}.count`, 1, 0, MAX_VFX_CAPACITY),
            cycles: int(issues, br.cycles, `${bp}.cycles`, 1, 0),
            interval: num(issues, br.interval, `${bp}.interval`, 0.0, 0),
          });
        }
      }
    }
    let subEmitter: Optional<VfxSubEmitter>;
    if (sp.subEmitter !== undefined) {
      const sub = sp.subEmitter;
      const subPath = `${p}.spawn.subEmitter`;
      if (!isRecord(sub)) {
        issues.push({ path: subPath, message: "must be an object" });
      } else {
        const source = int(issues, sub.source, `${subPath}.source`, -1, 0, raw.emitters.length - 1);
        if (source === i) {
          issues.push({
            path: `${subPath}.source`,
            message: "sub-emitter cannot reference itself (cycle)",
          });
        }
        subEmitter = {
          source,
          trigger: oneOf(issues, sub.trigger, `${subPath}.trigger`, SUB_TRIGGERS, "onDeath"),
          count: int(issues, sub.count, `${subPath}.count`, 1, 1, 1024),
          inheritVelocity: num(
            issues,
            sub.inheritVelocity,
            `${subPath}.inheritVelocity`,
            0.0,
            0,
            10,
          ),
          inheritColor: bool(issues, sub.inheritColor, `${subPath}.inheritColor`, false),
        };
      }
    }

    // shape
    const sh = isRecord(e.shape) ? e.shape : {};
    if (e.shape !== undefined && !isRecord(e.shape)) {
      issues.push({ path: `${p}.shape`, message: "must be an object" });
    }
    const shape: VfxShapeConfig = {
      kind: oneOf(issues, sh.kind, `${p}.shape.kind`, SHAPE_KINDS, "point"),
      radius: num(issues, sh.radius, `${p}.shape.radius`, 0.5, 0),
      angle: num(issues, sh.angle, `${p}.shape.angle`, 0.5, 0, Math.PI),
      thickness: num(issues, sh.thickness, `${p}.shape.thickness`, 1.0, 0, 1),
      halfExtents: vecN(
        issues,
        sh.halfExtents,
        `${p}.shape.halfExtents`,
        3,
        [0.5, 0.5, 0.5],
        0,
      ) as unknown as Vec3,
      offset: vecN(issues, sh.offset, `${p}.shape.offset`, 3, [0, 0, 0]) as unknown as Vec3,
    };

    // init
    const ini = isRecord(e.init) ? e.init : {};
    if (e.init !== undefined && !isRecord(e.init)) {
      issues.push({ path: `${p}.init`, message: "must be an object" });
    }
    const color = vecN(issues, ini.color, `${p}.init.color`, 4, [1, 1, 1, 1]) as unknown as Vec4;
    const colorB =
      ini.colorB !== undefined
        ? (vecN(issues, ini.colorB, `${p}.init.colorB`, 4, color) as unknown as Vec4)
        : undefined;
    const init: VfxInitConfig = {
      lifetime: range2(issues, ini.lifetime, `${p}.init.lifetime`, [0.5, 1.0], 1e-4),
      speed: range2(issues, ini.speed, `${p}.init.speed`, [1.0, 2.0]),
      velocityBias: vecN(
        issues,
        ini.velocityBias,
        `${p}.init.velocityBias`,
        3,
        [0, 0, 0],
      ) as unknown as Vec3,
      size: range2(issues, ini.size, `${p}.init.size`, [0.1, 0.2], 0),
      rotation: range2(issues, ini.rotation, `${p}.init.rotation`, [0, 0]),
      angularVelocity: range2(issues, ini.angularVelocity, `${p}.init.angularVelocity`, [0, 0]),
      color,
      ...(colorB !== undefined ? { colorB } : {}),
      flipbookFrame: range2(issues, ini.flipbookFrame, `${p}.init.flipbookFrame`, [0, 0], 0),
    };

    // update
    const up = isRecord(e.update) ? e.update : {};
    if (e.update !== undefined && !isRecord(e.update)) {
      issues.push({ path: `${p}.update`, message: "must be an object" });
    }
    const turb = isRecord(up.turbulence) ? up.turbulence : {};
    const lf = isRecord(up.localForce) ? up.localForce : {};
    const col = isRecord(up.collision) ? up.collision : {};
    const update: VfxUpdateConfig = {
      gravity: vecN(issues, up.gravity, `${p}.update.gravity`, 3, [0, 0, 0]) as unknown as Vec3,
      drag: num(issues, up.drag, `${p}.update.drag`, 0.0, 0),
      alignToVelocity: bool(issues, up.alignToVelocity, `${p}.update.alignToVelocity`, false),
      sizeOverLife: parseCurve<VfxSizeKey>(issues, up.sizeOverLife, `${p}.update.sizeOverLife`, 2),
      colorOverLife: parseCurve<VfxColorKey>(
        issues,
        up.colorOverLife,
        `${p}.update.colorOverLife`,
        5,
      ),
      flipbookFps: num(issues, up.flipbookFps, `${p}.update.flipbookFps`, 0.0, 0),
      flipbookCycles: num(issues, up.flipbookCycles, `${p}.update.flipbookCycles`, 0.0, 0),
      turbulence: {
        strength: num(issues, turb.strength, `${p}.update.turbulence.strength`, 0.0, 0),
        frequency: num(issues, turb.frequency, `${p}.update.turbulence.frequency`, 1.0, 1e-4),
        scrollSpeed: num(issues, turb.scrollSpeed, `${p}.update.turbulence.scrollSpeed`, 0.5),
      },
      localForce: {
        kind: oneOf(issues, lf.kind, `${p}.update.localForce.kind`, LOCAL_FORCE_KINDS, "none"),
        center: vecN(
          issues,
          lf.center,
          `${p}.update.localForce.center`,
          3,
          [0, 0, 0],
        ) as unknown as Vec3,
        axis: vecN(issues, lf.axis, `${p}.update.localForce.axis`, 3, [0, 1, 0]) as unknown as Vec3,
        strength: num(issues, lf.strength, `${p}.update.localForce.strength`, 0.0),
        falloff: num(issues, lf.falloff, `${p}.update.localForce.falloff`, 1.0, 0, 4),
      },
      collision: {
        mode: oneOf(issues, col.mode, `${p}.update.collision.mode`, COLLISION_MODES, "none"),
        planeNormal: vecN(
          issues,
          col.planeNormal,
          `${p}.update.collision.planeNormal`,
          3,
          [0, 1, 0],
        ) as unknown as Vec3,
        planeDistance: num(issues, col.planeDistance, `${p}.update.collision.planeDistance`, 0.0),
        bounce: num(issues, col.bounce, `${p}.update.collision.bounce`, 0.5, 0, 1),
        friction: num(issues, col.friction, `${p}.update.collision.friction`, 0.2, 0, 1),
        killOnHit: bool(issues, col.killOnHit, `${p}.update.collision.killOnHit`, false),
        thickness: num(issues, col.thickness, `${p}.update.collision.thickness`, 0.05, 0),
      },
    };

    // render
    const rn = isRecord(e.render) ? e.render : {};
    if (e.render !== undefined && !isRecord(e.render)) {
      issues.push({ path: `${p}.render`, message: "must be an object" });
    }
    const mode = oneOf(issues, rn.mode, `${p}.render.mode`, RENDER_MODES, "billboard");
    const blend = oneOf(issues, rn.blend, `${p}.render.blend`, BLEND_MODES, "premultiplied");
    let texture: Optional<string>;
    if (rn.texture !== undefined && rn.texture !== "") {
      if (typeof rn.texture !== "string") {
        issues.push({
          path: `${p}.render.texture`,
          message: "must be a texture Asset reference string",
        });
      } else {
        texture = rn.texture;
      }
    }
    const flipbook = vecN(
      issues,
      rn.flipbook,
      `${p}.render.flipbook`,
      2,
      [1, 1],
      1,
    ) as unknown as Vec2;
    let mesh: Optional<string>;
    if (rn.mesh !== undefined && rn.mesh !== "") {
      if (typeof rn.mesh !== "string") {
        issues.push({ path: `${p}.render.mesh`, message: "must be a mesh Asset reference string" });
      } else {
        mesh = rn.mesh;
      }
    }
    if (mode === "mesh" && !mesh) {
      issues.push({
        path: `${p}.render.mesh`,
        message: 'mesh reference is required when mode is "mesh"',
      });
    }
    let ribbon: Optional<VfxRibbonConfig>;
    if (rn.ribbon !== undefined) {
      if (!isRecord(rn.ribbon)) {
        issues.push({ path: `${p}.render.ribbon`, message: "must be an object" });
      } else {
        ribbon = {
          width: num(issues, rn.ribbon.width, `${p}.render.ribbon.width`, 0.15, 1e-4),
          uvMode: oneOf(
            issues,
            rn.ribbon.uvMode,
            `${p}.render.ribbon.uvMode`,
            RIBBON_UV_MODES,
            "stretch",
          ),
          uvTileLength: num(
            issues,
            rn.ribbon.uvTileLength,
            `${p}.render.ribbon.uvTileLength`,
            1.0,
            1e-4,
          ),
          minVertexDistance: num(
            issues,
            rn.ribbon.minVertexDistance,
            `${p}.render.ribbon.minVertexDistance`,
            0.05,
            0,
          ),
        };
      }
    }
    const render: VfxRenderConfig = {
      mode,
      blend,
      ...(texture !== undefined ? { texture } : {}),
      flipbook: [Math.round(flipbook[0]), Math.round(flipbook[1])],
      ...(mesh !== undefined ? { mesh } : {}),
      softParticleFade: num(issues, rn.softParticleFade, `${p}.render.softParticleFade`, 0.0, 0),
      lit: readLit(issues, rn.lit, `${p}.render.lit`),
      sortMode: oneOf(issues, rn.sortMode, `${p}.render.sortMode`, SORT_MODES, "none"),
      velocityStretch: num(issues, rn.velocityStretch, `${p}.render.velocityStretch`, 0.1, 0),
      minStretchLength: num(issues, rn.minStretchLength, `${p}.render.minStretchLength`, 0.02, 0),
      ...(ribbon !== undefined ? { ribbon } : {}),
      castShadow: bool(issues, rn.castShadow, `${p}.render.castShadow`, false),
    };

    parsedEmitters.push({
      name,
      capacity,
      simulationSpace,
      duration,
      looping,
      startDelay,
      prewarm,
      spawn: { rate, bursts, ...(subEmitter ? { subEmitter } : {}) },
      shape,
      init,
      update,
      render,
    });
  }

  // Validate sub-emitter DAG acyclicity and compute topological order & depth.
  const n = parsedEmitters.length;
  const inDegree = new Int32Array(n);
  const children: number[][] = Array.from({ length: n }, () => []);
  for (let i = 0; i < n; i++) {
    const sub = parsedEmitters[i]?.spawn.subEmitter;
    if (!sub) continue;
    if (sub.source >= 0 && sub.source < n && sub.source !== i) {
      inDegree[i] = (inDegree[i] as number) + 1;
      children[sub.source]?.push(i);
    }
  }
  const queue: number[] = [];
  const depth = new Int32Array(n);
  for (let i = 0; i < n; i++) {
    if (inDegree[i] === 0) queue.push(i);
  }
  const topoOrder: number[] = [];
  for (let head = 0; head < queue.length; head++) {
    const u = queue[head] as number;
    topoOrder.push(u);
    for (const v of children[u] ?? []) {
      depth[v] = Math.max(depth[v] as number, (depth[u] as number) + 1);
      inDegree[v] = (inDegree[v] as number) - 1;
      if (inDegree[v] === 0) queue.push(v);
    }
  }
  if (topoOrder.length < n) {
    issues.push({
      path: "emitters",
      message: "sub-emitter graph contains a cycle; sub-emitters must form a DAG",
    });
  }

  if (issues.length > 0) throw new VfxError(issues);

  const emitters: VfxEmitter[] = parsedEmitters.map((em, i) => ({
    ...em,
    topoDepth: depth[i] as number,
  }));
  return { format: VFX_FORMAT_V1, boundsHalfExtent: bounds, emitters, topoOrder };
}

/** Converts a normalized `VfxEffect` into its canonical JSON representation for TOML/inline output. */
export function writeVfxEffect(effect: VfxEffect): JsonObject {
  return {
    format: effect.format,
    boundsHalfExtent: [...effect.boundsHalfExtent],
    emitters: effect.emitters.map(
      (e): JsonObject => ({
        name: e.name,
        capacity: e.capacity,
        simulationSpace: e.simulationSpace,
        duration: e.duration,
        looping: e.looping,
        startDelay: e.startDelay,
        prewarm: e.prewarm,
        spawn: {
          rate: e.spawn.rate,
          ...(e.spawn.subEmitter ? { subEmitter: { ...e.spawn.subEmitter } } : {}),
          ...(e.spawn.bursts.length > 0 ? { bursts: e.spawn.bursts.map((b) => ({ ...b })) } : {}),
        },
        shape: {
          kind: e.shape.kind,
          radius: e.shape.radius,
          angle: e.shape.angle,
          thickness: e.shape.thickness,
          halfExtents: [...e.shape.halfExtents],
          offset: [...e.shape.offset],
        },
        init: {
          lifetime: [...e.init.lifetime],
          speed: [...e.init.speed],
          velocityBias: [...e.init.velocityBias],
          size: [...e.init.size],
          rotation: [...e.init.rotation],
          angularVelocity: [...e.init.angularVelocity],
          color: [...e.init.color],
          ...(e.init.colorB ? { colorB: [...e.init.colorB] } : {}),
          flipbookFrame: [...e.init.flipbookFrame],
        },
        update: {
          gravity: [...e.update.gravity],
          drag: e.update.drag,
          alignToVelocity: e.update.alignToVelocity,
          sizeOverLife: e.update.sizeOverLife.map((k) => [...k]),
          colorOverLife: e.update.colorOverLife.map((k) => [...k]),
          flipbookFps: e.update.flipbookFps,
          flipbookCycles: e.update.flipbookCycles,
          turbulence: { ...e.update.turbulence },
          localForce: {
            kind: e.update.localForce.kind,
            center: [...e.update.localForce.center],
            axis: [...e.update.localForce.axis],
            strength: e.update.localForce.strength,
            falloff: e.update.localForce.falloff,
          },
          collision: {
            mode: e.update.collision.mode,
            planeNormal: [...e.update.collision.planeNormal],
            planeDistance: e.update.collision.planeDistance,
            bounce: e.update.collision.bounce,
            friction: e.update.collision.friction,
            killOnHit: e.update.collision.killOnHit,
            thickness: e.update.collision.thickness,
          },
        },
        render: {
          mode: e.render.mode,
          blend: e.render.blend,
          ...(e.render.texture !== undefined ? { texture: e.render.texture } : {}),
          flipbook: [...e.render.flipbook],
          ...(e.render.mesh !== undefined ? { mesh: e.render.mesh } : {}),
          softParticleFade: e.render.softParticleFade,
          lit: e.render.lit,
          sortMode: e.render.sortMode,
          velocityStretch: e.render.velocityStretch,
          minStretchLength: e.render.minStretchLength,
          ...(e.render.ribbon ? { ribbon: { ...e.render.ribbon } } : {}),
          castShadow: e.render.castShadow,
        },
      }),
    ),
  };
}

const numArray = (len: number): JsonObject => ({
  type: "array",
  items: { type: "number" },
  minItems: len,
  maxItems: len,
});

const intArray = (len: number): JsonObject => ({
  type: "array",
  items: { type: "integer" },
  minItems: len,
  maxItems: len,
});

/** Canonical JSON Schema for `.ivfx` TOML serialization and validation. */
export const vfxJsonSchema: JsonObject = {
  type: "object",
  required: ["format", "emitters"],
  properties: {
    format: { type: "string", const: VFX_FORMAT_V1 },
    boundsHalfExtent: numArray(3),
    emitters: {
      type: "array",
      minItems: 1,
      maxItems: MAX_VFX_EMITTERS,
      items: {
        type: "object",
        properties: {
          name: { type: "string" },
          capacity: { type: "integer", minimum: 1, maximum: MAX_VFX_CAPACITY },
          simulationSpace: { type: "string", enum: [...SIMULATION_SPACES] },
          duration: { type: "number", exclusiveMinimum: 0 },
          looping: { type: "boolean" },
          startDelay: { type: "number", minimum: 0 },
          prewarm: { type: "boolean" },
          spawn: {
            type: "object",
            properties: {
              rate: { type: "number", minimum: 0 },
              subEmitter: {
                type: "object",
                properties: {
                  source: { type: "integer", minimum: 0 },
                  trigger: { type: "string", enum: [...SUB_TRIGGERS] },
                  count: { type: "integer", minimum: 1 },
                  inheritVelocity: { type: "number", minimum: 0 },
                  inheritColor: { type: "boolean" },
                },
              },
              bursts: {
                type: "array",
                items: {
                  type: "object",
                  properties: {
                    time: { type: "number", minimum: 0 },
                    count: { type: "integer", minimum: 0 },
                    cycles: { type: "integer", minimum: 0 },
                    interval: { type: "number", minimum: 0 },
                  },
                },
              },
            },
          },
          shape: {
            type: "object",
            properties: {
              kind: { type: "string", enum: [...SHAPE_KINDS] },
              radius: { type: "number", minimum: 0 },
              angle: { type: "number", minimum: 0 },
              thickness: { type: "number", minimum: 0, maximum: 1 },
              halfExtents: numArray(3),
              offset: numArray(3),
            },
          },
          init: {
            type: "object",
            properties: {
              lifetime: numArray(2),
              speed: numArray(2),
              velocityBias: numArray(3),
              size: numArray(2),
              rotation: numArray(2),
              angularVelocity: numArray(2),
              color: numArray(4),
              colorB: numArray(4),
              flipbookFrame: intArray(2),
            },
          },
          update: {
            type: "object",
            properties: {
              gravity: numArray(3),
              drag: { type: "number", minimum: 0 },
              alignToVelocity: { type: "boolean" },
              sizeOverLife: { type: "array", items: numArray(2) },
              colorOverLife: { type: "array", items: numArray(5) },
              flipbookFps: { type: "number", minimum: 0 },
              flipbookCycles: { type: "number", minimum: 0 },
              turbulence: {
                type: "object",
                properties: {
                  strength: { type: "number", minimum: 0 },
                  frequency: { type: "number", exclusiveMinimum: 0 },
                  scrollSpeed: { type: "number" },
                },
              },
              localForce: {
                type: "object",
                properties: {
                  kind: { type: "string", enum: [...LOCAL_FORCE_KINDS] },
                  center: numArray(3),
                  axis: numArray(3),
                  strength: { type: "number" },
                  falloff: { type: "number", minimum: 0 },
                },
              },
              collision: {
                type: "object",
                properties: {
                  mode: { type: "string", enum: [...COLLISION_MODES] },
                  planeNormal: numArray(3),
                  planeDistance: { type: "number" },
                  bounce: { type: "number", minimum: 0, maximum: 1 },
                  friction: { type: "number", minimum: 0, maximum: 1 },
                  killOnHit: { type: "boolean" },
                  thickness: { type: "number", minimum: 0 },
                },
              },
            },
          },
          render: {
            type: "object",
            properties: {
              mode: { type: "string", enum: [...RENDER_MODES] },
              blend: { type: "string", enum: [...BLEND_MODES] },
              texture: { type: "string" },
              flipbook: intArray(2),
              mesh: { type: "string" },
              softParticleFade: { type: "number", minimum: 0 },
              lit: { type: "boolean" },
              sortMode: { type: "string", enum: [...SORT_MODES] },
              velocityStretch: { type: "number", minimum: 0 },
              minStretchLength: { type: "number", minimum: 0 },
              ribbon: {
                type: "object",
                properties: {
                  width: { type: "number", exclusiveMinimum: 0 },
                  uvMode: { type: "string", enum: [...RIBBON_UV_MODES] },
                  uvTileLength: { type: "number", exclusiveMinimum: 0 },
                  minVertexDistance: { type: "number", minimum: 0 },
                },
              },
              castShadow: { type: "boolean" },
            },
          },
        },
      },
    },
  },
};

export type ParticleLoopMode = "asset" | "on" | "off";

const TIME_EPS = 1e-9;

function burstCountInCycle(burst: VfxBurst, limit: number, inclusiveEnd: boolean): number {
  if (burst.count <= 0) return 0;
  if (inclusiveEnd ? limit + TIME_EPS < burst.time : limit - TIME_EPS <= burst.time) return 0;
  if (burst.interval <= 0) return burst.count;
  const span = limit - burst.time;
  const triggers = inclusiveEnd
    ? Math.floor((span + TIME_EPS) / burst.interval) + 1
    : Math.floor((span - TIME_EPS) / burst.interval) + 1;
  const capped = burst.cycles > 0 ? Math.min(burst.cycles, triggers) : triggers;
  return Math.max(0, capped) * burst.count;
}

/**
 * Closed-form cumulative deterministic spawn count in `[0, t]` (for `t > 0`; `0` at `t <= 0`).
 * Evaluating any interval `[t0, t1]` as `F(t1) - F(t0)` guarantees multi-step totals match a
 * single large step identically with zero accumulated drift.
 */
export function cumulativeEmitterSpawns(
  emitter: VfxEmitter,
  time: number,
  loopOverride: ParticleLoopMode,
  emissionScale: number,
): number {
  if (time <= 0) return 0;
  const rawU = time - emitter.startDelay;
  if (rawU + TIME_EPS < 0) return 0;
  const u = Math.max(0, rawU);
  const looping = loopOverride === "asset" ? emitter.looping : loopOverride === "on";
  const duration = emitter.duration;
  const activeTime = looping ? u : Math.min(u, duration);

  const effectiveRate = Math.max(0, emitter.spawn.rate * Math.max(0, emissionScale));
  let total = effectiveRate > 0 ? Math.floor(activeTime * effectiveRate + TIME_EPS) : 0;

  for (const burst of emitter.spawn.bursts) {
    if (burst.count <= 0) continue;
    if (!looping) {
      total += burstCountInCycle(burst, activeTime, true);
    } else {
      const perFullCycle = burstCountInCycle(burst, duration, false);
      const completedCycles = Math.floor((u + TIME_EPS) / duration);
      const rem = Math.max(0, u - completedCycles * duration);
      total += completedCycles * perFullCycle + burstCountInCycle(burst, rem, true);
    }
  }
  return total;
}

export interface IntervalSpawnResult {
  readonly count: number;
  readonly spawnSeqBase: number;
}

/** Computes the exact closed-form spawn count and starting sequence id for `(prevTime, nextTime]`. */
export function countIntervalSpawns(
  emitter: VfxEmitter,
  prevTime: number,
  nextTime: number,
  loopOverride: ParticleLoopMode,
  emissionScale: number,
): IntervalSpawnResult {
  const base = cumulativeEmitterSpawns(emitter, prevTime, loopOverride, emissionScale);
  if (nextTime <= prevTime) return { count: 0, spawnSeqBase: base };
  const end = cumulativeEmitterSpawns(emitter, nextTime, loopOverride, emissionScale);
  return { count: Math.max(0, end - base), spawnSeqBase: base };
}
