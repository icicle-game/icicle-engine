import { type Field, f32, u32 } from "./component.ts";
import { type Resource, type ResourceValue, resource } from "./resource.ts";

type Numbers<K extends string> = { readonly [P in K]: Field<number> };

/** Written by each Step: its `dt`, the sum of all `dt` so far, and how many Steps ran before it. In fixed update, `dt` is the fixed step. */
export const Time: Resource<Numbers<"dt" | "elapsed" | "frame">> = resource("icicle.Time", 1, {
  dt: f32,
  elapsed: f32,
  frame: u32,
});

/** How fixed update keeps pace: it runs once per `step` of accumulated time, at most `maxSteps` times per Step. */
export const FixedTime: Resource<Numbers<"step" | "accumulator" | "maxSteps">> = resource(
  "icicle.FixedTime",
  1,
  { step: f32, accumulator: f32, maxSteps: u32 },
);

/** The App's seeded random number generator; writing it orders its users one after another. */
export const Rng: Resource<Numbers<"state">> = resource("icicle.Rng", 1, { state: u32 });

/** The next number in [0, 1) from the generator, advancing its state. */
export function random(rng: ResourceValue<typeof Rng>): number {
  // shortcut: mulberry32 has a 2^32 period; switch to a larger-state generator if games need more.
  rng.state = (rng.state + 0x6d2b79f5) >>> 0;
  let t = rng.state;
  t = Math.imul(t ^ (t >>> 15), t | 1);
  t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
  return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
}
