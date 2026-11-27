/**
 * The Game view: the panel that shows the Play App's `main` Window, apart from the viewport. It
 * never picks; with the focus in it, only global commands take keys.
 */
import type { InspectionClient, Optional } from "@icicle-engine/core/protocol-client";
import { createEffect, onCleanup, untrack } from "solid-js";

/**
 * The element that holds the Play App's `main` canvas. Neither Solid nor the Dock ever makes it
 * again: the Game view panel only shows it, and a canvas the Host has handed to an App cannot be
 * made again.
 */
export function gameView(doc: Document): HTMLDivElement {
  const element = doc.createElement("div");
  element.className = "icicle-game";
  return element;
}

/** "free", an aspect ratio "<w>:<h>", or a fixed resolution "<w>x<h>". */
export type GameSize = "free" | `${number}:${number}` | `${number}x${number}`;
/** Fitted to the panel, or rendered pixels to device pixels at 50%, 100% or 200%. */
export type GameScale = "fit" | "0.5" | "1" | "2";
/** How the Game view sizes the Play App's `main` Window and shows it. */
export interface GameSettings {
  readonly size: GameSize;
  /** For a fixed resolution alone. */
  readonly scale: GameScale;
}

export const defaultGameSettings: GameSettings = { size: "free", scale: "fit" };

export const gameSizes: readonly GameSize[] = [
  "free",
  "16:9",
  "16:10",
  "4:3",
  "9:16",
  "1280x720",
  "1920x1080",
  "2560x1440",
  "3840x2160",
  "1080x1920",
];

export const gameScales: readonly GameScale[] = ["fit", "0.5", "1", "2"];

/** The two numbers of an aspect ratio or fixed resolution, and which of them it is. */
export function sizeParts(size: GameSize): {
  kind: "free" | "aspect" | "fixed";
  w: number;
  h: number;
} {
  const match = /^(\d+)([:x])(\d+)$/.exec(size);
  if (!match) return { kind: "free", w: 0, h: 0 };
  return { kind: match[2] === ":" ? "aspect" : "fixed", w: Number(match[1]), h: Number(match[3]) };
}

/**
 * What the Game view shows in a panel whose content is `panel` CSS px at `dpr`: the Window's
 * render size in device pixels, the canvas's CSS size, and how many device pixels it shows per
 * hundred rendered pixels across.
 */
export function gameFrame(
  panel: { width: number; height: number },
  dpr: number,
  settings: GameSettings,
): { render: [number, number]; css: [number, number]; percent: number } {
  const { kind, w, h } = sizeParts(settings.size);
  const device = (css: [number, number]) => css.map((v) => Math.round(v * dpr)) as [number, number];
  /** The largest w:h box in the panel. */
  const fitted = (): [number, number] =>
    panel.width / w <= panel.height / h
      ? [panel.width, (h * panel.width) / w]
      : [(w * panel.height) / h, panel.height];
  if (kind === "free") {
    const css: [number, number] = [panel.width, panel.height];
    return { render: device(css), css, percent: 100 };
  }
  if (kind === "aspect") {
    const css = fitted().map(Math.floor) as [number, number];
    return { render: device(css), css, percent: 100 };
  }
  const scale = Number(settings.scale);
  const css: [number, number] =
    settings.scale === "fit" ? fitted() : [(w * scale) / dpr, (h * scale) / dpr];
  return { render: [w, h], css, percent: Math.round(((css[0] * dpr) / w) * 100) };
}

/**
 * Keeps the Play App's `main` Window and its `canvas` in `host` sized by `settings`: the canvas's
 * CSS size at once and always, the Window's render size where it changes, 100 ms after the panel
 * or the settings last changed; `percent` hears the scale Fit comes to. Call it under a reactive owner:
 * what it watches stops with that owner.
 */
export function fitGame(
  client: Pick<InspectionClient, "call">,
  host: HTMLElement,
  canvas: HTMLCanvasElement,
  settings: () => GameSettings,
  report: (error: Error) => void,
  percent: (value: number) => void,
): void {
  let fitting: Optional<ReturnType<typeof setTimeout>>;
  let sent: Optional<string>;
  // The host's own window, which a panel moved out to a window of its own would change.
  const win = host.ownerDocument.defaultView as typeof globalThis;
  const fit = (send = true) => {
    const frame = gameFrame(
      { width: host.clientWidth, height: host.clientHeight },
      win.devicePixelRatio,
      settings(),
    );
    canvas.style.width = `${frame.css[0]}px`;
    canvas.style.height = `${frame.css[1]}px`;
    if (!send) return;
    percent(frame.percent);
    const [width, height] = frame.render;
    if (width < 1 || height < 1 || sent === `${width}x${height}`) return;
    sent = `${width}x${height}`;
    client.call("render.set_window_size", { window: "main", width, height }).catch((e: Error) => {
      sent = undefined;
      report(e);
    });
  };
  const later = () => {
    clearTimeout(fitting);
    fitting = setTimeout(() => fit(), 100);
  };
  // The canvas's CSS size at once: its default size would show for the moment until then. Untracked,
  // and without `percent`: fitGame is started inside a computation, which must neither come to depend
  // on the settings nor write a state.
  untrack(() => fit(false));
  const resizes = new win.ResizeObserver(later);
  resizes.observe(host);
  createEffect(settings, { effect: later, error: (e) => report(e as Error) });
  onCleanup(() => {
    clearTimeout(fitting);
    resizes.disconnect();
  });
}
