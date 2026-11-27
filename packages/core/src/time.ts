import { f32, u32 } from "./component.ts";
import { defineResource, type ResourceOf, type ResourceValue } from "./resource.ts";

export interface Time {
  dt: number;
  elapsed: number;
  frame: number;
}

/** Written by each Step: its `dt`, the sum of all `dt` so far, and how many Steps ran before it. In fixed update, `dt` is the fixed step. */
export const Time: ResourceOf<Time> = defineResource("icicle.Time", {
  dt: f32,
  elapsed: f32,
  frame: u32,
});

export interface FixedTime {
  step: number;
  accumulator: number;
  maxSteps: number;
}

/** How fixed update keeps pace: it runs once per `step` of accumulated time, at most `maxSteps` times per Step. */
export const FixedTime: ResourceOf<FixedTime> = defineResource("icicle.FixedTime", {
  step: f32,
  accumulator: f32,
  maxSteps: u32,
});

export interface Rng {
  state: number;
}

/** The App's seeded random number generator; writing it orders its users one after another. */
export const Rng: ResourceOf<Rng> = defineResource("icicle.Rng", { state: u32 });

/** The next number in [0, 1) from the generator, advancing its state. */
export function random(rng: ResourceValue<typeof Rng>): number {
  // shortcut: mulberry32 has a 2^32 period; switch to a larger-state generator if games need more.
  rng.state = (rng.state + 0x6d2b79f5) >>> 0;
  let t = rng.state;
  t = Math.imul(t ^ (t >>> 15), t | 1);
  t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
  return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
}
