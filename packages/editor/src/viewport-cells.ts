/**
 * The viewport panel's cells, each a Viewport: one Window of the Edit App, with its own editor
 * camera, camera preset and View Mode. The viewport commands act on the focused cell. During Play
 * the panel shows one Viewport instead, the Play App's `viewport` Window, through the focused
 * cell's camera preset and View Mode.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import { defaultViewportLayout, shownCells, type ViewportLayout } from "./layout.ts";
import { type State, state } from "./state.ts";
import type { ViewMode, ViewportControl } from "./viewport.ts";

/** The Edit App's Window that cell `i` shows. */
export const cellWindow = (i: number): string => (i === 0 ? "main" : `viewport-${i + 1}`);

export const cellIndexes = [0, 1, 2, 3] as const;

export interface ViewportCells {
  /**
   * Holds the cells and the other Apps' canvases. Neither Solid nor the Dock ever makes it again:
   * the viewport panel only shows it, and a canvas the Host has handed to an App cannot be made again.
   */
  readonly element: HTMLDivElement;
  readonly layout: State<ViewportLayout>;
  readonly viewModes: readonly State<ViewMode>[];
  /** Each cell's control, once its Window is set up. */
  readonly controls: Optional<ViewportControl>[];
  /** The control of the Play App's `viewport` Window, once set up. */
  play: Optional<ViewportControl>;
  /** The focused cell's View Mode. */
  readonly viewMode: State<ViewMode>;
  /** The control the viewport commands act on: the focused cell's, the Play App's while it shows. */
  control(): Optional<ViewportControl>;
  /**
   * A new canvas, sized to where it shows, for the Host to give the App `appId` as Window `window`:
   * the Edit App's in its cell, another App's `viewport` over the whole viewport and its `main` in
   * the Game view; none for any other.
   */
  canvas(appId: string, window: string): Optional<HTMLCanvasElement>;
  /** Labels the cells, in cell order; the labels show while the viewport is split. */
  label(texts: readonly string[]): void;
  /** The canvas in cell `i`, once its Window has one. */
  canvasOf(i: number): Optional<HTMLCanvasElement>;
  /**
   * Shows the canvases of the App `shown`, none when no App is: the cells the layout shows, all
   * hidden while another App's canvas shows instead.
   */
  show(shown: Optional<string>): void;
}

/** The cells, with the Game view's canvas in `game`. */
export function viewportCells(doc: Document, game: HTMLElement): ViewportCells {
  const layout = state(defaultViewportLayout);
  const element = doc.createElement("div");
  element.className = "frames";
  const cells = cellIndexes.map((i) => {
    const cell = doc.createElement("div");
    cell.className = "cell";
    cell.dataset.cell = String(i);
    cell.dataset.window = cellWindow(i);
    const label = doc.createElement("span");
    label.className = "cell-label";
    // Drawn over the scene, which is no lighter in the light theme.
    label.dataset.onScene = "";
    cell.append(label);
    element.append(cell);
    return cell;
  });
  const focus = (e: Event) => {
    const i = cells.indexOf((e.target as Element).closest?.(".cell") as HTMLDivElement);
    if (i >= 0 && i !== layout.get().focused) layout.set({ ...layout.get(), focused: i });
  };
  element.addEventListener("pointerdown", focus, { capture: true });
  element.addEventListener("focusin", focus);
  const viewModes = cellIndexes.map(() => state<ViewMode>("lit"));
  const focused = () => layout.get().focused;
  const controls: Optional<ViewportControl>[] = [];
  const canvasOf = (i: number) => cells[i]?.querySelector("canvas") ?? undefined;
  /** The App `show` last showed. */
  let shownApp: Optional<string>;
  const canvases = () => [
    ...element.querySelectorAll<HTMLCanvasElement>("canvas[data-app]"),
    ...game.querySelectorAll<HTMLCanvasElement>("canvas[data-app]"),
  ];
  const api: ViewportCells = {
    element,
    layout,
    viewModes,
    controls,
    play: undefined,
    viewMode: {
      get: () => (viewModes[focused()] as State<ViewMode>).get(),
      set: (mode) => viewModes[focused()]?.set(mode),
    },
    control: () => (shownApp === undefined || shownApp === "edit" ? controls[focused()] : api.play),
    canvas(appId, window) {
      const parent =
        appId === "edit"
          ? cells.find((c) => c.dataset.window === window)
          : window === "viewport"
            ? element
            : window === "main" && game;
      if (!parent) return undefined;
      // Left by an earlier App of that appId, now gone.
      for (const old of canvases()) {
        if (old.dataset.app === appId && old.dataset.window === window) old.remove();
      }
      const canvas = doc.createElement("canvas");
      canvas.dataset.app = appId;
      canvas.dataset.window = window;
      canvas.hidden = appId !== shownApp;
      // The Game's keys go to it, not to the Editor.
      if (parent === game) canvas.tabIndex = 0;
      const dpr = doc.defaultView?.devicePixelRatio ?? 1;
      // The Window's first size; a hidden cell's is made right once it shows.
      canvas.width = Math.max(1, Math.round(parent.clientWidth * dpr));
      canvas.height = Math.max(1, Math.round(parent.clientHeight * dpr));
      parent.append(canvas);
      return canvas;
    },
    canvasOf,
    label(texts) {
      cells.forEach((cell, i) => {
        (cell.querySelector(".cell-label") as HTMLElement).textContent = texts[i] ?? "";
      });
    },
    show(shown) {
      shownApp = shown;
      const { split } = layout.get();
      // The cells keep their places while no App shows, so a canvas made then has its cell's size.
      const visible = shown === undefined || shown === "edit" ? shownCells(layout.get()) : [];
      element.dataset.split = String(split);
      cells.forEach((cell, i) => {
        cell.hidden = !visible.includes(i);
        if (split > 1 && i === focused()) cell.dataset.focused = "";
        else delete cell.dataset.focused;
      });
      for (const canvas of canvases()) canvas.hidden = canvas.dataset.app !== shown;
    },
  };
  return api;
}
