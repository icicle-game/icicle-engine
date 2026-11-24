/** The Dock's popout windows as the Electron main process sees them; no Electron here, for tests. */

/** Where the Dock's popped-out panel groups open their windows, on the Editor page's dev server. */
export const popoutPath = "/__icicle/editor/popout.html";

/** A rectangle in screen coordinates, as Electron gives a window's bounds or a display's work area. */
export interface Rect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

/** What `setWindowOpenHandler` answers the Editor page at `editor` opening `url`: its popout page alone. */
export function popoutOpen(
  url: string,
  editor: URL,
):
  | { action: "deny" }
  | {
      action: "allow";
      overrideBrowserWindowOptions: { minWidth: number; minHeight: number; title: string };
    } {
  const target = URL.canParse(url) ? new URL(url) : undefined;
  if (target?.origin !== editor.origin || target.pathname !== popoutPath) {
    return { action: "deny" };
  }
  return {
    action: "allow",
    overrideBrowserWindowOptions: { minWidth: 320, minHeight: 200, title: "icicle editor" },
  };
}

/** The smallest piece of a window a display must show for it to count as on screen. */
const shown = 64;

const overlap = (a: Rect, b: Rect) => ({
  width: Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x),
  height: Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y),
});

/**
 * Where a popout window at `bounds` goes: where it is while some work area shows enough of it,
 * else the middle of the work area that holds the most of the main window, as after a display is
 * gone.
 */
export function onScreen(bounds: Rect, workAreas: readonly Rect[], main: Rect): Rect {
  const visible = workAreas.some((area) => {
    const o = overlap(bounds, area);
    return o.width >= shown && o.height >= shown;
  });
  if (visible) return bounds;
  const area = (r: Rect) => {
    const o = overlap(main, r);
    return Math.max(0, o.width) * Math.max(0, o.height);
  };
  const home = workAreas.reduce((best, r) => (area(r) > area(best) ? r : best));
  return {
    x: Math.round(home.x + (home.width - bounds.width) / 2),
    y: Math.round(home.y + (home.height - bounds.height) / 2),
    width: bounds.width,
    height: bounds.height,
  };
}
