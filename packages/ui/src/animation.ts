import type { Optional } from "@icicle-engine/core";
import { fromOklab, toOklab } from "./tokens/color.ts";
import { type CubicBezier, type MotionTokens, motionTokens } from "./tokens/scale.ts";
import type { UiColor, UiStateStore } from "./ui-tree.ts";

/** Longest step a frame advances, so a stalled or hidden window does not jump. */
const MAX_DT = 1 / 15;

/** Fraction of the remaining distance exponential damping at `lambda` per second covers in `dt`. */
function dampFactor(lambda: number, dt: number): number {
  return lambda === Number.POSITIVE_INFINITY || dt === Number.POSITIVE_INFINITY
    ? 1
    : 1 - Math.exp(-lambda * dt);
}

/** A spring by perceived duration and bounce in `[0, 1)`, as SwiftUI and Flutter give it; 0 is critically damped. */
export interface UiSpring {
  readonly durationMs: number;
  readonly bounce: number;
}

/**
 * The exact state of a unit-mass spring `dt` seconds on from displacement `x` (from its target)
 * and velocity `v`, so it moves the same at any frame rate.
 */
function stepSpring(
  { durationMs, bounce }: UiSpring,
  x: number,
  v: number,
  dt: number,
): readonly [x: number, v: number] {
  if (durationMs <= 0 || dt === Number.POSITIVE_INFINITY) return [0, 0];
  const omega = (2 * Math.PI) / (durationMs / 1000);
  const zeta = 1 - Math.min(Math.max(bounce, 0), 0.99);
  if (zeta === 1) {
    const e = Math.exp(-omega * dt);
    const b = v + omega * x;
    return [(x + b * dt) * e, (v - omega * b * dt) * e];
  }
  const wd = omega * Math.sqrt(1 - zeta * zeta);
  const e = Math.exp(-zeta * omega * dt);
  const cos = Math.cos(wd * dt);
  const sin = Math.sin(wd * dt);
  return [
    e * (x * cos + ((v + zeta * omega * x) / wd) * sin),
    e * (v * cos - ((omega * omega * x + zeta * omega * v) / wd) * sin),
  ];
}

interface Damped {
  frame: number;
  value: number;
}

type Lab = readonly [l: number, a: number, b: number, alpha: number];

interface DampedColor {
  frame: number;
  /** Undefined while the color is unset. */
  lab: Optional<Lab>;
  color: Optional<UiColor>;
}

/** A color step smaller than this, half an 8-bit level, is not visible. */
const COLOR_EPSILON = 0.5 / 255;

/** The value of a CSS `cubic-bezier` easing at `x` in `[0, 1]`. */
function ease(curve: CubicBezier, x: number): number {
  return solveBezier(curve, 0, x);
}

/** Where `ease` reaches `y`; `curve` must rise monotonically, as `ease.in` and `ease.out` do. */
function unease(curve: CubicBezier, y: number): number {
  return solveBezier(curve, 1, y);
}

/** Bisects the curve parameter at which coordinate `axis` (0 x, 1 y) is `at` and returns the other. */
function solveBezier(curve: CubicBezier, axis: 0 | 1, at: number): number {
  const p = (u: number, a: number, b: number) =>
    3 * (1 - u) * (1 - u) * u * a + 3 * (1 - u) * u * u * b + u * u * u;
  if (at <= 0) return 0;
  if (at >= 1) return 1;
  let lo = 0;
  let hi = 1;
  for (let i = 0; i < 32; i++) {
    const mid = (lo + hi) / 2;
    if (p(mid, curve[axis] as number, curve[axis + 2] as number) < at) lo = mid;
    else hi = mid;
  }
  const u = (lo + hi) / 2;
  return p(u, curve[1 - axis] as number, curve[3 - axis] as number);
}

interface Presence {
  frame: number;
  /** The fraction shown, eased. */
  value: number;
  open: boolean;
}

interface Sprung {
  frame: number;
  value: number;
  velocity: number;
}

/**
 * Animation state per node id and property, kept in a Surface's `UiStateStore` so it lives and
 * goes with the id. A frame starts with `beginFrame`; each channel advances at most once a frame.
 */
export class UiAnimationStore {
  /** The durations and damping the tree's transitions use. */
  tokens: MotionTokens = motionTokens(false);
  readonly #state: UiStateStore;
  #frame = 0;
  #time: Optional<number>;
  #dt = 0;
  #unsettled = false;
  #snap = false;
  readonly #onExited: Optional<(id: string) => void>;

  /** `onExited` hears each presence that finished leaving, so its owner can rebuild without it. */
  constructor(state: UiStateStore, onExited?: (id: string) => void) {
    this.#state = state;
    this.#onExited = onExited;
  }

  /**
   * Starts a frame at `time` seconds. Time spent with nothing animating is not animation time,
   * so the frame after rest advances nothing; without a time every channel jumps to its target.
   */
  beginFrame(time?: Optional<number>): void {
    const last = this.#time;
    this.#dt =
      time === undefined || this.#snap
        ? Number.POSITIVE_INFINITY
        : last === undefined || !this.#unsettled
          ? 0
          : Math.min(MAX_DT, Math.max(0, time - last));
    this.#time = time;
    this.#frame++;
    this.#unsettled = false;
    this.#snap = false;
  }

  /** Lands every channel on its target at the next frame, as a Theme, Density or scale change wants. */
  snapAll(): void {
    this.#snap = true;
  }

  /** Whether a channel stepped this frame has not reached its target, so another frame is due. */
  get active(): boolean {
    return this.#unsettled;
  }

  /** `id`'s `prop` damped toward `target`; it is at rest once within `epsilon`. */
  damp(
    id: string,
    prop: string,
    target: number,
    lambda: number,
    epsilon: number = 0.5 / 255,
  ): number {
    const slot = `motion:${prop}`;
    let ch = this.#state.get<Damped>(id, slot);
    if (!ch) {
      ch = { frame: this.#frame, value: target };
      this.#state.set(id, slot, ch);
      return target;
    }
    if (ch.frame === this.#frame) return ch.value;
    ch.frame = this.#frame;
    ch.value += (target - ch.value) * dampFactor(lambda, this.#dt);
    if (Math.abs(target - ch.value) < epsilon) ch.value = target;
    else this.#unsettled = true;
    return ch.value;
  }

  /**
   * `id`'s color `prop` damped toward `target` through Oklab. A color that appears or goes keeps
   * its hue and fades its alpha from or to 0; undefined while unset.
   */
  dampColor(
    id: string,
    prop: string,
    target: Optional<UiColor>,
    lambda: number,
  ): Optional<UiColor> {
    const slot = `motion:${prop}`;
    let ch = this.#state.get<DampedColor>(id, slot);
    if (!ch) {
      ch = { frame: this.#frame, lab: target && toOklab(target), color: target };
      this.#state.set(id, slot, ch);
      return target;
    }
    if (ch.frame === this.#frame) return ch.color;
    ch.frame = this.#frame;
    let from = ch.color;
    // At rest on the target: nothing to convert.
    if (from && target && from.every((c, i) => c === target[i])) return from;
    if (!from) {
      if (!target) return undefined;
      from = [target[0], target[1], target[2], 0];
      ch.lab = toOklab(from);
    }
    const to: UiColor = target ?? [from[0], from[1], from[2], 0];
    const goal = toOklab(to);
    const lab = ch.lab as Lab;
    const k = dampFactor(lambda, this.#dt);
    const color =
      k === 0
        ? from
        : fromOklab(
            lab[0] + (goal[0] - lab[0]) * k,
            lab[1] + (goal[1] - lab[1]) * k,
            lab[2] + (goal[2] - lab[2]) * k,
            lab[3] + (goal[3] - lab[3]) * k,
          );
    if (color.every((c, i) => Math.abs(c - (to[i] as number)) < COLOR_EPSILON)) {
      ch.lab = target && goal;
      ch.color = target;
    } else {
      ch.lab = toOklab(color);
      ch.color = color;
      this.#unsettled = true;
    }
    return ch.color;
  }

  /**
   * Whether `id` is shown and the eased fraction of it shown: entering over `motion.enter` while
   * `open`, leaving over `motion.exit` once not, from wherever it is. It stays mounted until it has
   * left; `open` undefined keeps its direction, entering when it has none.
   */
  presence(id: string, open?: boolean): { readonly mounted: boolean; readonly value: number } {
    const slot = "motion:presence";
    let ch = this.#state.get<Presence>(id, slot);
    if (!ch) {
      if (open === false) return { mounted: false, value: 0 };
      ch = { frame: -1, value: 0, open: true };
      this.#state.set(id, slot, ch);
    }
    if (open !== undefined) ch.open = open;
    if (ch.frame !== this.#frame) {
      ch.frame = this.#frame;
      const was = ch.value;
      if (!ch.open && was === 0) {
        this.#state.delete(id, slot);
        return { mounted: false, value: 0 };
      }
      const { durationMs, ease: curve } = ch.open ? this.tokens.enter : this.tokens.exit;
      const step = durationMs <= 0 ? 1 : (this.#dt * 1000) / durationMs;
      // Leaving runs the exit curve from 0 while the shown fraction falls from 1.
      ch.value = ch.open
        ? ease(curve, unease(curve, was) + step)
        : 1 - ease(curve, unease(curve, 1 - was) + step);
      if (ch.value !== (ch.open ? 1 : 0)) this.#unsettled = true;
      else if (!ch.open && was > 0) {
        // One more frame, for the rebuild that drops it.
        this.#unsettled = true;
        this.#onExited?.(id);
      }
    }
    return { mounted: true, value: ch.value };
  }

  /** Shows `id` as a presence that has already entered, as a tooltip that replaces another does. */
  show(id: string): void {
    this.#state.set<Presence>(id, "motion:presence", { frame: this.#frame, value: 1, open: true });
  }

  /** Whether `id` is closed and still mounted while it leaves. */
  leaving(id: string): boolean {
    return this.#state.get<Presence>(id, "motion:presence")?.open === false;
  }

  /**
   * `id`'s `prop` sprung toward `target`, keeping its velocity when the target moves; it is at
   * rest once within `epsilon` and moving less than `epsilon` a 60 Hz frame.
   */
  spring(id: string, prop: string, target: number, spring: UiSpring, epsilon = 0.01): number {
    const slot = `motion:${prop}`;
    let ch = this.#state.get<Sprung>(id, slot);
    if (!ch) {
      ch = { frame: this.#frame, value: target, velocity: 0 };
      this.#state.set(id, slot, ch);
      return target;
    }
    if (ch.frame === this.#frame) return ch.value;
    ch.frame = this.#frame;
    const [x, v] = stepSpring(spring, ch.value - target, ch.velocity, this.#dt);
    if (Math.abs(x) < epsilon && Math.abs(v) < epsilon * 60) {
      ch.value = target;
      ch.velocity = 0;
    } else {
      ch.value = target + x;
      ch.velocity = v;
      this.#unsettled = true;
    }
    return ch.value;
  }
}
