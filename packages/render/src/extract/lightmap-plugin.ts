import {
  type App,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  type Component,
  type ComponentOf,
  type ComponentValue,
  createField,
  defineComponent,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineResource,
  defineSystem,
  type Entity,
  Extract,
  enumOf,
  type Field,
  f32,
  isVolumeEnabled,
  isVolumeUnbound,
  type MethodOf,
  type ObjectResource,
  type Optional,
  type PlacedSystem,
  type Plugin,
  type ResourceOf,
  type Schema,
  schema,
  TransformPlugin,
  type Tuple,
  u32,
  Volume,
  VolumePlugin,
  vec4f,
  volumeMatrixOf,
  volumeWorldAabb,
  type World,
  world as worldParam,
} from "@icicle-engine/core";
import {
  type BakedLightmapAtlas,
  bakeLightmaps,
  type LightmapBakeInstance,
  type LightmapBakeStats,
  type LightmapDirectionalLight,
  type LightmapImportanceRegion,
  type LightmapPointLight,
  type LightmapProbeGrid,
  type LightmapSpotLight,
  sampleProbeGrid,
} from "../gi/lightmap-baker.ts";
import { LIGHTMAP_RGBM_MAX } from "../gi/lightmap-uv.ts";
import type { Material } from "../materials/material.ts";
import type { BakedMesh } from "../pools/baked-mesh.ts";
import type { LightmapStats } from "../protocol.ts";
import type { TextureTableEntry } from "../textures/texture-table.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import {
  DirectionalLight,
  extractLightingFromWorld,
  LightingPlugin,
  PointLight,
  SpotLight,
} from "./lighting.ts";
import {
  MaterialOverrides,
  MeshExtract,
  MeshRenderer,
  MeshRendererPlugin,
} from "./mesh-renderer.ts";
import { RenderPlugin } from "./render-plugin.ts";
import { Renderer } from "./renderer.ts";
import { drawn, InheritedVisibility, RenderHidden, VisibilityPlugin } from "./visibility.ts";

const boolField = (fallback: boolean): Field<boolean> =>
  createField<boolean>({
    size: 4,
    align: 4,
    json: { type: "boolean", default: fallback },
    read: (col, at) => col.u32[at] !== 0,
    write: (col, at, value) => {
      col.u32[at] = value ? 1 : 0;
    },
  }).default(fallback);

/** Baked Lightmap GI blending mode. */
export type LightmapMode = "baked" | "hybrid" | "realtime";

/** Serializable scene-level Lightmap GI configuration (`icicle.LightmapGI`). */
export interface LightmapGI {
  enabled: boolean;
  mode: LightmapMode;
  bakeDirect: boolean;
  bounces: number;
  samples: number;
  texelsPerUnit: number;
  atlasSize: number;
  intensity: number;
  probeSpacing: number;
  maxRange: number;
}

export const LightmapGI: ResourceOf<LightmapGI> = defineResource("icicle.LightmapGI", {
  enabled: boolField(true),
  mode: enumOf("baked", "hybrid", "realtime"),
  bakeDirect: boolField(false),
  bounces: u32.default(2).bounds({ min: 0, max: 6 }),
  samples: u32.default(32).bounds({ min: 1, max: 512 }),
  texelsPerUnit: f32.default(4).bounds({ min: 0.25, max: 64 }),
  atlasSize: u32.default(256).bounds({ min: 16, max: 2048 }),
  intensity: f32.default(1).bounds({ min: 0, max: 16 }),
  probeSpacing: f32.default(2).bounds({ min: 0.25, max: 64 }),
  maxRange: f32.default(LIGHTMAP_RGBM_MAX).bounds({ min: 1, max: 64 }),
});

/** Marks a `MeshRenderer` Entity as a participant in static Lightmap GI baking. */
export const LightmapStatic: Component<{
  readonly scale: Field<number>;
  readonly castShadow: Field<boolean>;
  readonly receiveLightmap: Field<boolean>;
}> = defineComponent(
  "icicle.LightmapStatic",
  {
    scale: f32.default(1).bounds({ min: 0.1, max: 16 }),
    castShadow: boolField(true),
    receiveLightmap: boolField(true),
  },
  { requires: [MeshRenderer] },
);
export type LightmapStatic = ComponentValue<typeof LightmapStatic>;

/** Bitmask flags in `BakedLightmap.flags`. */
export const BakedLightmapFlag: { readonly IncludesDirect: 1 } = {
  IncludesDirect: 1,
} as const;

/** Baked lightmap atlas placement bound to a static `MeshRenderer` Entity. */
export interface BakedLightmap {
  atlas: number;
  /** `[scaleU, scaleV, offsetU, offsetV]` mapping normalized `uv1` into the atlas page. */
  st: Tuple<number, 4>;
  intensity: number;
  flags: number;
}

export const BakedLightmap: ComponentOf<BakedLightmap> = defineComponent(
  "icicle.BakedLightmap",
  {
    atlas: u32.default(0),
    st: vec4f.default([1, 1, 0, 0]),
    intensity: f32.default(1).bounds({ min: 0, max: 16 }),
    flags: u32.default(0),
  },
  { track: true },
);

/** Prioritizes Lightmap GI texel density and scopes 3D volumetric light probe placement. */
export interface LightmapImportanceVolume {
  texelScale: number;
  /** Positive values override `LightmapGI.probeSpacing` inside the volume. */
  probeSpacing: number;
}

export const LightmapImportanceVolume: ComponentOf<LightmapImportanceVolume> = defineComponent(
  "icicle.LightmapImportanceVolume",
  {
    texelScale: f32.default(1).bounds({ min: 0.1, max: 16 }),
    probeSpacing: f32.default(0).bounds({ min: 0, max: 64 }),
  },
  { requires: [Volume] },
);

/** Non-state GPU residency store for baked RGBM lightmap atlases and volumetric probes. */
export class LightmapRuntimeStore {
  atlases: readonly BakedLightmapAtlas[] = [];
  probes: Optional<LightmapProbeGrid>;
  lastStats: Optional<LightmapBakeStats>;
  version = 0;
  #renderer: Optional<Renderer>;
  #entries: TextureTableEntry[] = [];
  #handles: number[] = [];

  /** Returns the `TextureTable` handle for `atlasIndex`, or `0` when not uploaded. */
  handleOf(atlasIndex: number): number {
    return this.#handles[atlasIndex] ?? 0;
  }

  /** Attaches (or re-attaches after device loss) to `renderer` and re-uploads current atlases. */
  attachRenderer(renderer: Renderer): void {
    this.#renderer = renderer;
    this.#entries = [];
    this.#handles = [];
    this.#uploadTo(renderer);
    this.version++;
  }

  /** Replaces baked CPU atlases & probes and immediately syncs GPU TexturePages when live. */
  setBaked(
    atlases: readonly BakedLightmapAtlas[],
    probes: Optional<LightmapProbeGrid>,
    stats: LightmapBakeStats,
  ): void {
    this.#releaseGpu();
    this.atlases = atlases;
    this.probes = probes;
    this.lastStats = stats;
    if (this.#renderer) {
      this.#uploadTo(this.#renderer);
    }
    this.version++;
  }

  /** Frees all GPU pages and resets CPU atlases, probes and stats. */
  clear(): boolean {
    const had =
      this.atlases.length > 0 || this.probes !== undefined || this.lastStats !== undefined;
    this.#releaseGpu();
    this.atlases = [];
    this.probes = undefined;
    this.lastStats = undefined;
    this.version++;
    return had;
  }

  dispose(): void {
    this.#releaseGpu();
    this.#renderer = undefined;
    this.atlases = [];
    this.probes = undefined;
    this.lastStats = undefined;
  }

  #releaseGpu(): void {
    const renderer = this.#renderer;
    if (!renderer) {
      this.#entries = [];
      this.#handles = [];
      return;
    }
    for (const entry of this.#entries) {
      try {
        renderer.pages.remove(entry);
      } catch {
        // Ignore stale entries during device loss teardown.
      }
    }
    this.#entries = [];
    this.#handles = [];
  }

  #uploadTo(renderer: Renderer): void {
    for (let i = 0; i < this.atlases.length; i++) {
      const atlas = this.atlases[i];
      if (!atlas) continue;
      const entry = renderer.pages.add(atlas.texture);
      const ref = `icicle.lightmap:atlas-${i}`;
      renderer.textures.place(ref, entry);
      this.#entries.push(entry);
      this.#handles.push(renderer.textures.handleOf(ref));
    }
    if (this.#entries.length > 0) {
      renderer.textures.upload(renderer.session);
    }
  }
}

export const LightmapRuntime: ObjectResource<LightmapRuntimeStore> =
  defineObjectResource<LightmapRuntimeStore>("icicle.LightmapRuntime", { state: false });

function packLightmapParams(
  intensity: number,
  hasProbe: boolean,
  hybrid: boolean,
  bakedDirect: boolean,
): number {
  const q = Math.max(0, Math.min(0xffff, Math.round(Math.max(0, Math.min(16, intensity)) * 4095)));
  const flags = (hasProbe ? 1 : 0) | (hybrid ? 2 : 0) | (bakedDirect ? 4 : 0);
  return ((q << 16) | flags) >>> 0;
}

async function readMaterialColors(
  assets: Optional<AssetStore>,
  matHandle: AssetHandle,
  fallbackRef: Optional<string>,
  cache: Map<AssetHandle, Optional<Material>>,
): Promise<{
  readonly albedo: readonly [number, number, number];
  readonly emissive: readonly [number, number, number];
}> {
  let handle = matHandle;
  if (assets && handle === 0 && fallbackRef) {
    try {
      handle = assets.load(fallbackRef);
    } catch {
      handle = 0 as AssetHandle;
    }
  }
  let mat: Optional<Material>;
  if (assets && handle !== 0) {
    if (cache.has(handle)) {
      mat = cache.get(handle);
    } else {
      const current = assets.get(handle) as Optional<Material>;
      if (current && typeof current === "object" && "params" in current && current.params) {
        mat = current;
      } else {
        try {
          const reread = (await assets.reread(handle)) as Optional<Material>;
          if (reread && typeof reread === "object" && "params" in reread) mat = reread;
        } catch {
          mat = undefined;
        }
      }
      cache.set(handle, mat);
    }
  }
  const params = mat?.params as Optional<Record<string, unknown>>;
  const bc = params?.baseColorFactor;
  const em = params?.emissiveFactor;
  const albedo: readonly [number, number, number] =
    Array.isArray(bc) && bc.length >= 3
      ? [Number(bc[0]) || 0, Number(bc[1]) || 0, Number(bc[2]) || 0]
      : [0.8, 0.8, 0.8];
  const emissive: readonly [number, number, number] =
    Array.isArray(em) && em.length >= 3
      ? [Number(em[0]) || 0, Number(em[1]) || 0, Number(em[2]) || 0]
      : [0, 0, 0];
  return { albedo, emissive };
}

function isCpuBakedMesh(data: unknown): data is BakedMesh {
  if (!data || typeof data !== "object") return false;
  const m = data as Partial<BakedMesh>;
  return Boolean(m.positions && m.normals && m.clusters && m.clusterVertices && m.clusterTriangles);
}

async function resolveBakedMesh(
  assets: Optional<AssetStore>,
  handle: AssetHandle,
  cache: Map<AssetHandle, Optional<BakedMesh>>,
): Promise<Optional<BakedMesh>> {
  if (!assets || handle === 0) return undefined;
  if (cache.has(handle)) return cache.get(handle);
  const current = assets.get(handle);
  if (isCpuBakedMesh(current)) {
    cache.set(handle, current);
    return current;
  }
  let decoded: Optional<BakedMesh>;
  try {
    const reread = await assets.reread(handle);
    if (isCpuBakedMesh(reread)) decoded = reread;
  } catch {
    decoded = undefined;
  }
  cache.set(handle, decoded);
  return decoded;
}

function normalize3(
  x: number,
  y: number,
  z: number,
  fallback: readonly [number, number, number],
): readonly [number, number, number] {
  const len = Math.hypot(x, y, z);
  return len > 1e-6 ? [x / len, y / len, z / len] : fallback;
}

function currentLightmapStats(w: World): LightmapStats {
  const cfg = w.resource(LightmapGI);
  const store = w.resource(LightmapRuntime);
  const s = store?.lastStats;
  return {
    enabled: cfg.enabled,
    mode: cfg.mode,
    bakeDirect: s?.bakeDirect ?? cfg.bakeDirect,
    bounces: cfg.bounces,
    samples: cfg.samples,
    texelsPerUnit: cfg.texelsPerUnit,
    intensity: cfg.intensity,
    probeSpacing: cfg.probeSpacing,
    maxRange: cfg.maxRange,
    atlasCount: s?.atlasCount ?? 0,
    atlasSize: s?.atlasSize ?? cfg.atlasSize,
    bakedEntities: s?.bakedEntities ?? 0,
    probeCount: s?.probeCount ?? 0,
    totalTriangles: s?.totalTriangles ?? 0,
    bakedTexels: s?.bakedTexels ?? 0,
    averageIrradiance: s?.averageIrradiance ?? 0,
  };
}

/** Bakes Lightmap GI and volumetric probes from all eligible static `MeshRenderer` Entities in `world`. */
export async function bakeLightmapsFromWorld(
  w: World,
  overrides: {
    readonly bounces?: Optional<number>;
    readonly samples?: Optional<number>;
    readonly texelsPerUnit?: Optional<number>;
    readonly atlasSize?: Optional<number>;
    readonly bakeDirect?: Optional<boolean>;
    readonly intensity?: Optional<number>;
    readonly probeSpacing?: Optional<number>;
    readonly denoise?: Optional<boolean>;
    readonly includeAllStatic?: Optional<boolean>;
  } = {},
): Promise<LightmapStats> {
  const cfg = w.resource(LightmapGI);
  const nextCfg: LightmapGI = {
    enabled: cfg.enabled,
    mode: cfg.mode,
    bakeDirect: overrides.bakeDirect ?? cfg.bakeDirect,
    bounces: overrides.bounces ?? cfg.bounces,
    samples: overrides.samples ?? cfg.samples,
    texelsPerUnit: overrides.texelsPerUnit ?? cfg.texelsPerUnit,
    atlasSize: overrides.atlasSize ?? cfg.atlasSize,
    intensity: overrides.intensity ?? cfg.intensity,
    probeSpacing: overrides.probeSpacing ?? cfg.probeSpacing,
    maxRange: cfg.maxRange || LIGHTMAP_RGBM_MAX,
  };
  if (
    overrides.bakeDirect !== undefined ||
    overrides.bounces !== undefined ||
    overrides.samples !== undefined ||
    overrides.texelsPerUnit !== undefined ||
    overrides.atlasSize !== undefined ||
    overrides.intensity !== undefined ||
    overrides.probeSpacing !== undefined
  ) {
    w.insertResource(LightmapGI, nextCfg);
  }

  const assets = w.resource(AssetsResource) as Optional<AssetStore>;
  const hidden = w.resource(RenderHidden);
  const includeAll = overrides.includeAllStatic === true;

  const meshCache = new Map<AssetHandle, Optional<BakedMesh>>();
  const materialCache = new Map<AssetHandle, Optional<Material>>();
  const candidates: Array<{
    readonly entity: Entity;
    readonly meshHandle: AssetHandle;
    readonly matHandle: AssetHandle;
    readonly world: Tuple<number, 12>;
    readonly castShadow: boolean;
    readonly receiveLightmap: boolean;
    readonly scale: number;
  }> = [];
  for (const arch of w.archetypes) {
    if (!arch.has(MeshRenderer)) continue;
    if (!includeAll && !arch.has(LightmapStatic)) continue;
    for (const chunk of arch.chunks) {
      for (let i = 0; i < chunk.length; i++) {
        const e = chunk.entities[i] as Entity;
        const vis = w.get(e, InheritedVisibility);
        if (vis && !drawn(vis, hidden, e)) continue;
        const mr = w.get(e, MeshRenderer);
        if (!mr || mr.mesh === 0) continue;
        const ls = w.get(e, LightmapStatic);
        const ov = w.get(e, MaterialOverrides);
        let firstMat = mr.material;
        if (ov && firstMat !== 0) {
          const idx = ov.from.indexOf(firstMat);
          if (idx >= 0 && (ov.to[idx] ?? 0) !== 0) firstMat = ov.to[idx] as AssetHandle;
        } else if (ov && (ov.to[0] ?? 0) !== 0) {
          firstMat = ov.to[0] as AssetHandle;
        }
        candidates.push({
          entity: e,
          meshHandle: mr.mesh,
          matHandle: firstMat,
          world: volumeMatrixOf(w, e),
          castShadow: ls ? ls.castShadow : true,
          receiveLightmap: ls ? ls.receiveLightmap : true,
          scale: ls ? ls.scale : 1,
        });
      }
    }
  }

  const instances: LightmapBakeInstance[] = [];
  for (const c of candidates) {
    const mesh = await resolveBakedMesh(assets, c.meshHandle, meshCache);
    if (!mesh) continue;
    const { albedo, emissive } = await readMaterialColors(
      assets,
      c.matHandle,
      mesh.sections[0]?.material,
      materialCache,
    );
    instances.push({
      id: c.entity,
      mesh,
      world: c.world,
      albedo,
      emissive,
      castShadow: c.castShadow,
      receiveLightmap: c.receiveLightmap,
      scale: c.scale,
    });
  }

  const directionalLights: LightmapDirectionalLight[] = [];
  const pointLights: LightmapPointLight[] = [];
  const spotLights: LightmapSpotLight[] = [];

  for (const arch of w.archetypes) {
    if (arch.has(DirectionalLight)) {
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) {
          const e = chunk.entities[i] as Entity;
          const vis = w.get(e, InheritedVisibility);
          if (vis && !drawn(vis, hidden, e)) continue;
          const dl = w.get(e, DirectionalLight);
          if (!dl || dl.intensity <= 0) continue;
          const m = volumeMatrixOf(w, e);
          directionalLights.push({
            direction: normalize3(m[2], m[6], m[10], [0, 1, 0]),
            color: [
              dl.color[0] * dl.intensity,
              dl.color[1] * dl.intensity,
              dl.color[2] * dl.intensity,
            ],
            castShadows: dl.castShadows,
          });
        }
      }
    }
    if (arch.has(PointLight)) {
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) {
          const e = chunk.entities[i] as Entity;
          const vis = w.get(e, InheritedVisibility);
          if (vis && !drawn(vis, hidden, e)) continue;
          const pl = w.get(e, PointLight);
          if (!pl || pl.intensity <= 0 || pl.range <= 0) continue;
          const m = volumeMatrixOf(w, e);
          pointLights.push({
            position: [m[3], m[7], m[11]],
            color: [
              pl.color[0] * pl.intensity,
              pl.color[1] * pl.intensity,
              pl.color[2] * pl.intensity,
            ],
            range: pl.range,
          });
        }
      }
    }
    if (arch.has(SpotLight)) {
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) {
          const e = chunk.entities[i] as Entity;
          const vis = w.get(e, InheritedVisibility);
          if (vis && !drawn(vis, hidden, e)) continue;
          const sl = w.get(e, SpotLight);
          if (!sl || sl.intensity <= 0 || sl.range <= 0) continue;
          const m = volumeMatrixOf(w, e);
          const inner = Math.min(sl.innerAngle, sl.outerAngle);
          const outer = Math.max(sl.outerAngle, inner + 1e-4);
          spotLights.push({
            position: [m[3], m[7], m[11]],
            direction: normalize3(-m[2], -m[6], -m[10], [0, -1, 0]),
            color: [
              sl.color[0] * sl.intensity,
              sl.color[1] * sl.intensity,
              sl.color[2] * sl.intensity,
            ],
            range: sl.range,
            cosInner: Math.cos(inner),
            cosOuter: Math.cos(outer),
          });
        }
      }
    }
  }

  const extracted = extractLightingFromWorld(w);
  if (directionalLights.length === 0) {
    const sc = extracted.lighting.sunColor;
    if (sc[0] > 0 || sc[1] > 0 || sc[2] > 0) {
      directionalLights.push({
        direction: normalize3(
          extracted.lighting.sunDirection[0],
          extracted.lighting.sunDirection[1],
          extracted.lighting.sunDirection[2],
          [0, 1, 0],
        ),
        color: [sc[0], sc[1], sc[2]],
        castShadows: extracted.castShadows,
      });
    }
  }

  const importanceVolumes: LightmapImportanceRegion[] = [];
  for (const arch of w.archetypes) {
    if (!arch.has(LightmapImportanceVolume) || !arch.has(Volume)) continue;
    for (const chunk of arch.chunks) {
      for (let i = 0; i < chunk.length; i++) {
        const e = chunk.entities[i] as Entity;
        const vol = w.get(e, Volume);
        const iv = w.get(e, LightmapImportanceVolume);
        if (!vol || !iv || !isVolumeEnabled(vol) || isVolumeUnbound(vol)) continue;
        importanceVolumes.push({
          bounds: volumeWorldAabb(volumeMatrixOf(w, e), vol),
          texelScale: iv.texelScale,
          probeSpacing: iv.probeSpacing,
        });
      }
    }
  }

  const result = bakeLightmaps({
    instances,
    directionalLights,
    pointLights,
    spotLights,
    skyColor: extracted.lighting.sky,
    groundColor: extracted.lighting.ground,
    importanceVolumes,
    settings: {
      atlasSize: nextCfg.atlasSize,
      texelsPerUnit: nextCfg.texelsPerUnit,
      samples: nextCfg.samples,
      bounces: nextCfg.bounces,
      bakeDirect: nextCfg.bakeDirect,
      probeSpacing: nextCfg.probeSpacing,
      maxRange: nextCfg.maxRange,
      denoise: overrides.denoise ?? true,
    },
  });

  // Remove stale BakedLightmap components from entities not in the new bake.
  const stale: Entity[] = [];
  for (const arch of w.archetypes) {
    if (!arch.has(BakedLightmap)) continue;
    for (const chunk of arch.chunks) {
      for (let i = 0; i < chunk.length; i++) {
        const e = chunk.entities[i] as Entity;
        if (!result.allocations.has(e)) stale.push(e);
      }
    }
  }
  for (const e of stale) w.remove(e, BakedLightmap);

  const flags = nextCfg.bakeDirect ? BakedLightmapFlag.IncludesDirect : 0;
  for (const [e, alloc] of result.allocations) {
    w.insert(e, BakedLightmap, {
      atlas: alloc.atlas,
      st: [alloc.st[0], alloc.st[1], alloc.st[2], alloc.st[3]],
      intensity: 1,
      flags,
    });
  }

  let store = w.resource(LightmapRuntime);
  if (!store) {
    store = new LightmapRuntimeStore();
    w.insertResource(LightmapRuntime, store);
  }
  store.setBaked(result.atlases, result.probes, result.stats);
  return currentLightmapStats(w);
}

/** Syncs baked lightmap TextureTable handles and dynamic volumetric probe irradiance into `InstancePool`. */
export const extractLightmaps: PlacedSystem = defineSystem({
  id: "icicle.lightmap.extract",
  on: Extract,
  after: ["icicle.meshRenderer.extract"],
  pinned: true,
  params: { w: worldParam() },
  run({ w }) {
    const target = w.resource(MeshExtract);
    const store = w.resource(LightmapRuntime);
    if (!target || !store) return;
    const cfg = w.resource(LightmapGI);
    const active = cfg.enabled && cfg.mode !== "realtime";
    const hybrid = cfg.mode === "hybrid";
    const globalIntensity = Math.max(0, cfg.intensity);
    const probes = active ? store.probes : undefined;
    const { instances } = target;
    let dirty = false;

    for (const arch of w.archetypes) {
      if (!arch.has(MeshRenderer)) continue;
      const hasBaked = arch.has(BakedLightmap);
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) {
          const e = chunk.entities[i] as Entity;
          const slots = instances.slotsOf(e);
          if (!slots) continue;

          if (active && hasBaked) {
            const lm = w.get(e, BakedLightmap);
            const handle = lm ? store.handleOf(lm.atlas) : 0;
            if (lm && handle !== 0) {
              const params = packLightmapParams(
                lm.intensity * globalIntensity,
                false,
                hybrid,
                (lm.flags & BakedLightmapFlag.IncludesDirect) !== 0,
              );
              if (
                instances.writeLightmap(
                  slots.first,
                  slots.count,
                  handle,
                  params,
                  lm.st[0],
                  lm.st[1],
                  lm.st[2],
                  lm.st[3],
                )
              ) {
                dirty = true;
              }
              continue;
            }
          }

          if (probes) {
            const m = volumeMatrixOf(w, e);
            const sample = sampleProbeGrid(probes, [m[3], m[7], m[11]]);
            const params = packLightmapParams(globalIntensity, true, hybrid, false);
            if (
              instances.writeLightmap(
                slots.first,
                slots.count,
                0,
                params,
                sample.irradiance[0],
                sample.irradiance[1],
                sample.irradiance[2],
                1,
              )
            ) {
              dirty = true;
            }
            continue;
          }

          if (instances.writeLightmap(slots.first, slots.count, 0, 0, 0, 0, 0, 0)) {
            dirty = true;
          }
        }
      }
    }

    if (dirty) instances.upload(target.session);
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

const lightmapStatsSchema = schema.object({
  enabled: schema.boolean(),
  mode: schema.enum("baked", "hybrid", "realtime"),
  bakeDirect: schema.boolean(),
  bounces: schema.integer(),
  samples: schema.integer(),
  texelsPerUnit: schema.number(),
  intensity: schema.number(),
  probeSpacing: schema.number(),
  maxRange: schema.number(),
  atlasCount: schema.integer(),
  atlasSize: schema.integer(),
  bakedEntities: schema.integer(),
  probeCount: schema.integer(),
  totalTriangles: schema.integer(),
  bakedTexels: schema.integer(),
  averageIrradiance: schema.number(),
});

const lightmapBakeMethod: MethodOf<"lightmap.bake"> = defineMethod({
  id: "lightmap.bake",
  summary:
    "Deterministically raytraces multi-bounce RGBM Lightmap GI atlases and a 3D volumetric probe grid on the CPU, writes BakedLightmap Components, and uploads pages into existing TexturePages.",
  effect: "write",
  params: schema.object({
    bounces: schema.optional(schema.integer()),
    samples: schema.optional(schema.integer()),
    texelsPerUnit: schema.optional(schema.number()),
    atlasSize: schema.optional(schema.integer()),
    bakeDirect: schema.optional(schema.boolean()),
    intensity: schema.optional(schema.number()),
    probeSpacing: schema.optional(schema.number()),
    denoise: schema.optional(schema.boolean()),
    includeAllStatic: schema.optional(schema.boolean()),
  }),
  result: lightmapStatsSchema,
  handle: (params, app: App) => bakeLightmapsFromWorld(app.world, params),
});

const lightmapStatsMethod: MethodOf<"lightmap.stats"> = defineMethod({
  id: "lightmap.stats",
  summary: "Current Lightmap GI settings, baked atlas counts, probe count and mean irradiance.",
  effect: "read",
  params: schema.empty(),
  result: lightmapStatsSchema,
  handle: (_params, app: App) => currentLightmapStats(app.world),
});

const lightmapClearMethod: MethodOf<"lightmap.clear"> = defineMethod({
  id: "lightmap.clear",
  summary:
    "Removes BakedLightmap Components, clears baked volumetric probes and frees uploaded atlas pages.",
  effect: "write",
  params: schema.empty(),
  result: schema.object({ cleared: schema.boolean(), clearedEntities: schema.integer() }),
  handle: (_params, app: App) => {
    const victims: Entity[] = [];
    for (const arch of app.world.archetypes) {
      if (!arch.has(BakedLightmap)) continue;
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) victims.push(chunk.entities[i] as Entity);
      }
    }
    for (const e of victims) app.world.remove(e, BakedLightmap);
    const hadStore = app.world.resource(LightmapRuntime)?.clear() ?? false;
    return { cleared: hadStore || victims.length > 0, clearedEntities: victims.length };
  },
});

const lightmapSampleProbeMethod: MethodOf<"lightmap.sample_probe"> = defineMethod({
  id: "lightmap.sample_probe",
  summary: "Trilinearly samples the baked 3D volumetric light probe grid at a world-space point.",
  effect: "read",
  params: schema.object({ position: vec3Schema }),
  result: schema.object({
    hasProbes: schema.boolean(),
    insideBounds: schema.boolean(),
    irradiance: vec3Schema,
  }),
  handle: ({ position }, app: App) => {
    const grid = app.world.resource(LightmapRuntime)?.probes;
    if (!grid) {
      return { hasProbes: false, insideBounds: false, irradiance: [0, 0, 0] };
    }
    const s = sampleProbeGrid(grid, position);
    return { hasProbes: true, insideBounds: s.insideBounds, irradiance: s.irradiance };
  },
});

/** Registers baked Lightmap GI (`LightmapGI`, `LightmapStatic`, `BakedLightmap`, `LightmapImportanceVolume`) and `lightmap.*` methods. */
export const LightmapPlugin: Plugin = definePlugin({
  name: "icicle.lightmap",
  requires: [
    TransformPlugin,
    VisibilityPlugin,
    VolumePlugin,
    RenderAssetsPlugin,
    RenderPlugin,
    LightingPlugin,
    MeshRendererPlugin,
  ],
  register: [
    LightmapGI,
    LightmapStatic,
    BakedLightmap,
    LightmapImportanceVolume,
    LightmapRuntime,
    extractLightmaps,
    lightmapBakeMethod,
    lightmapStatsMethod,
    lightmapClearMethod,
    lightmapSampleProbeMethod,
  ],
  async start({ world }) {
    const store = new LightmapRuntimeStore();
    world.insertResource(LightmapRuntime, store);
    const renderer = world.resource(Renderer);
    if (renderer) {
      await renderer.onSession((r) => {
        store.attachRenderer(r);
      });
    }
  },
  dispose({ world }) {
    world.resource(LightmapRuntime)?.dispose();
  },
});
