import type { JsonObject, Optional } from "@icicle-engine/core/protocol-client";

export const VFX_FORMAT_V1 = "icicle.vfx@1" as const;
export const MAX_VFX_EMITTERS = 16;
export const MAX_VFX_CAPACITY = 262_144;
export const MAX_VFX_CURVE_STOPS = 8;

export const VFX_STAGES = ["spawn", "shape", "init", "update", "collision", "render"] as const;
export type VfxStageKind = (typeof VFX_STAGES)[number];

export const VFX_SIMULATION_SPACES = ["world", "local"] as const;
export type VfxSimulationSpace = (typeof VFX_SIMULATION_SPACES)[number];

export const VFX_SUB_TRIGGERS = ["onDeath", "onCollision"] as const;
export type VfxSubEmitterTrigger = (typeof VFX_SUB_TRIGGERS)[number];

export const VFX_SHAPE_KINDS = [
  "point",
  "sphere",
  "hemisphere",
  "box",
  "cone",
  "circle",
  "ring",
] as const;
export type VfxShapeKind = (typeof VFX_SHAPE_KINDS)[number];

export const VFX_LOCAL_FORCE_KINDS = ["none", "attractor", "vortex"] as const;
export type VfxLocalForceKind = (typeof VFX_LOCAL_FORCE_KINDS)[number];

export const VFX_COLLISION_MODES = ["none", "plane", "depthBuffer", "globalSdf"] as const;
export type VfxCollisionMode = (typeof VFX_COLLISION_MODES)[number];

export const VFX_RENDER_MODES = [
  "billboard",
  "stretchedBillboard",
  "horizontalBillboard",
  "ribbon",
  "mesh",
] as const;
export type VfxRenderMode = (typeof VFX_RENDER_MODES)[number];

export const VFX_BLEND_MODES = ["alpha", "additive", "premultiplied"] as const;
export type VfxBlendMode = (typeof VFX_BLEND_MODES)[number];

export const VFX_SORT_MODES = ["none", "byDistance", "byAge"] as const;
export type VfxSortMode = (typeof VFX_SORT_MODES)[number];

export const VFX_RIBBON_UV_MODES = ["stretch", "tile"] as const;
export type VfxRibbonUvMode = (typeof VFX_RIBBON_UV_MODES)[number];

export type Vec2 = readonly [number, number];
export type Vec3 = readonly [number, number, number];
export type Vec4 = readonly [number, number, number, number];
export type VfxSizeKey = readonly [number, number];
export type VfxColorKey = readonly [number, number, number, number, number];

export interface VfxBurstDoc {
  readonly time: number;
  readonly count: number;
  readonly cycles: number;
  readonly interval: number;
}

export interface VfxSubEmitterDoc {
  readonly source: number;
  readonly trigger: VfxSubEmitterTrigger;
  readonly count: number;
  readonly inheritVelocity: number;
  readonly inheritColor: boolean;
}

export interface VfxSpawnDoc {
  readonly rate: number;
  readonly bursts: readonly VfxBurstDoc[];
  readonly subEmitter?: Optional<VfxSubEmitterDoc>;
}

export interface VfxShapeDoc {
  readonly kind: VfxShapeKind;
  readonly radius: number;
  readonly angle: number;
  readonly thickness: number;
  readonly halfExtents: Vec3;
  readonly offset: Vec3;
}

export interface VfxInitDoc {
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

export interface VfxTurbulenceDoc {
  readonly strength: number;
  readonly frequency: number;
  readonly scrollSpeed: number;
}

export interface VfxLocalForceDoc {
  readonly kind: VfxLocalForceKind;
  readonly center: Vec3;
  readonly axis: Vec3;
  readonly strength: number;
  readonly falloff: number;
}

export interface VfxCollisionDoc {
  readonly mode: VfxCollisionMode;
  readonly planeNormal: Vec3;
  readonly planeDistance: number;
  readonly bounce: number;
  readonly friction: number;
  readonly killOnHit: boolean;
  readonly thickness: number;
}

export interface VfxUpdateDoc {
  readonly gravity: Vec3;
  readonly drag: number;
  readonly alignToVelocity: boolean;
  readonly sizeOverLife: readonly VfxSizeKey[];
  readonly colorOverLife: readonly VfxColorKey[];
  readonly flipbookFps: number;
  readonly flipbookCycles: number;
  readonly turbulence: VfxTurbulenceDoc;
  readonly localForce: VfxLocalForceDoc;
  readonly collision: VfxCollisionDoc;
}

export interface VfxRibbonDoc {
  readonly width: number;
  readonly uvMode: VfxRibbonUvMode;
  readonly uvTileLength: number;
  readonly minVertexDistance: number;
}

export interface VfxRenderDoc {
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
  readonly ribbon?: Optional<VfxRibbonDoc>;
  readonly castShadow: boolean;
}

export interface VfxEmitterDoc {
  readonly name: string;
  readonly capacity: number;
  readonly simulationSpace: VfxSimulationSpace;
  readonly duration: number;
  readonly looping: boolean;
  readonly startDelay: number;
  readonly prewarm: boolean;
  readonly spawn: VfxSpawnDoc;
  readonly shape: VfxShapeDoc;
  readonly init: VfxInitDoc;
  readonly update: VfxUpdateDoc;
  readonly render: VfxRenderDoc;
}

export interface VfxDoc {
  readonly format: typeof VFX_FORMAT_V1;
  readonly boundsHalfExtent: Vec3;
  readonly emitters: readonly VfxEmitterDoc[];
}

export interface VfxPoint {
  readonly x: number;
  readonly y: number;
}

export interface VfxNode {
  readonly id: string;
  readonly emitterIndex: number;
  readonly stage: VfxStageKind;
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

export interface VfxEdge {
  readonly id: string;
  readonly kind: "stage" | VfxSubEmitterTrigger;
  readonly fromNodeId: string;
  readonly toNodeId: string;
  readonly fromEmitter: number;
  readonly toEmitter: number;
  readonly x1: number;
  readonly y1: number;
  readonly x2: number;
  readonly y2: number;
}

export interface VfxGraphLayout {
  readonly nodes: readonly VfxNode[];
  readonly edges: readonly VfxEdge[];
  readonly positions: Readonly<Record<string, VfxPoint>>;
}

export interface VfxGraphBounds {
  readonly minX: number;
  readonly minY: number;
  readonly maxX: number;
  readonly maxY: number;
  readonly width: number;
  readonly height: number;
}

export const NODE_WIDTH = 156;
export const NODE_HEIGHT = 72;
export const STAGE_GAP_X = 44;
export const EMITTER_GAP_Y = 148;
export const GRAPH_ORIGIN_X = 36;
export const GRAPH_ORIGIN_Y = 56;

export const nodeIdOf = (emitterIndex: number, stage: VfxStageKind): string =>
  `e${emitterIndex}:${stage}`;

export const defaultRibbonDoc = (): VfxRibbonDoc => ({
  width: 0.15,
  uvMode: "stretch",
  uvTileLength: 1.0,
  minVertexDistance: 0.05,
});

export function defaultEmitterDoc(name = "emitter_0"): VfxEmitterDoc {
  return {
    name,
    capacity: 256,
    simulationSpace: "world",
    duration: 2.0,
    looping: true,
    startDelay: 0.0,
    prewarm: false,
    spawn: { rate: 10.0, bursts: [] },
    shape: {
      kind: "point",
      radius: 0.5,
      angle: 0.5,
      thickness: 1.0,
      halfExtents: [0.5, 0.5, 0.5],
      offset: [0, 0, 0],
    },
    init: {
      lifetime: [0.5, 1.0],
      speed: [1.0, 2.0],
      velocityBias: [0, 0, 0],
      size: [0.1, 0.2],
      rotation: [0, 0],
      angularVelocity: [0, 0],
      color: [1, 1, 1, 1],
      flipbookFrame: [0, 0],
    },
    update: {
      gravity: [0, 0, 0],
      drag: 0.0,
      alignToVelocity: false,
      sizeOverLife: [],
      colorOverLife: [],
      flipbookFps: 0.0,
      flipbookCycles: 0.0,
      turbulence: { strength: 0.0, frequency: 1.0, scrollSpeed: 0.5 },
      localForce: {
        kind: "none",
        center: [0, 0, 0],
        axis: [0, 1, 0],
        strength: 0.0,
        falloff: 1.0,
      },
      collision: {
        mode: "none",
        planeNormal: [0, 1, 0],
        planeDistance: 0.0,
        bounce: 0.5,
        friction: 0.2,
        killOnHit: false,
        thickness: 0.05,
      },
    },
    render: {
      mode: "billboard",
      blend: "premultiplied",
      flipbook: [1, 1],
      softParticleFade: 0.0,
      lit: false,
      sortMode: "none",
      velocityStretch: 0.1,
      minStretchLength: 0.02,
      castShadow: false,
    },
  };
}

export function defaultVfxDoc(): VfxDoc {
  return {
    format: VFX_FORMAT_V1,
    boundsHalfExtent: [2, 2, 2],
    emitters: [defaultEmitterDoc("emitter_0")],
  };
}

const isRecord = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);

const num = (v: unknown, fallback: number): number =>
  typeof v === "number" && Number.isFinite(v) ? v : fallback;

const int = (v: unknown, fallback: number): number =>
  typeof v === "number" && Number.isFinite(v) ? Math.round(v) : fallback;

const bool = (v: unknown, fallback: boolean): boolean => (typeof v === "boolean" ? v : fallback);

const oneOf = <T extends string>(v: unknown, allowed: readonly T[], fallback: T): T =>
  typeof v === "string" && allowed.includes(v as T) ? (v as T) : fallback;

const clampRange = (v: number, min: number, max: number): number => Math.min(max, Math.max(min, v));

const vec2 = (v: unknown, fallback: Vec2): Vec2 =>
  Array.isArray(v) && v.length === 2
    ? [num(v[0], fallback[0]), num(v[1], fallback[1])]
    : [...fallback];

const range2 = (v: unknown, fallback: Vec2, min?: number): Vec2 => {
  const [rawA, rawB] = vec2(v, fallback);
  const a = min !== undefined ? Math.max(min, rawA) : rawA;
  const b = min !== undefined ? Math.max(min, rawB) : rawB;
  return [a, Math.max(a, b)];
};

const vec3 = (v: unknown, fallback: Vec3): Vec3 =>
  Array.isArray(v) && v.length === 3
    ? [num(v[0], fallback[0]), num(v[1], fallback[1]), num(v[2], fallback[2])]
    : [...fallback];

const vec4 = (v: unknown, fallback: Vec4): Vec4 =>
  Array.isArray(v) && v.length === 4
    ? [
        num(v[0], fallback[0]),
        num(v[1], fallback[1]),
        num(v[2], fallback[2]),
        num(v[3], fallback[3]),
      ]
    : [...fallback];

const readLit = (v: unknown): boolean => (typeof v === "boolean" ? v : v === "lit");

function readSizeCurve(raw: unknown): readonly VfxSizeKey[] {
  if (!Array.isArray(raw)) return [];
  const out: VfxSizeKey[] = [];
  for (const item of raw.slice(0, MAX_VFX_CURVE_STOPS)) {
    if (Array.isArray(item) && item.length === 2) {
      out.push([num(item[0], 0), num(item[1], 1)]);
    }
  }
  return out.sort((a, b) => a[0] - b[0]);
}

function readColorCurve(raw: unknown): readonly VfxColorKey[] {
  if (!Array.isArray(raw)) return [];
  const out: VfxColorKey[] = [];
  for (const item of raw.slice(0, MAX_VFX_CURVE_STOPS)) {
    if (Array.isArray(item) && item.length === 5) {
      out.push([
        num(item[0], 0),
        num(item[1], 1),
        num(item[2], 1),
        num(item[3], 1),
        num(item[4], 1),
      ]);
    }
  }
  return out.sort((a, b) => a[0] - b[0]);
}

/** Normalizes any parsed `.ivfx` TOML/JSON object into a complete `VfxDoc` with schema defaults. */
export function normalizeVfxDoc(raw: unknown): VfxDoc {
  if (!isRecord(raw)) return defaultVfxDoc();
  const boundsHalfExtent = vec3(raw.boundsHalfExtent, [2, 2, 2]);
  const rawEmitters = (
    Array.isArray(raw.emitters) && raw.emitters.length > 0 ? raw.emitters : [{}]
  ).slice(0, MAX_VFX_EMITTERS);
  const emitters: VfxEmitterDoc[] = rawEmitters.map((entry, i) => {
    const def = defaultEmitterDoc(`emitter_${i}`);
    if (!isRecord(entry)) return def;
    const sp = isRecord(entry.spawn) ? entry.spawn : {};
    const bursts: VfxBurstDoc[] = Array.isArray(sp.bursts)
      ? sp.bursts.filter(isRecord).map((b) => ({
          time: Math.max(0, num(b.time, 0)),
          count: clampRange(int(b.count, 1), 0, MAX_VFX_CAPACITY),
          cycles: Math.max(0, int(b.cycles, 1)),
          interval: Math.max(0, num(b.interval, 0)),
        }))
      : [];
    let subEmitter: Optional<VfxSubEmitterDoc>;
    if (isRecord(sp.subEmitter)) {
      const source = int(sp.subEmitter.source, -1);
      if (source >= 0 && source < rawEmitters.length && source !== i) {
        subEmitter = {
          source,
          trigger: oneOf(sp.subEmitter.trigger, VFX_SUB_TRIGGERS, "onDeath"),
          count: clampRange(int(sp.subEmitter.count, 1), 1, 1024),
          inheritVelocity: clampRange(num(sp.subEmitter.inheritVelocity, 0), 0, 10),
          inheritColor: bool(sp.subEmitter.inheritColor, false),
        };
      }
    }
    const sh = isRecord(entry.shape) ? entry.shape : {};
    const ini = isRecord(entry.init) ? entry.init : {};
    const color = vec4(ini.color, def.init.color);
    const colorB = ini.colorB !== undefined ? vec4(ini.colorB, color) : undefined;
    const up = isRecord(entry.update) ? entry.update : {};
    const turb = isRecord(up.turbulence) ? up.turbulence : {};
    const lf = isRecord(up.localForce) ? up.localForce : {};
    const col = isRecord(up.collision) ? up.collision : {};
    const rn = isRecord(entry.render) ? entry.render : {};
    const texture =
      typeof rn.texture === "string" && rn.texture.length > 0 ? rn.texture : undefined;
    const mesh = typeof rn.mesh === "string" && rn.mesh.length > 0 ? rn.mesh : undefined;
    const flipbook = vec2(rn.flipbook, def.render.flipbook);
    const ribbon: Optional<VfxRibbonDoc> = isRecord(rn.ribbon)
      ? {
          width: Math.max(1e-4, num(rn.ribbon.width, 0.15)),
          uvMode: oneOf(rn.ribbon.uvMode, VFX_RIBBON_UV_MODES, "stretch"),
          uvTileLength: Math.max(1e-4, num(rn.ribbon.uvTileLength, 1.0)),
          minVertexDistance: Math.max(0, num(rn.ribbon.minVertexDistance, 0.05)),
        }
      : undefined;

    return {
      name: typeof entry.name === "string" && entry.name.length > 0 ? entry.name : def.name,
      capacity: clampRange(int(entry.capacity, def.capacity), 1, MAX_VFX_CAPACITY),
      simulationSpace: oneOf(entry.simulationSpace, VFX_SIMULATION_SPACES, def.simulationSpace),
      duration: Math.max(1e-4, num(entry.duration, def.duration)),
      looping: bool(entry.looping, def.looping),
      startDelay: Math.max(0, num(entry.startDelay, def.startDelay)),
      prewarm: bool(entry.prewarm, def.prewarm),
      spawn: {
        rate: Math.max(0, num(sp.rate, def.spawn.rate)),
        bursts,
        ...(subEmitter ? { subEmitter } : {}),
      },
      shape: {
        kind: oneOf(sh.kind, VFX_SHAPE_KINDS, def.shape.kind),
        radius: Math.max(0, num(sh.radius, def.shape.radius)),
        angle: clampRange(num(sh.angle, def.shape.angle), 0, Math.PI),
        thickness: clampRange(num(sh.thickness, def.shape.thickness), 0, 1),
        halfExtents: vec3(sh.halfExtents, def.shape.halfExtents),
        offset: vec3(sh.offset, def.shape.offset),
      },
      init: {
        lifetime: range2(ini.lifetime, def.init.lifetime, 1e-4),
        speed: range2(ini.speed, def.init.speed),
        velocityBias: vec3(ini.velocityBias, def.init.velocityBias),
        size: range2(ini.size, def.init.size, 0),
        rotation: range2(ini.rotation, def.init.rotation),
        angularVelocity: range2(ini.angularVelocity, def.init.angularVelocity),
        color,
        ...(colorB ? { colorB } : {}),
        flipbookFrame: range2(ini.flipbookFrame, def.init.flipbookFrame, 0),
      },
      update: {
        gravity: vec3(up.gravity, def.update.gravity),
        drag: Math.max(0, num(up.drag, def.update.drag)),
        alignToVelocity: bool(up.alignToVelocity, def.update.alignToVelocity),
        sizeOverLife: readSizeCurve(up.sizeOverLife),
        colorOverLife: readColorCurve(up.colorOverLife),
        flipbookFps: Math.max(0, num(up.flipbookFps, def.update.flipbookFps)),
        flipbookCycles: Math.max(0, num(up.flipbookCycles, def.update.flipbookCycles)),
        turbulence: {
          strength: Math.max(0, num(turb.strength, def.update.turbulence.strength)),
          frequency: Math.max(1e-4, num(turb.frequency, def.update.turbulence.frequency)),
          scrollSpeed: num(turb.scrollSpeed, def.update.turbulence.scrollSpeed),
        },
        localForce: {
          kind: oneOf(lf.kind, VFX_LOCAL_FORCE_KINDS, def.update.localForce.kind),
          center: vec3(lf.center, def.update.localForce.center),
          axis: vec3(lf.axis, def.update.localForce.axis),
          strength: num(lf.strength, def.update.localForce.strength),
          falloff: clampRange(num(lf.falloff, def.update.localForce.falloff), 0, 4),
        },
        collision: {
          mode: oneOf(col.mode, VFX_COLLISION_MODES, def.update.collision.mode),
          planeNormal: vec3(col.planeNormal, def.update.collision.planeNormal),
          planeDistance: num(col.planeDistance, def.update.collision.planeDistance),
          bounce: clampRange(num(col.bounce, def.update.collision.bounce), 0, 1),
          friction: clampRange(num(col.friction, def.update.collision.friction), 0, 1),
          killOnHit: bool(col.killOnHit, def.update.collision.killOnHit),
          thickness: Math.max(0, num(col.thickness, def.update.collision.thickness)),
        },
      },
      render: {
        mode: oneOf(rn.mode, VFX_RENDER_MODES, def.render.mode),
        blend: oneOf(rn.blend, VFX_BLEND_MODES, def.render.blend),
        ...(texture !== undefined ? { texture } : {}),
        flipbook: [Math.max(1, Math.round(flipbook[0])), Math.max(1, Math.round(flipbook[1]))],
        ...(mesh !== undefined ? { mesh } : {}),
        softParticleFade: Math.max(0, num(rn.softParticleFade, def.render.softParticleFade)),
        lit: readLit(rn.lit),
        sortMode: oneOf(rn.sortMode, VFX_SORT_MODES, def.render.sortMode),
        velocityStretch: Math.max(0, num(rn.velocityStretch, def.render.velocityStretch)),
        minStretchLength: Math.max(0, num(rn.minStretchLength, def.render.minStretchLength)),
        ...(ribbon !== undefined ? { ribbon } : {}),
        castShadow: bool(rn.castShadow, def.render.castShadow),
      },
    };
  });
  return { format: VFX_FORMAT_V1, boundsHalfExtent, emitters };
}

/** Converts a `VfxDoc` into canonical JSON suitable for `asset.preview` and `asset.write`. */
export function serializeVfxDoc(doc: VfxDoc): JsonObject {
  return {
    format: doc.format,
    boundsHalfExtent: [...doc.boundsHalfExtent],
    emitters: doc.emitters.map(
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
          ...(e.render.texture !== undefined && e.render.texture !== ""
            ? { texture: e.render.texture }
            : {}),
          flipbook: [...e.render.flipbook],
          ...(e.render.mesh !== undefined && e.render.mesh !== "" ? { mesh: e.render.mesh } : {}),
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

/** Returns whether linking `fromIndex -> toIndex` as a sub-emitter keeps the graph acyclic. */
export function canConnectSubEmitter(doc: VfxDoc, fromIndex: number, toIndex: number): boolean {
  const n = doc.emitters.length;
  if (fromIndex < 0 || fromIndex >= n || toIndex < 0 || toIndex >= n || fromIndex === toIndex) {
    return false;
  }
  // Walk ancestors from `fromIndex`; if `toIndex` is an ancestor of `fromIndex`, adding `from -> to` creates a cycle.
  const visited = new Set<number>();
  let cur: Optional<number> = fromIndex;
  while (cur !== undefined && !visited.has(cur)) {
    visited.add(cur);
    const parent: Optional<number> = doc.emitters[cur]?.spawn.subEmitter?.source;
    if (parent === toIndex) return false;
    cur = parent;
  }
  return true;
}

/** Reorders emitters topologically so every sub-emitter source precedes its child, remapping indices. */
export function topoSortEmitters(doc: VfxDoc): {
  readonly doc: VfxDoc;
  readonly indexMap: readonly number[];
} {
  const n = doc.emitters.length;
  const inDegree = new Int32Array(n);
  const children: number[][] = Array.from({ length: n }, () => []);
  for (let i = 0; i < n; i++) {
    const src = doc.emitters[i]?.spawn.subEmitter?.source;
    if (src !== undefined && src >= 0 && src < n && src !== i) {
      inDegree[i] = (inDegree[i] as number) + 1;
      children[src]?.push(i);
    }
  }
  const ready: number[] = [];
  for (let i = 0; i < n; i++) if (inDegree[i] === 0) ready.push(i);
  const order: number[] = [];
  while (ready.length > 0) {
    // Pick smallest original index among ready nodes for stable ordering.
    ready.sort((a, b) => a - b);
    const u = ready.shift() as number;
    order.push(u);
    for (const v of children[u] ?? []) {
      inDegree[v] = (inDegree[v] as number) - 1;
      if (inDegree[v] === 0) ready.push(v);
    }
  }
  if (order.length < n) {
    return { doc, indexMap: Array.from({ length: n }, (_, i) => i) };
  }
  const indexMap = new Array<number>(n);
  for (let newIdx = 0; newIdx < n; newIdx++) {
    indexMap[order[newIdx] as number] = newIdx;
  }
  const emitters = order.map((oldIdx) => {
    const em = doc.emitters[oldIdx] as VfxEmitterDoc;
    const sub = em.spawn.subEmitter;
    if (!sub) return em;
    return {
      ...em,
      spawn: {
        ...em.spawn,
        subEmitter: { ...sub, source: indexMap[sub.source] as number },
      },
    };
  });
  return { doc: { ...doc, emitters }, indexMap };
}

/**
 * Links `fromIndex` to `toIndex` with `trigger`, topologically reordering emitters if `fromIndex > toIndex`.
 * Returns `undefined` when the link would form a cycle or indices are out of bounds.
 */
export function connectSubEmitter(
  doc: VfxDoc,
  fromIndex: number,
  toIndex: number,
  trigger: VfxSubEmitterTrigger,
  options?: { count?: number; inheritVelocity?: number; inheritColor?: boolean },
): Optional<{ readonly doc: VfxDoc; readonly fromIndex: number; readonly toIndex: number }> {
  if (!canConnectSubEmitter(doc, fromIndex, toIndex)) return undefined;
  const existing = doc.emitters[toIndex]?.spawn.subEmitter;
  const subEmitter: VfxSubEmitterDoc = {
    source: fromIndex,
    trigger,
    count: Math.max(1, Math.round(options?.count ?? existing?.count ?? 1)),
    inheritVelocity: Math.max(0, options?.inheritVelocity ?? existing?.inheritVelocity ?? 0),
    inheritColor: options?.inheritColor ?? existing?.inheritColor ?? false,
  };
  const nextDoc: VfxDoc = {
    ...doc,
    emitters: doc.emitters.map((em, i) =>
      i === toIndex ? { ...em, spawn: { ...em.spawn, subEmitter } } : em,
    ),
  };
  if (fromIndex > toIndex) {
    const sorted = topoSortEmitters(nextDoc);
    return {
      doc: sorted.doc,
      fromIndex: sorted.indexMap[fromIndex] as number,
      toIndex: sorted.indexMap[toIndex] as number,
    };
  }
  return { doc: nextDoc, fromIndex, toIndex };
}

/** Removes the incoming sub-emitter link from `childIndex`. */
export function disconnectSubEmitter(doc: VfxDoc, childIndex: number): VfxDoc {
  return {
    ...doc,
    emitters: doc.emitters.map((em, i) => {
      if (i !== childIndex || !em.spawn.subEmitter) return em;
      const { subEmitter: _removed, ...restSpawn } = em.spawn;
      return { ...em, spawn: restSpawn };
    }),
  };
}

function uniqueEmitterName(emitters: readonly VfxEmitterDoc[], base: string): string {
  const taken = new Set(emitters.map((e) => e.name));
  if (!taken.has(base)) return base;
  for (let i = 1; ; i++) {
    const candidate = `${base}_${i}`;
    if (!taken.has(candidate)) return candidate;
  }
}

export function addEmitter(doc: VfxDoc, name?: string): Optional<VfxDoc> {
  if (doc.emitters.length >= MAX_VFX_EMITTERS) return undefined;
  const chosen = uniqueEmitterName(doc.emitters, name ?? `emitter_${doc.emitters.length}`);
  return { ...doc, emitters: [...doc.emitters, defaultEmitterDoc(chosen)] };
}

export function duplicateEmitter(doc: VfxDoc, index: number): Optional<VfxDoc> {
  const source = doc.emitters[index];
  if (!source || doc.emitters.length >= MAX_VFX_EMITTERS) return undefined;
  const [copy] = normalizeVfxDoc(serializeVfxDoc({ ...doc, emitters: [source] })).emitters;
  if (!copy) return undefined;
  const named: VfxEmitterDoc = {
    ...copy,
    name: uniqueEmitterName(doc.emitters, `${source.name}_copy`),
    spawn: { rate: copy.spawn.rate, bursts: [...copy.spawn.bursts] },
  };
  return { ...doc, emitters: [...doc.emitters, named] };
}

/** Removes emitter `index` (keeping at least one emitter) and fixes sub-emitter references. */
export function removeEmitter(doc: VfxDoc, index: number): Optional<VfxDoc> {
  if (doc.emitters.length <= 1 || index < 0 || index >= doc.emitters.length) return undefined;
  const remaining = doc.emitters.filter((_, i) => i !== index);
  const fixed = remaining.map((em) => {
    const sub = em.spawn.subEmitter;
    if (!sub) return em;
    if (sub.source === index) {
      const { subEmitter: _removed, ...restSpawn } = em.spawn;
      return { ...em, spawn: restSpawn };
    }
    if (sub.source > index) {
      return {
        ...em,
        spawn: { ...em.spawn, subEmitter: { ...sub, source: sub.source - 1 } },
      };
    }
    return em;
  });
  return { ...doc, emitters: fixed };
}

export function updateEmitter(
  doc: VfxDoc,
  index: number,
  patch: (em: VfxEmitterDoc) => VfxEmitterDoc,
): VfxDoc {
  if (index < 0 || index >= doc.emitters.length) return doc;
  return {
    ...doc,
    emitters: doc.emitters.map((em, i) => (i === index ? patch(em) : em)),
  };
}

const clamp01 = (v: number): number => Math.min(1, Math.max(0, v));

export function addSizeStop(
  stops: readonly VfxSizeKey[],
  t?: number,
  value = 1,
): readonly VfxSizeKey[] {
  if (stops.length >= MAX_VFX_CURVE_STOPS) return stops;
  const nextT =
    t !== undefined ? clamp01(t) : stops.length === 0 ? 0 : stops.length === 1 ? 1 : 0.5;
  const nextVal = Math.max(0, value);
  return [...stops, [nextT, nextVal] as const].sort((a, b) => a[0] - b[0]);
}

export function updateSizeStop(
  stops: readonly VfxSizeKey[],
  index: number,
  t: number,
  value: number,
): readonly VfxSizeKey[] {
  if (index < 0 || index >= stops.length) return stops;
  return stops
    .map((stop, i) => (i === index ? ([clamp01(t), Math.max(0, value)] as const) : stop))
    .sort((a, b) => a[0] - b[0]);
}

export function removeSizeStop(stops: readonly VfxSizeKey[], index: number): readonly VfxSizeKey[] {
  return stops.filter((_, i) => i !== index);
}

export function addColorStop(
  stops: readonly VfxColorKey[],
  t?: number,
  rgba: Vec4 = [1, 1, 1, 1],
): readonly VfxColorKey[] {
  if (stops.length >= MAX_VFX_CURVE_STOPS) return stops;
  const nextT =
    t !== undefined ? clamp01(t) : stops.length === 0 ? 0 : stops.length === 1 ? 1 : 0.5;
  return [...stops, [nextT, rgba[0], rgba[1], rgba[2], rgba[3]] as const].sort(
    (a, b) => a[0] - b[0],
  );
}

export function updateColorStop(
  stops: readonly VfxColorKey[],
  index: number,
  t: number,
  rgba: Vec4,
): readonly VfxColorKey[] {
  if (index < 0 || index >= stops.length) return stops;
  return stops
    .map((stop, i) =>
      i === index ? ([clamp01(t), rgba[0], rgba[1], rgba[2], rgba[3]] as const) : stop,
    )
    .sort((a, b) => a[0] - b[0]);
}

export function removeColorStop(
  stops: readonly VfxColorKey[],
  index: number,
): readonly VfxColorKey[] {
  return stops.filter((_, i) => i !== index);
}

/** Computes stage node coordinates and all stage & sub-emitter edges for `doc`. */
export function computeDefaultGraphLayout(
  doc: VfxDoc,
  overrides: Readonly<Record<string, VfxPoint>> = {},
): VfxGraphLayout {
  const nodes: VfxNode[] = [];
  const positions: Record<string, VfxPoint> = {};
  const nodeById = new Map<string, VfxNode>();

  for (let ei = 0; ei < doc.emitters.length; ei++) {
    const baseY = GRAPH_ORIGIN_Y + ei * EMITTER_GAP_Y;
    for (let si = 0; si < VFX_STAGES.length; si++) {
      const stage = VFX_STAGES[si] as VfxStageKind;
      const id = nodeIdOf(ei, stage);
      const defaultPos: VfxPoint = {
        x: GRAPH_ORIGIN_X + si * (NODE_WIDTH + STAGE_GAP_X),
        y: baseY,
      };
      const pos = overrides[id] ?? defaultPos;
      positions[id] = pos;
      const node: VfxNode = {
        id,
        emitterIndex: ei,
        stage,
        x: pos.x,
        y: pos.y,
        width: NODE_WIDTH,
        height: NODE_HEIGHT,
      };
      nodes.push(node);
      nodeById.set(id, node);
    }
  }

  const edges: VfxEdge[] = [];
  for (let ei = 0; ei < doc.emitters.length; ei++) {
    for (let si = 0; si < VFX_STAGES.length - 1; si++) {
      const from = nodeById.get(nodeIdOf(ei, VFX_STAGES[si] as VfxStageKind));
      const to = nodeById.get(nodeIdOf(ei, VFX_STAGES[si + 1] as VfxStageKind));
      if (!from || !to) continue;
      edges.push({
        id: `stage:${from.id}->${to.id}`,
        kind: "stage",
        fromNodeId: from.id,
        toNodeId: to.id,
        fromEmitter: ei,
        toEmitter: ei,
        x1: from.x + from.width,
        y1: from.y + from.height / 2,
        x2: to.x,
        y2: to.y + to.height / 2,
      });
    }
    const sub = doc.emitters[ei]?.spawn.subEmitter;
    if (!sub) continue;
    const fromStage: VfxStageKind = sub.trigger === "onCollision" ? "collision" : "update";
    const from = nodeById.get(nodeIdOf(sub.source, fromStage));
    const to = nodeById.get(nodeIdOf(ei, "spawn"));
    if (!from || !to) continue;
    edges.push({
      id: `sub:${sub.source}:${sub.trigger}->${ei}`,
      kind: sub.trigger,
      fromNodeId: from.id,
      toNodeId: to.id,
      fromEmitter: sub.source,
      toEmitter: ei,
      x1: from.x + from.width / 2,
      y1: from.y + from.height,
      x2: to.x,
      y2: to.y + to.height / 2,
    });
  }

  return { nodes, edges, positions };
}

export function moveNode(
  positions: Readonly<Record<string, VfxPoint>>,
  nodeId: string,
  pos: VfxPoint,
): Readonly<Record<string, VfxPoint>> {
  return { ...positions, [nodeId]: { x: pos.x, y: pos.y } };
}

export function graphBounds(nodes: readonly VfxNode[]): VfxGraphBounds {
  if (nodes.length === 0) return { minX: 0, minY: 0, maxX: 0, maxY: 0, width: 0, height: 0 };
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (const n of nodes) {
    minX = Math.min(minX, n.x);
    minY = Math.min(minY, n.y);
    maxX = Math.max(maxX, n.x + n.width);
    maxY = Math.max(maxY, n.y + n.height);
  }
  return { minX, minY, maxX, maxY, width: maxX - minX, height: maxY - minY };
}

export function fitViewTransform(
  bounds: VfxGraphBounds,
  viewWidth: number,
  viewHeight: number,
  padding = 40,
): { readonly x: number; readonly y: number; readonly scale: number } {
  if (bounds.width <= 0 || bounds.height <= 0 || viewWidth <= 0 || viewHeight <= 0) {
    return { x: 0, y: 0, scale: 1 };
  }
  const availW = Math.max(1, viewWidth - padding * 2);
  const availH = Math.max(1, viewHeight - padding * 2);
  const scale = Math.min(
    2,
    Math.max(0.25, Math.min(availW / bounds.width, availH / bounds.height)),
  );
  const x = (viewWidth - bounds.width * scale) / 2 - bounds.minX * scale;
  const y = (viewHeight - bounds.height * scale) / 2 - bounds.minY * scale;
  return { x, y, scale };
}

/** Cubic Bezier SVG path string connecting `(x1, y1)` to `(x2, y2)`. */
export function edgeBezierPath(x1: number, y1: number, x2: number, y2: number): string {
  const dx = Math.abs(x2 - x1);
  const dy = Math.abs(y2 - y1);
  const curve = Math.max(36, Math.min(140, dx * 0.45 + dy * 0.25));
  return `M ${x1} ${y1} C ${x1 + curve} ${y1}, ${x2 - curve} ${y2}, ${x2} ${y2}`;
}
