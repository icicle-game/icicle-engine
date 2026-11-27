import type { Optional } from "@icicle-engine/core/protocol-client";
/** Snapping of Gizmo drags: how far each step goes, and when a drag takes steps. */

/** A drag's steps: meters for a move, degrees for a turn, and a factor for a scale. */
export interface SnapSteps {
  readonly translate: number;
  readonly rotate: number;
  readonly scale: number;
}

export const defaultSnap: SnapSteps = { translate: 1, rotate: 15, scale: 0.1 };

/**
 * The steps a drag snaps to now, or none: snapping `enabled`, flipped while Mod (⌘ on macOS, Ctrl
 * elsewhere) is held; Shift makes the steps finer.
 */
export function activeSnap(
  enabled: boolean,
  steps: SnapSteps,
  e: { readonly ctrlKey: boolean; readonly metaKey: boolean; readonly shiftKey: boolean },
  mac: boolean,
): Optional<SnapSteps> {
  if (enabled === (mac ? e.metaKey : e.ctrlKey)) return undefined;
  // Godot's fine steps.
  return e.shiftKey
    ? { translate: steps.translate / 10, rotate: steps.rotate / 3, scale: steps.scale / 2 }
    : steps;
}

/** `value` to the nearest whole number of `step`s. */
export const snapped = (value: number, step: number): number => Math.round(value / step) * step;
