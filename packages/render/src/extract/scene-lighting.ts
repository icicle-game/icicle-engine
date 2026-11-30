import { defineObjectResource, type ObjectResource, Time, type World } from "@icicle-engine/core";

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

/** What Render Features read anew each frame they record. */
export interface FrameInputs {
  readonly lighting: Lighting;
  /** Seconds summed over every Step's dt; what `icicle::frame::time()` returns. */
  readonly time: number;
}

/** The App's current SceneLighting and elapsed Time. */
export function frameInputs(world: World): FrameInputs {
  return {
    get lighting() {
      return world.resource(SceneLighting) as Lighting;
    },
    get time() {
      return world.resource(Time).elapsed;
    },
  };
}
