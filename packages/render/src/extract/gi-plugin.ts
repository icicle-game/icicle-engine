import {
  defineMethod,
  definePlugin,
  defineSystem,
  Extract,
  type Optional,
  order,
  type Plugin,
  SystemKind,
  schema,
  Time,
  world,
} from "@icicle-engine/core";
import type { FrameFeature } from "@icicle-engine/gpu";
import { createDdgi, type Ddgi, type GiPreset, giPresets } from "../gi/ddgi.ts";
import { createGlobalSdf, type GlobalSdf } from "../gi/global-sdf.ts";
import type { GiStats } from "../protocol.ts";
import { AssetResidency } from "./asset-residency.ts";
import { ForwardPlus, ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { GiRuntime, GlobalIllumination } from "./gi-resources.ts";
import { MeshExtract } from "./mesh-renderer.ts";
import { defineRenderFeaturesFrom, liveRenderer, Renderer } from "./render-plugin.ts";
import { RenderViews } from "./views.ts";

export { GiRuntime, GlobalIllumination };

function resolveCascadeRadii(preset: GiPreset, override: readonly number[]): number[] {
  const spec = giPresets[preset];
  return spec.cascadeRadii.map((fallback, i) => {
    const v = override[i];
    return typeof v === "number" && v > 0 ? v : fallback;
  });
}

function readMeshSdfStats(residency: Optional<AssetResidency>) {
  const s = residency?.meshSdf?.stats();
  return {
    descriptorsUsed: s?.descriptors.used ?? 0,
    voxelsUsed: s?.voxels.used ?? 0,
    bytesUsed: s?.bytes.used ?? 0,
    bytesCapacity: s?.bytes.capacity ?? 0,
  };
}

function defaultGiStats(
  cfg: GlobalIllumination,
  enabled: boolean,
  frameIndex: number,
  meshSdf: GiStats["meshSdf"],
): GiStats {
  const spec = giPresets[cfg.preset];
  return {
    enabled,
    preset: cfg.preset,
    frameIndex,
    cascadeCount: spec.cascadeCount,
    sdfResolution: spec.sdfResolution,
    cascadeRadii: resolveCascadeRadii(cfg.preset, cfg.cascadeRadii),
    probeDims: [...spec.probeDims],
    totalProbes: spec.probeDims[0] * spec.probeDims[1] * spec.probeDims[2] * spec.cascadeCount,
    raysPerProbe: spec.raysPerProbe,
    meshSdf,
  };
}

const extractGi = defineSystem({
  id: "icicle.gi.extract",
  on: Extract,
  params: { world: world() },
  run({ world }) {
    const runtime = world.resource(GiRuntime);
    if (!runtime) return;
    const cfg = world.resource(GlobalIllumination);
    const wasEnabled = runtime.enabled;
    runtime.enabled = cfg.enabled;
    if (!cfg.enabled) {
      if (wasEnabled) {
        runtime.giFrameIndex = 0;
        runtime.ddgi?.reset();
      }
      return;
    }

    const spec = giPresets[cfg.preset];
    const radii = resolveCascadeRadii(cfg.preset, cfg.cascadeRadii);
    const initialized = runtime.ensureInitialized(cfg.preset, radii);
    if (!initialized) return;
    const { globalSdf, ddgi } = initialized;
    if (!wasEnabled) {
      ddgi.reset();
      runtime.giFrameIndex = 0;
    }
    const presetChanged = ddgi.preset !== cfg.preset;
    globalSdf.reconfigure({
      cascadeCount: spec.cascadeCount,
      resolution: spec.sdfResolution,
      cascadeRadii: radii,
    });
    ddgi.reconfigure(cfg.preset, radii);
    if (presetChanged) {
      runtime.giFrameIndex = 0;
    }

    const views = world.resource(RenderViews);
    const primary = views?.views[0];
    const t = primary?.transform;
    const cameraPos: readonly [number, number, number] = t
      ? [t[3] as number, t[7] as number, t[11] as number]
      : [0, 0, 0];
    let cameraForward: readonly [number, number, number] = [0, 0, 0];
    if (t) {
      const fx = -(t[2] as number);
      const fy = -(t[6] as number);
      const fz = -(t[10] as number);
      const fl = Math.hypot(fx, fy, fz);
      if (fl > 1e-5) cameraForward = [fx / fl, fy / fl, fz / fl];
    }
    const forwardPlus = world.resource(ForwardPlus);
    const lighting = forwardPlus?.lighting ?? {
      sunDirection: [0.4, 1, 0.3],
      sunColor: [3, 3, 3],
      sky: [0.3, 0.35, 0.4],
      ground: [0.1, 0.08, 0.06],
    };
    const frameIndex = runtime.giFrameIndex++;
    // Keep deterministic frame progression independent of wall-clock; Time.frame informs callers.
    void world.resource(Time);
    globalSdf.update({ cameraPos, cameraForward, frameIndex });
    ddgi.update({
      cameraPos,
      cameraForward,
      lighting,
      frameIndex,
      giIntensity: cfg.giIntensity,
      hysteresis: cfg.hysteresis,
      normalBias: cfg.normalBias,
      viewBias: cfg.viewBias,
      bounceIntensity: cfg.bounceIntensity,
      relocationEnabled: cfg.relocationEnabled,
    });
  },
});

const giStatsMethod = defineMethod({
  id: "gi.stats",
  summary:
    "Current real-time Global Illumination state: enabled flag, active preset, Global SDF cascade configuration, DDGI probe cascade dimensions, ray counts and Mesh SDF pool usage.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    enabled: schema.boolean(),
    preset: schema.enum("test", "low", "medium", "high"),
    frameIndex: schema.integer(),
    cascadeCount: schema.integer(),
    sdfResolution: schema.integer(),
    cascadeRadii: schema.array(schema.number()),
    probeDims: schema.array(schema.integer()),
    totalProbes: schema.integer(),
    raysPerProbe: schema.integer(),
    meshSdf: schema.object({
      descriptorsUsed: schema.integer(),
      voxelsUsed: schema.integer(),
      bytesUsed: schema.integer(),
      bytesCapacity: schema.integer(),
    }),
  }),
  handle(_, app): GiStats {
    liveRenderer(app);
    const runtime = app.world.resource(GiRuntime);
    const cfg = app.world.resource(GlobalIllumination);
    const residency = app.world.resource(AssetResidency);
    const meshSdf = readMeshSdfStats(residency);
    if (!runtime) return defaultGiStats(cfg, cfg.enabled, 0, meshSdf);
    return { ...runtime.stats(), meshSdf };
  },
});

/**
 * Registers `icicle.GlobalIllumination`, the frame-scoped `icicle.gi` compute feature
 * (`gi.global_sdf` -> `gi.ddgi_relocate` -> `gi.ddgi_fallback` -> `gi.ddgi_trace` -> `gi.ddgi_update`),
 * and `gi.stats`.
 */
export const GiPlugin: Plugin = definePlugin({
  name: "icicle.gi",
  requires: [ForwardPlusPlugin],
  register: [
    GlobalIllumination,
    GiRuntime,
    defineRenderFeaturesFrom(GiRuntime, ["icicle.gi"]),
    order(SystemKind, "icicle.gi.extract", {
      after: ["icicle.meshRenderer.extract", "icicle.views.extract"],
    }),
    extractGi,
    giStatsMethod,
  ],
  async start({ world }) {
    let current: Optional<GiRuntime>;
    await world.resource(Renderer)?.onSession(({ session, pages, textures }) => {
      current?.destroy();
      const residency = world.resource(AssetResidency);
      const forwardPlus = world.resource(ForwardPlus);
      const extract = world.resource(MeshExtract);

      let globalSdf: Optional<GlobalSdf>;
      let ddgi: Optional<Ddgi>;

      const ensureInitialized = (preset: GiPreset, radii: readonly number[]) => {
        if (!globalSdf || !ddgi) {
          const meshSdf = residency?.meshSdf;
          if (!meshSdf || !forwardPlus || !extract) return undefined;
          const spec = giPresets[preset];
          globalSdf = createGlobalSdf({
            session,
            instances: extract.instances,
            meshSdf,
            materials: forwardPlus.materials,
            pages,
            textures,
            cascadeCount: spec.cascadeCount,
            resolution: spec.sdfResolution,
            cascadeRadii: radii,
          });
          ddgi = createDdgi({ session, preset, cascadeRadii: radii });
        }
        return { globalSdf, ddgi };
      };

      const giFeature: FrameFeature = {
        id: "icicle.gi",
        scope: "frame",
        after: ["icicle.deform.bounds"],
        publishes: [
          "icicle.globalSdf",
          "icicle.globalSurface",
          "icicle.globalSdfUniforms",
          "icicle.ddgiUniforms",
          "icicle.ddgiIrradiance",
          "icicle.ddgiDistance",
          "icicle.ddgiProbes",
        ],
        setup(graph) {
          if (!runtime.enabled || !globalSdf || !ddgi) return;
          const sdfHandles = globalSdf.record(graph, false);
          ddgi.record(graph, sdfHandles, true);
        },
      };

      const runtime: GiRuntime = {
        get globalSdf() {
          return globalSdf;
        },
        get ddgi() {
          return ddgi;
        },
        features: [giFeature],
        enabled: world.resource(GlobalIllumination).enabled,
        giFrameIndex: 0,
        ensureInitialized,
        stats() {
          const cfg = world.resource(GlobalIllumination);
          const meshSdf = readMeshSdfStats(residency);
          if (!globalSdf || !ddgi) {
            return defaultGiStats(cfg, runtime.enabled, runtime.giFrameIndex, meshSdf);
          }
          const d = ddgi.stats();
          return {
            enabled: runtime.enabled,
            preset: d.preset,
            frameIndex: d.frameIndex,
            cascadeCount: d.cascadeCount,
            sdfResolution: globalSdf.resolution,
            cascadeRadii: [...globalSdf.cascadeRadii],
            probeDims: [...d.probeDims],
            totalProbes: d.totalProbes,
            raysPerProbe: d.raysPerProbe,
            meshSdf,
          };
        },
        async ready() {
          if (globalSdf && ddgi) await Promise.all([globalSdf.ready(), ddgi.ready()]);
        },
        destroy() {
          ddgi?.destroy();
          globalSdf?.destroy();
        },
      };
      current = runtime;
      world.insertResource(GiRuntime, runtime);
    });
  },
});
