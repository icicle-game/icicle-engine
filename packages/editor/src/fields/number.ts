import { InputModifier, type Optional } from "@icicle-engine/core";

/** How a number field reads, steps and limits its value. */
export interface NumberSpec {
  readonly integer?: Optional<boolean>;
  /** The unit shown in the field; `°` makes it an angle. */
  readonly unit?: Optional<string>;
  /** The hard range: nothing goes past it. */
  readonly min?: Optional<number>;
  readonly max?: Optional<number>;
  /** The soft range: a scrub stops at it, typing does not. */
  readonly softMin?: Optional<number>;
  readonly softMax?: Optional<number>;
  readonly step?: Optional<number>;
  /** The decimals it always shows, such as 3 for a chroma (`0.010`); 1 to 3 as needed otherwise. */
  readonly decimals?: Optional<number>;
}

const clamp = (v: number, min: Optional<number>, max: Optional<number>) =>
  Math.min(max ?? Number.POSITIVE_INFINITY, Math.max(min ?? Number.NEGATIVE_INFINITY, v));

/** How far one logical pixel of scrub moves a value that started at `start`, in a field `width` wide. */
export function scrubSpeed(spec: NumberSpec, width: number, start: number): number {
  if (spec.softMin !== undefined && spec.softMax !== undefined) {
    return (spec.softMax - spec.softMin) / Math.max(width, 120);
  }
  if (spec.step !== undefined) return spec.step;
  if (spec.unit === "°") return 1;
  if (spec.integer) return 0.25;
  return 0.01 * Math.max(1, Math.abs(start));
}

/** Shift moves ten times as fast, Ctrl a tenth. */
export function modifierFactor(modifiers: number): number {
  return (modifiers & InputModifier.Shift ? 10 : 1) * (modifiers & InputModifier.Control ? 0.1 : 1);
}

/**
 * The 32-bit float nearest `value`, as the number with the fewest digits that is that float: it
 * stores the same, and a file reads `0.53` rather than `0.5299999713897705`.
 */
export function shortestF32(value: number): number {
  const target = Math.fround(value);
  for (let p = 1; p < 17; p++) {
    const v = Number(target.toPrecision(p));
    if (Math.fround(v) === target) return v;
  }
  return target;
}

/** `value` rounded to the decimals a move of `speed` shows, or the step, kept in the hard range. */
function settle(spec: NumberSpec, value: number, speed: number): number {
  const digits = Math.min(12, Math.max(0, -Math.floor(Math.log10(speed))));
  let v = Number(value.toFixed(digits));
  if (spec.step !== undefined) v = Math.round(v / spec.step) * spec.step;
  if (spec.integer) v = Math.round(v);
  return shortestF32(clamp(v, spec.min, spec.max));
}

/** A scrub's value for what started at `start` once it has moved `delta`, at `speed` a pixel. */
export function scrubValue(spec: NumberSpec, start: number, delta: number, speed: number): number {
  return settle(spec, clamp(start + delta, spec.softMin, spec.softMax), speed);
}

/** A typed value: whole for an integer field, inside the hard range, as a 32-bit float. */
export function typedValue(spec: NumberSpec, value: number): number {
  return shortestF32(clamp(spec.integer ? Math.round(value) : value, spec.min, spec.max));
}

/**
 * One Up or Down step from `value`, by the scrub speed of a field at the 120 px floor.
 * shortcut: keys step as the narrowest field scrubs; pass the field width once keys know it.
 */
export function stepValue(
  spec: NumberSpec,
  value: number,
  direction: 1 | -1,
  modifiers: number,
): number {
  const speed = scrubSpeed(spec, 120, value) * modifierFactor(modifiers);
  return settle(spec, value + direction * speed, speed);
}

/** The value as a field shows it: its fixed decimals, else at most 3 and at least 1 for a float. */
export function formatNumber(value: number, spec: NumberSpec): string {
  if (spec.integer) return String(Math.round(value) || 0);
  if (spec.decimals !== undefined) {
    const fixed = value.toFixed(spec.decimals);
    return Number(fixed) === 0 ? (0).toFixed(spec.decimals) : fixed;
  }
  const fixed = value.toFixed(3);
  if (Number(fixed) === 0) return "0.0";
  return fixed.replace(/0{1,2}$/, "");
}

/** The value as editing starts with it: the shortest text that reads back to the same 32-bit float. */
export function editText(value: number, spec: NumberSpec): string {
  if (spec.integer) return String(Math.round(value) || 0);
  return String(shortestF32(value));
}
