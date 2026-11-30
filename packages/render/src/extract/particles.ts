import {
  AssetsResource,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  Extract,
  entityRef,
  GlobalTransform,
  IcicleError,
  logger,
  type Nullable,
  type ObjectResource,
  type Optional,
  order,
  PerfCounterKind,
  type Plugin,
  query,
  RedrawRequest,
  read,
  readMessages,
  removed,
  resolveEntity,
  SceneId,
  SystemKind,
  schema,
  Time,
  type World,
  world,
} from "@icicle-engine/core";
import type { RenderFeature } from "@icicle-engine/gpu";
import {
  createParticleRenderer,
  depthCameraFromView,
  type ParticleDrawEntry,
  type ParticleMeshBinding,
  type ParticleRenderer,
} from "../particles/render.ts";
import {
  createParticleSimulator,
  MAX_FORCE_FIELDS,
  type ParticleEmitterHandle,
  type ParticleForceFieldInput,
  type ParticleSimulator,
  type ParticleSubEmitterLink,
} from "../particles/sim.ts";
import { countIntervalSpawns, type VfxEffect, type VfxEmitter } from "../particles/vfx-asset.ts";
import type { ParticleEmitterStats, ParticleSystemStats, ParticlesStats } from "../protocol.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import {
  AssetResidency,
  AssetResidencyPlugin,
  budgetSchema,
  checkConfig,
} from "./asset-residency.ts";
import type { CameraView } from "./camera.ts";
import {
  ParticleEcsPlugin,
  ParticleForceField,
  type ParticleStepCommand,
  ParticleStepState,
  ParticleSystem,
} from "./particles-ecs.ts";
import { defineRenderFeaturesFrom, RenderPlugin } from "./render-plugin.ts";
import { enableFeatureOnPaths, liveRenderer, Renderer } from "./renderer.ts";
import { frameInputs } from "./scene-lighting.ts";
import { RenderViews } from "./views.ts";
import { drawn, InheritedVisibility, RenderHidden } from "./visibility.ts";

interface TrackedSystem {
  effectHandle: number;
  effectGeneration: number;
  effectRef: string;
  resetNonce: number;
  emitterHandles: ParticleEmitterHandle[];
  emitterCapacities: number[];
  spawnedLastStep: number[];
  extraSeqOffsets: number[];
  lastTime: number;
}

/** Render-side Edit Mode preview state (never modifies ECS World or World Hash). */
export interface VfxPreviewState {
  active: boolean;
  entity: Nullable<Entity>;
  time: number;
  lastSimulatedTime: number;
  playing: boolean;
  pendingReset: boolean;
}

/** Render-side GPU particle runtime owned by the active GPU Session. */
export interface ParticleRuntime {
  readonly simulator: ParticleSimulator;
  readonly renderer: ParticleRenderer;
  readonly features: readonly RenderFeature[];
  readonly tracked: Map<Entity, TrackedSystem>;
  /** The effect and its generation that each Entity was warned to have no room for. */
  readonly refused: Map<Entity, string>;
  readonly preview: VfxPreviewState;
  spawnedLastStep: number;
  forceFieldCount: number;
  ready(): Promise<void>;
  destroy(): void;
}

export const ParticleRuntime: ObjectResource<ParticleRuntime> =
  defineObjectResource<ParticleRuntime>("icicle.ParticleRuntime", { state: false });

function fnv1a32(text: string): number {
  let h = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) {
    h = Math.imul(h ^ text.charCodeAt(i), 0x01000193);
  }
  return h >>> 0 || 1;
}

function resolveSeed(world: World, entity: Entity, configuredSeed: number): number {
  if (configuredSeed !== 0) return configuredSeed >>> 0;
  const sid = world.get(entity, SceneId);
  if (typeof sid === "string" && sid.length > 0) return fnv1a32(sid);
  return Math.imul(entity + 1, 2654435761) >>> 0 || 1;
}

function releaseTracked(sim: ParticleSimulator, entry: TrackedSystem): void {
  for (const h of entry.emitterHandles) sim.free(h);
  entry.emitterHandles.length = 0;
  entry.emitterCapacities.length = 0;
  entry.spawnedLastStep.length = 0;
  entry.extraSeqOffsets.length = 0;
}

/** Takes room for every Emitter of `effect`; when the RangeError says there is none, for none of them. */
function allocateForEffect(
  sim: ParticleSimulator,
  effect: VfxEffect,
  effectHandle: number,
  effectGeneration: number,
  effectRef: string,
  resetNonce: number,
): TrackedSystem {
  const emitterHandles: ParticleEmitterHandle[] = [];
  const emitterCapacities: number[] = [];
  const spawnedLastStep: number[] = [];
  const extraSeqOffsets: number[] = [];
  for (const em of effect.emitters) {
    try {
      emitterHandles.push(sim.allocate(em.capacity));
    } catch (error) {
      for (const h of emitterHandles) sim.free(h);
      throw error;
    }
    emitterCapacities.push(em.capacity);
    spawnedLastStep.push(0);
    extraSeqOffsets.push(0);
  }
  return {
    effectHandle,
    effectGeneration,
    effectRef,
    resetNonce,
    emitterHandles,
    emitterCapacities,
    spawnedLastStep,
    extraSeqOffsets,
    lastTime: 0,
  };
}

function sameEmitterTopology(entry: TrackedSystem, effect: VfxEffect): boolean {
  if (entry.emitterCapacities.length !== effect.emitters.length) return false;
  for (let i = 0; i < effect.emitters.length; i++) {
    if (entry.emitterCapacities[i] !== effect.emitters[i]?.capacity) return false;
  }
  return true;
}

function buildSubEmitterLinks(
  effect: VfxEffect,
  handles: readonly ParticleEmitterHandle[],
): readonly (readonly ParticleSubEmitterLink[])[] {
  const bySource: ParticleSubEmitterLink[][] = effect.emitters.map(() => []);
  for (let i = 0; i < effect.emitters.length; i++) {
    const sub = effect.emitters[i]?.spawn.subEmitter;
    if (!sub) continue;
    const childHandle = handles[i];
    if (!childHandle) continue;
    bySource[sub.source]?.push({
      childHandle,
      trigger: sub.trigger,
      count: sub.count,
    });
  }
  return bySource;
}

/** Upper bound of vertices per GeometryPool Cluster (128 triangles * 3 vertices). */
const MAX_CLUSTER_VERTICES = 384;

function resolveMeshBinding(
  world: World,
  residency: Optional<AssetResidency>,
  meshRef: Optional<string>,
): Optional<ParticleMeshBinding> {
  if (!meshRef || !residency) return undefined;
  const assets = world.resource(AssetsResource);
  if (!assets) return undefined;
  const handle = assets.lookup(meshRef);
  const resident = handle === undefined ? undefined : residency.mesh(handle);
  if (!resident || resident.mesh.sections.length === 0) return undefined;
  const firstSec = resident.mesh.sections[0];
  if (!firstSec) return undefined;
  // Draw leaf clusters on single-page meshes, or pinned Page 0 root clusters on streamed meshes.
  let clusterCount = firstSec.leafClusterCount ?? firstSec.clusterCount;
  if (resident.mesh.pageBase !== undefined && resident.mesh.streaming) {
    const firstNonRootSec0 = resident.mesh.streaming.pages.find(
      (p, idx) => idx > 0 && p.section === 0,
    );
    clusterCount = firstNonRootSec0 ? firstNonRootSec0.clusterOffset : firstSec.clusterCount;
  }
  return {
    vertexBase: resident.mesh.vertexBase,
    staticVertexBase: resident.mesh.staticVertexBase,
    firstCluster: firstSec.firstCluster,
    clusterCount: Math.max(1, clusterCount),
  };
}

function resolveTextureHandle(
  world: World,
  residency: Optional<AssetResidency>,
  texRef: Optional<string>,
): number {
  if (!texRef || !residency) return 0;
  const assets = world.resource(AssetsResource);
  if (!assets) return 0;
  const handle = assets.lookup(texRef);
  return handle === undefined ? 0 : residency.textureHandle(handle);
}

function selectPrimary3dView(views: readonly CameraView[]): Optional<CameraView> {
  const is3d = (v: CameraView) =>
    v.path.id === "icicle.forwardPlus" || v.path.id === "icicle.visibilityBuffer";
  return views.find((v) => v.window === "main" && is3d(v)) ?? views.find(is3d);
}

const extractParticles = defineSystem({
  id: "icicle.particles.extract",
  on: Extract,
  params: {
    world: world(),
    removedSystems: readMessages(removed(ParticleSystem)),
    systems: query([read(ParticleSystem), read(GlobalTransform), read(InheritedVisibility)]),
    fields: query([read(ParticleForceField), read(GlobalTransform)]),
    log: logger(),
  },
  run({ world, removedSystems, systems, fields, log }) {
    const runtime = world.resource(ParticleRuntime);
    if (!runtime) return;
    const { simulator, renderer, tracked, refused, preview } = runtime;
    const assets = world.resource(AssetsResource);
    const residency = world.resource(AssetResidency);
    const hidden = world.resource(RenderHidden);
    const stepState = world.resource(ParticleStepState);
    const time = world.resource(Time);

    // Select primary 3D View for previous-frame depth-buffer particle collision.
    const renderViews = world.resource(RenderViews);
    const primary3d = renderViews ? selectPrimary3dView(renderViews.views) : undefined;
    simulator.setDepthHistoryCamera(primary3d ? depthCameraFromView(primary3d) : undefined);

    // Reclaim GPU slots for removed ParticleSystem entities.
    for (const msg of removedSystems) {
      const entry = tracked.get(msg.entity);
      if (entry) {
        releaseTracked(simulator, entry);
        tracked.delete(msg.entity);
      }
      if (preview.entity === msg.entity) {
        preview.active = false;
        preview.entity = null;
      }
    }

    // Consume deterministic Update step commands so Redraws (which skip Update) never replay them.
    const cmdByEntity = new Map<Entity, ParticleStepCommand>();
    if (stepState) {
      for (let i = 0; i < stepState.count; i++) {
        const cmd = stepState.commands[i];
        if (cmd) cmdByEntity.set(cmd.entity, cmd);
      }
      stepState.reset();
    }

    // Collect queued runtime bursts by entity.
    const burstsByEntity = new Map<
      Entity,
      { emitter?: Optional<string | number>; count: number }[]
    >();
    if (stepState) {
      for (const b of stepState.drainBursts()) {
        const list = burstsByEntity.get(b.entity) ?? [];
        list.push({ emitter: b.emitter, count: b.count });
        burstsByEntity.set(b.entity, list);
      }
    }

    // Extract active force fields (up to MAX_FORCE_FIELDS = 64).
    const extractedFields: ParticleForceFieldInput[] = [];
    fields.forEach((ff, gt) => {
      if (ff.enabled === 0 || extractedFields.length >= MAX_FORCE_FIELDS) return;
      const m = gt.matrix;
      const [dx, dy, dz] = ff.direction;
      const wdx = (m[0] as number) * dx + (m[1] as number) * dy + (m[2] as number) * dz;
      const wdy = (m[4] as number) * dx + (m[5] as number) * dy + (m[6] as number) * dz;
      const wdz = (m[8] as number) * dx + (m[9] as number) * dy + (m[10] as number) * dz;
      extractedFields.push({
        kind: ff.kind,
        shape: ff.shape,
        position: [m[3] as number, m[7] as number, m[11] as number],
        direction: [wdx, wdy, wdz],
        halfExtents: [ff.halfExtents[0], ff.halfExtents[1], ff.halfExtents[2]],
        strength: ff.strength,
        radius: ff.radius,
        falloff: ff.falloff,
        frequency: ff.frequency,
      });
    });
    simulator.setForceFields(extractedFields);
    runtime.forceFieldCount = extractedFields.length;

    const aliveEntities = new Set<Entity>();
    const draws: ParticleDrawEntry[] = [];
    let totalSpawned = 0;

    systems.forEach((sys, gt, vis, entity) => {
      aliveEntities.add(entity);
      const effect = assets?.get(sys.effect) as Optional<VfxEffect>;
      if (!effect || effect.emitters.length === 0) {
        const old = tracked.get(entity);
        if (old) {
          releaseTracked(simulator, old);
          tracked.delete(entity);
        }
        return;
      }

      const info = assets?.info(sys.effect);
      const gen = info?.generation ?? 0;
      const ref = info?.ref ?? "";
      let entry = tracked.get(entity);
      let forceReset = false;

      if (entry && (entry.effectHandle !== sys.effect || entry.effectGeneration !== gen)) {
        entry.effectHandle = sys.effect;
        entry.effectGeneration = gen;
        entry.effectRef = ref;
        if (!sameEmitterTopology(entry, effect)) {
          releaseTracked(simulator, entry);
          tracked.delete(entity);
          entry = undefined;
        }
      }
      if (!entry) {
        try {
          entry = allocateForEffect(simulator, effect, sys.effect, gen, ref, sys.resetNonce);
        } catch (error) {
          if (!(error instanceof RangeError)) throw error;
          // Only the GPU has no room: the World is as with it, and every Extract tries again.
          const what = `${sys.effect}@${gen}`;
          if (refused.get(entity) === what) return;
          refused.set(entity, what);
          const reason = error.message;
          const data = { entity, ref, reason };
          log.warn(`Entity ${entity} has no particles of ${ref}: ${reason}`, data);
          return;
        }
        tracked.set(entity, entry);
        refused.delete(entity);
        forceReset = true;
      }

      if (sys.resetNonce !== entry.resetNonce) {
        entry.resetNonce = sys.resetNonce;
        entry.lastTime = 0;
        entry.extraSeqOffsets.fill(0);
        forceReset = true;
      }

      // Determine effective time interval: Play Mode step command vs Edit Mode VfxPreview.
      const cmd = cmdByEntity.get(entity);
      const isPreviewTarget = preview.active && preview.entity === entity;
      let prevTime = sys.time;
      let nextTime = sys.time;
      let dt = 0;
      let stepCount = sys.stepCount;

      if (cmd) {
        prevTime = cmd.prevTime;
        nextTime = cmd.nextTime;
        dt = cmd.dt;
        stepCount = cmd.stepCount;
        entry.lastTime = nextTime;
      } else if (isPreviewTarget) {
        if (preview.pendingReset || preview.time < preview.lastSimulatedTime) {
          forceReset = true;
          preview.pendingReset = false;
          preview.lastSimulatedTime = 0;
        }
        if (preview.playing) {
          preview.time += 1 / 60;
        }
        prevTime = preview.lastSimulatedTime;
        nextTime = preview.time;
        dt = Math.max(0, nextTime - prevTime);
        preview.lastSimulatedTime = nextTime;
        stepCount = Math.max(1, Math.round(nextTime * 60));
      }

      const baseSeed = resolveSeed(world, entity, sys.seed);
      const subLinks = buildSubEmitterLinks(effect, entry.emitterHandles);
      const entityBursts = burstsByEntity.get(entity);
      const isVisible = drawn(vis, hidden, entity);

      for (let i = 0; i < effect.emitters.length; i++) {
        const em = effect.emitters[i] as VfxEmitter;
        const handle = entry.emitterHandles[i] as ParticleEmitterHandle;
        const interval = countIntervalSpawns(em, prevTime, nextTime, sys.loop, sys.emissionScale);
        let extraBurst = 0;
        if (entityBursts) {
          for (const b of entityBursts) {
            if (b.emitter === undefined || b.emitter === i || b.emitter === em.name) {
              extraBurst += Math.max(0, Math.floor(b.count));
            }
          }
        }
        const spawnCount = interval.count + extraBurst;
        const seqBase = interval.spawnSeqBase + (entry.extraSeqOffsets[i] as number);
        entry.extraSeqOffsets[i] = (entry.extraSeqOffsets[i] as number) + extraBurst;
        entry.spawnedLastStep[i] = spawnCount;
        totalSpawned += spawnCount;

        const meshBinding =
          em.render.mode === "mesh"
            ? resolveMeshBinding(world, residency, em.render.mesh)
            : undefined;
        const texHandle = resolveTextureHandle(world, residency, em.render.texture);
        const emitterSeed = (baseSeed ^ Math.imul(i + 1, 0x9e3779b9)) >>> 0;

        simulator.setEmitter(handle, {
          emitter: em,
          world: gt.matrix,
          seed: emitterSeed,
          spawnCount,
          spawnSeqBase: seqBase,
          stepCount,
          dt,
          elapsed: isPreviewTarget ? nextTime : time.elapsed,
          textureHandle: texHandle,
          drawVertexCount: em.render.mode === "mesh" ? MAX_CLUSTER_VERTICES : 6,
          clusterCount: em.render.mode === "mesh" ? (meshBinding?.clusterCount ?? 0) : 1,
          children: subLinks[i],
          reset: forceReset,
        });

        if (isVisible && (em.render.mode !== "mesh" || meshBinding !== undefined)) {
          draws.push({
            handle,
            renderMode: em.render.mode,
            blendMode: em.render.blend,
            sortMode: em.render.sortMode,
            ...(meshBinding ? { mesh: meshBinding } : {}),
          });
        }
      }
    });

    // Clean up any tracked entities that disappeared without a removal message (e.g. despawned).
    for (const [entity, entry] of tracked) {
      if (aliveEntities.has(entity)) continue;
      releaseTracked(simulator, entry);
      tracked.delete(entity);
    }

    for (const entity of refused.keys()) {
      if (!aliveEntities.has(entity)) refused.delete(entity);
    }

    runtime.spawnedLastStep = totalSpawned;
    renderer.setDraws(draws);
  },
});

const particlesStatsMethod = defineMethod({
  id: "particles.stats",
  summary:
    "Active particle systems, emitters, capacity, deterministic last-step spawn count, GPU arena bytes, and force field count. Zero GPU readback by default; pass readback: true for exact GPU live particle counts.",
  effect: "read",
  params: schema.object({
    entity: schema.optional(entityRef),
    readback: schema.optional(schema.boolean()),
  }),
  result: schema.raw<ParticlesStats>({ type: "object" }),
  async handle({ entity: targetRef, readback = false }, app): Promise<ParticlesStats> {
    liveRenderer(app);
    const runtime = app.world.resource(ParticleRuntime);
    if (!runtime) {
      return {
        systems: 0,
        emitters: 0,
        totalCapacity: 0,
        spawnedLastStep: 0,
        gpuBytes: 0,
        forceFields: 0,
        details: [],
      };
    }
    const targetEntity =
      targetRef !== undefined ? resolveEntity(app.world, targetRef, "entity") : undefined;
    const assets = app.world.resource(AssetsResource);
    const details: ParticleSystemStats[] = [];

    for (const [e, entry] of runtime.tracked) {
      if (targetEntity !== undefined && e !== targetEntity) continue;
      const sys = app.world.get(e, ParticleSystem);
      const effect = sys ? (assets?.get(sys.effect) as Optional<VfxEffect>) : undefined;
      if (!sys || !effect) continue;
      const sid = app.world.get(e, SceneId);
      const emitterStats: ParticleEmitterStats[] = [];
      for (let i = 0; i < effect.emitters.length; i++) {
        const em = effect.emitters[i] as VfxEmitter;
        const handle = entry.emitterHandles[i];
        let alive: Optional<number>;
        if (readback && handle) {
          const snap = await runtime.simulator.readCounters(handle);
          alive = snap.alive;
        }
        emitterStats.push({
          name: em.name,
          capacity: em.capacity,
          spawnedLastStep: entry.spawnedLastStep[i] ?? 0,
          ...(alive !== undefined ? { alive } : {}),
          renderMode: em.render.mode,
          collisionMode: em.update.collision.mode,
        });
      }
      details.push({
        entity: e,
        ...(typeof sid === "string" ? { sceneId: sid } : {}),
        effect: entry.effectRef,
        playing: sys.playing !== 0,
        time: sys.time,
        emitters: emitterStats,
      });
    }

    return {
      systems: runtime.tracked.size,
      emitters: runtime.simulator.activeEmitterCount,
      totalCapacity: runtime.simulator.totalAllocatedCapacity,
      spawnedLastStep: runtime.spawnedLastStep,
      gpuBytes: runtime.simulator.gpuBytes,
      forceFields: runtime.forceFieldCount,
      details,
    };
  },
});

const particlesPreviewMethod = defineMethod({
  id: "particles.preview",
  summary:
    "Controls render-side particle preview playback or time scrubbing in Edit Mode without modifying ECS components or World Hash.",
  effect: "control",
  params: schema.object({
    entity: schema.optional(entityRef),
    time: schema.optional(schema.number()),
    playing: schema.optional(schema.boolean()),
    reset: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    active: schema.boolean(),
    entity: schema.union(schema.integer(), schema.literal(null)),
    time: schema.number(),
    playing: schema.boolean(),
  }),
  handle({ entity: ref, time, playing, reset }, app) {
    liveRenderer(app);
    const runtime = app.world.resource(ParticleRuntime);
    if (!runtime) {
      throw new IcicleError("icicle.bad_state", "Particle runtime is not initialized.");
    }
    const { preview } = runtime;
    if (ref !== undefined) {
      const entity = resolveEntity(app.world, ref, "entity");
      if (!app.world.get(entity, ParticleSystem)) {
        throw new IcicleError(
          "icicle.bad_state",
          `Entity ${entity} does not have an icicle.ParticleSystem component.`,
        );
      }
      if (preview.entity !== entity) {
        preview.entity = entity;
        preview.time = 0;
        preview.lastSimulatedTime = 0;
        preview.pendingReset = true;
      }
      preview.active = true;
    } else if (playing === false && time === undefined && !reset) {
      preview.active = false;
      preview.playing = false;
    }
    if (reset) {
      preview.time = 0;
      preview.lastSimulatedTime = 0;
      preview.pendingReset = true;
    }
    if (time !== undefined) {
      preview.time = Math.max(0, time);
      preview.active = preview.entity !== null;
    }
    if (playing !== undefined) {
      preview.playing = playing;
      if (playing && preview.entity !== null) preview.active = true;
    }
    app.world.resource(RedrawRequest)?.request();
    return {
      active: preview.active,
      entity: preview.entity,
      time: preview.time,
      playing: preview.playing,
    };
  },
});

const particlesBurstMethod = defineMethod({
  id: "particles.burst",
  summary:
    "Queues a deterministic burst of particles on a ParticleSystem Entity for the next Step.",
  effect: "write",
  params: schema.object({
    entity: entityRef,
    emitter: schema.optional(schema.union(schema.string(), schema.integer())),
    count: schema.integer(),
  }),
  result: schema.object({ queued: schema.integer() }),
  handle({ entity: ref, emitter, count }, app) {
    const entity = resolveEntity(app.world, ref, "entity");
    if (!app.world.get(entity, ParticleSystem)) {
      throw new IcicleError(
        "icicle.bad_state",
        `Entity ${entity} does not have an icicle.ParticleSystem component.`,
      );
    }
    const stepState = app.world.resource(ParticleStepState);
    if (!stepState) {
      throw new IcicleError("icicle.bad_state", "Particle step buffer is not initialized.");
    }
    const clamped = Math.max(0, Math.floor(count));
    if (clamped > 0) {
      stepState.queueBurst({
        entity,
        ...(emitter !== undefined ? { emitter } : {}),
        count: clamped,
      });
    }
    return { queued: clamped };
  },
});

/** `budget`: the Residency Budget in bytes of the GPU particle arena; none by default. */
export type ParticleConfig = { readonly budget?: number };

const configSchema = schema.object({ budget: schema.optional(budgetSchema) });

/**
 * Full GPU Particle & VFX Plugin: registers `.vfx.toml` asset support, `ParticleSystem` /
 * `ParticleForceField` ECS components, GPU compute simulation & 3D/2D render features,
 * 4 Perf Counters, Inspection Protocol methods (`particles.stats`, `particles.preview`,
 * `particles.burst`), and automatic device-loss rebuild via `Renderer.onSession`.
 */
export const ParticlePlugin: Plugin<ParticleConfig> = definePlugin<ParticleConfig>({
  name: "icicle.particles",
  requires: [RenderPlugin, ParticleEcsPlugin, RenderAssetsPlugin, AssetResidencyPlugin],
  register: [
    ParticleRuntime,
    defineRenderFeaturesFrom(ParticleRuntime, [
      "icicle.particles.simulate",
      "icicle.particles.render",
      "icicle.particles.render2d",
    ]),
    order(SystemKind, "icicle.particles.extract", {
      after: ["icicle.assetResidency", "icicle.views.extract"],
    }),
    extractParticles,
    particlesStatsMethod,
    particlesPreviewMethod,
    particlesBurstMethod,
    PerfCounterKind.define({
      id: "icicle.particles.emitters",
      read: (app) => app.world.resource(ParticleRuntime)?.simulator.activeEmitterCount ?? 0,
    }),
    PerfCounterKind.define({
      id: "icicle.particles.capacity",
      read: (app) => app.world.resource(ParticleRuntime)?.simulator.totalAllocatedCapacity ?? 0,
    }),
    PerfCounterKind.define({
      id: "icicle.particles.spawned",
      read: (app) => app.world.resource(ParticleRuntime)?.spawnedLastStep ?? 0,
    }),
    PerfCounterKind.define({
      id: "icicle.particles.draws",
      read: (app) => app.world.resource(ParticleRuntime)?.renderer.drawsLastFrame ?? 0,
    }),
  ],
  build: (_app, config) => checkConfig("icicle.particles", configSchema, config),
  async start({ world }, { budget }) {
    let current: Optional<ParticleRuntime>;
    const renderer = world.resource(Renderer);
    if (!renderer) return;

    enableFeatureOnPaths(
      renderer,
      ["icicle.forwardPlus", "icicle.visibilityBuffer"],
      "icicle.particles.render",
    );
    enableFeatureOnPaths(renderer, ["icicle.2d"], "icicle.particles.render2d");

    await renderer.onSession(({ session, pages, textures }) => {
      const prevPreview = current?.preview;
      current?.destroy();
      const residency = world.resource(AssetResidency);
      const views = world.resource(RenderViews) as RenderViews;
      const simulator = createParticleSimulator({ session, budget });
      const particleRenderer = createParticleRenderer({
        session,
        simulator,
        pages,
        textures,
        geometry: residency?.geometry,
        views,
        frame: frameInputs(world),
      });

      const runtime: ParticleRuntime = {
        simulator,
        renderer: particleRenderer,
        features: [
          simulator.feature,
          particleRenderer.renderFeature,
          particleRenderer.render2dFeature,
        ],
        tracked: new Map(),
        refused: new Map(),
        preview: prevPreview
          ? { ...prevPreview, lastSimulatedTime: 0, pendingReset: prevPreview.active }
          : {
              active: false,
              entity: null,
              time: 0,
              lastSimulatedTime: 0,
              playing: false,
              pendingReset: false,
            },
        spawnedLastStep: 0,
        forceFieldCount: 0,
        async ready() {
          await Promise.all([simulator.ready(), particleRenderer.ready()]);
        },
        destroy() {
          particleRenderer.destroy();
          simulator.destroy();
        },
      };
      current = runtime;
      world.insertResource(ParticleRuntime, runtime);
    });
  },
});
