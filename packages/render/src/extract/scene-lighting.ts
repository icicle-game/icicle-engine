import {
  defineObjectResource,
  type ObjectResource,
  type Optional,
  Time,
  type World,
} from "@icicle-engine/core";

type Rgb = readonly [number, number, number];

/** One sun and a sky/ground hemisphere. */
export interface Lighting {
  /** Toward the sun; normalized when used. */
  readonly sunDirection: Rgb;
  /** Linear RGB, intensity included. */
  readonly sunColor: Rgb;
  /** Linear RGB light arriving from straight up. */
  readonly sky: Rgb;
  /** Linear RGB light arriving from straight down. */
  readonly ground: Rgb;
}

export type SkyMode = "procedural" | "gradient" | "solid";

export interface SkySettings {
  readonly mode: SkyMode;
  readonly zenithColor: Rgb;
  readonly horizonColor: Rgb;
  readonly groundColor: Rgb;
  readonly sunDiscSize: number;
  readonly sunDiscIntensity: number;
  readonly ambientIntensity: number;
}

export type TonemapOperator = "pbrNeutral" | "aces" | "agx" | "reinhard" | "none";
export type FogMode = "none" | "linear" | "exp2";

export interface PostProcessSettings {
  readonly tonemap: TonemapOperator;
  readonly exposure: number;
  readonly bloomEnabled: boolean;
  readonly bloomThreshold: number;
  readonly bloomIntensity: number;
  readonly bloomKnee: number;
  readonly fogMode: FogMode;
  readonly fogColor: Rgb;
  readonly fogStart: number;
  readonly fogEnd: number;
  readonly fogDensity: number;
  readonly vignetteIntensity: number;
  readonly vignetteSmoothness: number;
}

/** Minimum valid `LightBuffer` (16-byte header + 1 zeroed 64-byte `GpuLight` = 80 bytes). */
export const EMPTY_LIGHTS_BUFFER: ArrayBuffer = new ArrayBuffer(80);

export const defaultLighting: Lighting = {
  sunDirection: [0.4, 1, 0.3],
  sunColor: [3, 3, 3],
  sky: [0.3, 0.35, 0.4],
  ground: [0.1, 0.08, 0.06],
};

/**
 * The light the App's Meshes, particles and GI probes are drawn under: `defaultLighting` until a
 * game inserts its own. It outlives the GPU Session and is never in a World Hash or a Scene.
 */
export const SceneLighting: ObjectResource<Lighting> = defineObjectResource<Lighting>(
  "icicle.SceneLighting",
  { state: false },
);

/** Extracted dynamic lights, sky, and post-process state populated each Step by LightingPlugin. */
export interface ExtractedLightingData {
  readonly lighting: Lighting;
  /** True when at least one DirectionalLight or SkyEnvironment entity overrides SceneLighting. */
  readonly overridesLighting: boolean;
  readonly lights: ArrayBuffer;
  readonly lightCount: number;
  readonly castShadows: boolean;
  readonly shadowDistance?: Optional<number>;
  readonly sky?: Optional<SkySettings>;
  readonly postProcess?: Optional<PostProcessSettings>;
}

export const ExtractedLighting: ObjectResource<ExtractedLightingData> =
  defineObjectResource<ExtractedLightingData>("icicle.ExtractedLighting", { state: false });

/** What Render Features read anew each frame they record. */
export interface FrameInputs {
  readonly lighting: Lighting;
  /** Seconds summed over every Step's dt; what `icicle::frame::time()` returns. */
  readonly time: number;
  /** Packed dynamic light storage buffer (`LightBuffer`), or undefined when none extracted. */
  readonly lights?: Optional<ArrayBuffer>;
  /** Whether the primary sun casts shadows; defaults to true when omitted. */
  readonly castShadows?: Optional<boolean>;
  /** Override for primary sun shadow cascade distance in meters. */
  readonly shadowDistance?: Optional<number>;
  /** Active SkyEnvironment settings when an entity in the scene carries one. */
  readonly sky?: Optional<SkySettings>;
  /** Active PostProcess settings when an entity in the scene carries one. */
  readonly postProcess?: Optional<PostProcessSettings>;
}

/** The App's current SceneLighting (or extracted ECS lights), sky, post-process and elapsed Time. */
export function frameInputs(world: World): FrameInputs {
  return {
    get lighting() {
      const extracted = world.resource(ExtractedLighting);
      return extracted?.overridesLighting
        ? extracted.lighting
        : (world.resource(SceneLighting) as Lighting);
    },
    get time() {
      return world.resource(Time).elapsed;
    },
    get lights() {
      return world.resource(ExtractedLighting)?.lights;
    },
    get castShadows() {
      return world.resource(ExtractedLighting)?.castShadows;
    },
    get shadowDistance() {
      return world.resource(ExtractedLighting)?.shadowDistance;
    },
    get sky() {
      return world.resource(ExtractedLighting)?.sky;
    },
    get postProcess() {
      return world.resource(ExtractedLighting)?.postProcess;
    },
  };
}
