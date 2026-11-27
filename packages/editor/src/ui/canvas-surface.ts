import type { Optional } from "@icicle-engine/core/protocol-client";
import { type Accessor, createSignal, onSettled } from "solid-js";

/** A cleared canvas's context, and the theme's tokens by name, without their `--`. */
export interface CanvasDraw {
  readonly ctx: CanvasRenderingContext2D;
  readonly token: (name: string) => string;
}

export interface CanvasSurface {
  /** The box's size in CSS px. */
  readonly width: Accessor<number>;
  readonly height: Accessor<number>;
  /** Changes as the theme's colors do. */
  readonly theme: Accessor<number>;
  /** Draws when the next display frame comes, in place of a draw asked for before. */
  later(draw: () => void): void;
  /** The cleared canvas sized `width` by `height` CSS px; none while it is out of the page. */
  begin(width: number, height: number): Optional<CanvasDraw>;
}

/**
 * A canvas drawn at its box's size in the theme's colors, both watched as signals, at the device
 * pixel ratio and in the styles of the window the canvas is in: the Editor's, or a popout's. Call
 * it in a component.
 */
export function canvasSurface(
  box: () => HTMLElement,
  canvas: () => HTMLCanvasElement,
): CanvasSurface {
  const [width, setWidth] = createSignal(0);
  const [height, setHeight] = createSignal(0);
  const [theme, setTheme] = createSignal(0);
  /** Cancels the draw asked for and not yet made. */
  let cancelDraw: Optional<() => void>;
  /** The window the canvas is in now: the Editor's, or a popout's. */
  const win = () => (canvas().isConnected ? canvas().ownerDocument.defaultView : null);
  // Watches the box's size, and the theme's colors: a chosen theme, or the OS's.
  onSettled(() => {
    const doc = box().ownerDocument;
    const resized = new ResizeObserver(() => {
      setWidth(box().clientWidth);
      setHeight(box().clientHeight);
    });
    resized.observe(box());
    const recolor = () => setTheme((n) => n + 1);
    const chosen = new MutationObserver(recolor);
    chosen.observe(doc.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    const scheme = doc.defaultView?.matchMedia("(prefers-color-scheme: light)");
    scheme?.addEventListener("change", recolor);
    return () => {
      cancelDraw?.();
      resized.disconnect();
      chosen.disconnect();
      scheme?.removeEventListener("change", recolor);
    };
  });
  return {
    width,
    height,
    theme,
    later(draw: () => void) {
      cancelDraw?.();
      const view = win();
      const frame = view?.requestAnimationFrame(draw);
      cancelDraw = frame === undefined ? undefined : () => view?.cancelAnimationFrame(frame);
    },
    begin(width: number, height: number) {
      const ctx = canvas().getContext("2d");
      // A hidden panel's canvas is out of the page: it draws once back, at its size then.
      const view = win();
      if (!view || !ctx || width === 0) return undefined;
      const ratio = view.devicePixelRatio || 1;
      canvas().width = Math.round(width * ratio);
      canvas().height = Math.round(height * ratio);
      ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
      ctx.clearRect(0, 0, width, height);
      const style = view.getComputedStyle(canvas());
      const token = (name: string) => style.getPropertyValue(`--${name}`).trim();
      return { ctx, token };
    },
  };
}
