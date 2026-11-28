import {
  createField,
  defineObjectResource,
  defineResource,
  enumOf,
  type Field,
  f32,
  type ObjectResource,
  type Optional,
  type Resource,
  type ResourceValue,
  type Tuple,
  vec4f,
} from "@icicle-engine/core";
import type { FrameFeature } from "@icicle-engine/gpu";
import type { Ddgi, GiPreset } from "../gi/ddgi.ts";
import type { GlobalSdf } from "../gi/global-sdf.ts";
import type { GiStats } from "../protocol.ts";

const boolField = (fallback: boolean): Field<boolean> =>
  createField<boolean>({
    size: 4,
    align: 4,
    json: { type: "boolean", default: fallback },
    read: (words, at) => words.u32[at] !== 0,
    write: (words, at, value) => {
      words.u32[at] = value ? 1 : 0;
    },
  }).default(fallback);

/**
 * Scene-serializable Global Illumination settings Resource (`icicle.GlobalIllumination`).
 * Defaults to `enabled: false` so non-GI scenes pay zero compute overhead.
 */
export const GlobalIllumination: Resource<{
  readonly enabled: Field<boolean>;
  readonly preset: Field<GiPreset>;
  readonly giIntensity: Field<number>;
  readonly hysteresis: Field<number>;
  readonly normalBias: Field<number>;
  readonly viewBias: Field<number>;
  readonly bounceIntensity: Field<number>;
  readonly relocationEnabled: Field<boolean>;
  readonly cascadeRadii: Field<Tuple<number, 4>>;
  readonly debugProbeRadius: Field<number>;
}> = defineResource("icicle.GlobalIllumination", {
  enabled: boolField(false),
  preset: enumOf("medium", "test", "low", "high"),
  giIntensity: f32.default(1.0).bounds({ min: 0, max: 16 }),
  hysteresis: f32.default(0.95).bounds({ min: 0, max: 0.99 }),
  normalBias: f32.default(0.04).bounds({ min: 0, max: 2 }),
  viewBias: f32.default(0.1).bounds({ min: 0, max: 2 }),
  bounceIntensity: f32.default(0.85).bounds({ min: 0, max: 2 }),
  relocationEnabled: boolField(true),
  /** Per-cascade half-extents in meters; 0 entries fall back to the active preset's radii. */
  cascadeRadii: vec4f.default([0, 0, 0, 0]),
  debugProbeRadius: f32.default(0.15).bounds({ min: 0.01, max: 2 }),
});
export type GlobalIllumination = ResourceValue<typeof GlobalIllumination>;

/** Live GPU Global SDF + DDGI runtime owned by `GiPlugin` for the active GPU Session. */
export interface GiRuntime {
  readonly globalSdf: Optional<GlobalSdf>;
  readonly ddgi: Optional<Ddgi>;
  readonly features: readonly FrameFeature[];
  enabled: boolean;
  /** Number of GI frames dispatched since enabling or resetting. */
  giFrameIndex: number;
  /** Lazily creates the Global SDF and DDGI GPU resources when GI is enabled. */
  ensureInitialized(
    preset: GiPreset,
    cascadeRadii: readonly number[],
  ): Optional<{
    readonly globalSdf: GlobalSdf;
    readonly ddgi: Ddgi;
  }>;
  stats(): GiStats;
  ready(): Promise<void>;
  destroy(): void;
}

export const GiRuntime: ObjectResource<GiRuntime> = defineObjectResource<GiRuntime>(
  "icicle.GiRuntime",
  { state: false },
);
