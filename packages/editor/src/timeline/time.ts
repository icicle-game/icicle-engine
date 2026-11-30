/**
 * Frames a second the Timeline counts and snaps to.
 *
 * shortcut: one rate for every clip, as clips record none; read it from the clip once they do.
 */
export const FPS = 30;

/** What part of the time axis the Timeline shows: the second at x 0 and pixels per second. */
export interface TimeView {
  readonly start: number;
  readonly scale: number;
}

/** The pixels per second the zoom stays within. */
const SCALE = [4, 20_000] as const;
/** Whole frames a ruler tick may step by. */
const STEPS = [1, 2, 5, 10, 15, 30, 60, 150, 300, 600, 1500, 3000, 6000];
const MINOR_PX = 8;
const MAJOR_PX = 48;

export const timeToX = (view: TimeView, time: number): number => (time - view.start) * view.scale;

export const xToTime = (view: TimeView, x: number): number => view.start + x / view.scale;

/** `time` on the nearest frame, never before 0. */
export const snap = (time: number, fps: number = FPS): number =>
  Math.max(0, Math.round(time * fps)) / fps;

/** The view scaled by `factor` about x, which keeps showing the same time. */
export function zoomAt(view: TimeView, x: number, factor: number): TimeView {
  const scale = Math.min(SCALE[1], Math.max(SCALE[0], view.scale * factor));
  return { start: xToTime(view, x) - x / scale, scale };
}

/** The view that shows 0 to `duration` seconds across `width` pixels, 16 px in from each side. */
export function frameAll(duration: number, width: number): TimeView {
  const margin = 16;
  const scale = Math.min(
    SCALE[1],
    Math.max(SCALE[0], (width - 2 * margin) / Math.max(duration, 1 / FPS)),
  );
  return { start: -margin / scale, scale };
}

/** The ruler's ticks across `width` pixels: the frame each is on, and whether it is labelled. */
export function rulerTicks(
  view: TimeView,
  width: number,
  fps: number = FPS,
): { readonly frame: number; readonly major: boolean }[] {
  const framePx = view.scale / fps;
  const minor = STEPS.find((s) => s * framePx >= MINOR_PX) ?? (STEPS.at(-1) as number);
  const major =
    STEPS.find((s) => s % minor === 0 && s * framePx >= MAJOR_PX) ?? (STEPS.at(-1) as number);
  const first = Math.max(0, Math.ceil((view.start * fps) / minor) * minor);
  const ticks: { frame: number; major: boolean }[] = [];
  for (let frame = first; timeToX(view, frame / fps) <= width; frame += minor) {
    ticks.push({ frame, major: frame % major === 0 });
  }
  return ticks;
}
