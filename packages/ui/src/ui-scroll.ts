import type { Optional } from "@icicle-engine/core";
import type { LayoutStyle } from "./layout.ts";

/**
 * A scroll container's position, kept in the state store: it heads from `from` to `to` with
 * exponential damping that covers 95% of the way in `t95` ms after `t0` (at once when 0).
 */
export interface UiScrollState {
  readonly from: readonly [number, number];
  readonly to: readonly [number, number];
  readonly t0: number;
  readonly t95: number;
}

/** The position at `now`, a closed form of time so every frame rate agrees. */
export function scrollAt(state: Optional<UiScrollState>, now: number): readonly [number, number] {
  if (!state) return [0, 0];
  if (state.t95 <= 0) return state.to;
  const k = Math.exp((-3 * Math.max(0, now - state.t0)) / state.t95);
  const [fx, fy] = state.from;
  const [tx, ty] = state.to;
  const x = tx + (fx - tx) * k;
  const y = ty + (fy - ty) * k;
  // Within a hundredth of a pixel it has arrived.
  return Math.abs(x - tx) < 0.01 && Math.abs(y - ty) < 0.01 ? state.to : [x, y];
}

interface ScrollBox {
  readonly width: number;
  readonly height: number;
  readonly scrollWidth: number;
  readonly scrollHeight: number;
  readonly node: { readonly style?: Optional<LayoutStyle> };
}

/** How far the box scrolls on each axis; 0 on an axis it does not scroll along. */
export function scrollRange(box: ScrollBox): readonly [number, number] {
  const style = box.node.style;
  if (style?.overflow !== "scroll") return [0, 0];
  const axis = style.scrollAxis ?? "y";
  return [
    axis === "y" ? 0 : Math.max(0, box.scrollWidth - box.width),
    axis === "x" ? 0 : Math.max(0, box.scrollHeight - box.height),
  ];
}

/** Overlay scrollbar metrics in logical pixels and ms. */
export const SCROLLBAR = {
  /** The strip along the edge that takes the pointer (`size.scrollbar`). */
  hit: 8,
  thumb: 4,
  hoverThumb: 6,
  /** Room left at each end of the track. */
  inset: 2,
  minThumb: 20,
  /** How long it stays after the last scroll or the pointer leaving. */
  linger: 1000,
} as const;

interface PlacedBox extends ScrollBox {
  readonly x: number;
  readonly y: number;
}

/**
 * The thumb of `box`'s bar along `axis` (0 is x, 1 is y) at scroll position `pos`, `width` thick:
 * its rect and how far it travels; undefined when the box does not scroll that way.
 */
export function scrollThumb(
  box: PlacedBox,
  axis: 0 | 1,
  pos: number,
  width: number,
): Optional<{ readonly rect: readonly [number, number, number, number]; readonly travel: number }> {
  const range = scrollRange(box);
  const own = range[axis];
  if (own <= 0) return undefined;
  // Both bars leave the corner free.
  const corner = range[axis === 1 ? 0 : 1] > 0 ? SCROLLBAR.hit : 0;
  const view = axis === 1 ? box.height : box.width;
  const content = axis === 1 ? box.scrollHeight : box.scrollWidth;
  const track = Math.max(0, view - 2 * SCROLLBAR.inset - corner);
  const length = Math.min(track, Math.max(SCROLLBAR.minThumb, (track * view) / content));
  const travel = track - length;
  const along = (axis === 1 ? box.y : box.x) + SCROLLBAR.inset + (travel * pos) / own;
  const across =
    (axis === 1 ? box.x + box.width : box.y + box.height) - (SCROLLBAR.hit + width) / 2;
  return {
    rect: axis === 1 ? [across, along, width, length] : [along, across, length, width],
    travel,
  };
}

/** Whether `(x, y)` is on the strip along `box`'s edge where its bar along `axis` takes the pointer. */
export function onScrollbar(box: PlacedBox, axis: 0 | 1, x: number, y: number): boolean {
  if (scrollRange(box)[axis] <= 0) return false;
  const inBox = x >= box.x && x < box.x + box.width && y >= box.y && y < box.y + box.height;
  return (
    inBox &&
    (axis === 1 ? x >= box.x + box.width - SCROLLBAR.hit : y >= box.y + box.height - SCROLLBAR.hit)
  );
}

export function clampScroll(box: ScrollBox, x: number, y: number): readonly [number, number] {
  const [mx, my] = scrollRange(box);
  return [Math.max(0, Math.min(mx, x)), Math.max(0, Math.min(my, y))];
}
