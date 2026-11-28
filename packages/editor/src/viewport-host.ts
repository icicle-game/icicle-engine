/**
 * Owns the Viewport cells, Game View host element, overlay state and the full multi-Window
 * lifecycle for both the Edit App and the Play App.
 */
import { IcicleError, type Optional } from "@icicle-engine/core/protocol-client";
import { createEffect, createMemo, untrack } from "solid-js";
import type { AppSessions, Session } from "./app-sessions.ts";
import type { DroppedAsset } from "./drag.ts";
import { presetCamera } from "./editor-camera.ts";
import { presetTitles } from "./editor-commands.ts";
import { fitGame, type GameSettings, gameView } from "./game-view.ts";
import type { GizmoAxes, GizmoMode } from "./gizmo.ts";
import { m } from "./i18n/i18n.ts";
import { defaultViewportLayout, shownCells, type ViewportLayout } from "./layout.ts";
import { activeSnap } from "./snap.ts";
import { type State, state } from "./state.ts";
import type { ViewportSettings } from "./user-settings.ts";
import {
  controlViewport,
  defaultViewportUpscaling,
  fitWindow,
  showSelection,
  type ViewMode,
  type ViewportControl,
  type ViewportUpscaling,
  viewModeTitles,
} from "./viewport.ts";
import { pollStats, type ViewportStats } from "./viewport-stats.ts";

/** The Edit App's Window that cell `i` shows. */
const cellWindow = (i: number): string => (i === 0 ? "main" : `viewport-${i + 1}`);
const cellIndexes = [0, 1, 2, 3] as const;

export type ViewportState =
  | { readonly kind: "opening" }
  | { readonly kind: "failed"; readonly message: string }
  /** The App shown was listed once and is gone, as when an agent disposed of it. */
  | { readonly kind: "gone" }
  | { readonly kind: "edit" }
  | { readonly kind: "play"; readonly status: "running" | "paused" };

export interface ViewportError {
  readonly appId: string;
  readonly message: string;
  /** Optional nonce distinguishing repeat occurrences of the same error after dismissal. */
  readonly id?: Optional<number>;
}

export interface ViewportHostDeps {
  readonly apps: Pick<AppSessions, "apps" | "shown" | "session" | "edit" | "addWindow">;
  readonly settings: Pick<ViewportSettings, "snap" | "steps" | "grid">;
  readonly gameSettings: () => GameSettings;
  readonly panelShown: (panel: "viewport" | "game") => boolean;
  readonly openError: () => Optional<string>;
  readonly mac: boolean;
  readonly report: (error: Error) => void;
}

export interface ViewportHost {
  /**
   * Holds the Edit cells and any other App's `viewport` canvas. Created once: the viewport panel
   * only mounts it, because a canvas handed to the Host cannot be recreated.
   */
  readonly viewportElement: HTMLDivElement;
  /**
   * Holds the Play App's `main` canvas. Created once: the Game View panel only mounts it, because
   * a canvas handed to the Host cannot be recreated.
   */
  readonly gameElement: HTMLDivElement;
  /**
   * A new canvas, sized to where it shows, for the Host to give the App `appId` as Window `window`:
   * the Edit App's in its cell, another App's `viewport` over the whole viewport and its `main` in
   * the Game View; none for any other.
   */
  canvas(appId: string, window: string): Optional<HTMLCanvasElement>;
  readonly layout: State<ViewportLayout>;
  /** The focused cell's View Mode. */
  readonly viewMode: State<ViewMode>;
  /** The focused cell's Upscaling backend and quality preset. */
  readonly upscaling: State<ViewportUpscaling>;
  readonly axes: State<GizmoAxes>;
  readonly gizmo: State<GizmoMode>;
  readonly stats: State<boolean>;
  /** Whether the active Viewport's control is set up. */
  ready(): boolean;
  /** Points the active Viewport's editor camera at the Active Entity. */
  focusSelection(): Promise<void>;
  /** Drops `asset` at the middle of the active Viewport. */
  place(asset: DroppedAsset): Promise<void>;
  /** The scale the Game View's Fit comes to, in percent. */
  gamePercent(): number;
  /** What the viewport shows, from opening progress and the Host's Apps. */
  overlayState(): ViewportState;
  /** The shown App's last error, none where it has none. */
  overlayError(): Optional<ViewportError>;
  /** The shown App's statistics while they are on. */
  shownStats(): Optional<ViewportStats>;
  /**
   * Attaches the reactive multi-Window lifecycle for Edit and Play Apps. Call under a reactive
   * owner: all Window controls, ResizeObservers, stats polling and Highlight sync stop with it.
   */
  attach(): void;
}

export function createViewportHost(doc: Document, deps: ViewportHostDeps): ViewportHost {
  const layout = state(defaultViewportLayout);
  const viewModes = cellIndexes.map(() => state<ViewMode>("lit"));
  const upscalings = cellIndexes.map(() => state<ViewportUpscaling>(defaultViewportUpscaling));
  const axes = state<GizmoAxes>("world");
  const gizmo = state<GizmoMode>("translate");
  const stats = state(false);
  const gamePercent = state(100);
  const shownStats = state<Optional<ViewportStats>>(undefined);
  const upscalingError = state<Optional<ViewportError>>(undefined);
  let upscalingErrorSeq = 0;
  const upscalingHandlers = (appId: string, cellIndex: () => number) => ({
    onUpscalingApplied: () => {
      if (deps.apps.shown() === appId) upscalingError.set(undefined);
    },
    onUpscalingError: (previous: ViewportUpscaling, err: Error) => {
      upscalings[cellIndex()]?.set(previous);
      if (deps.apps.shown() === appId) {
        upscalingError.set({ appId, message: err.message, id: ++upscalingErrorSeq });
        deps.report(err);
      }
    },
  });

  const viewportElement = doc.createElement("div");
  viewportElement.className = "frames";
  const gameElement = gameView(doc);

  const labels: HTMLSpanElement[] = [];
  const cells = cellIndexes.map((i) => {
    const cell = doc.createElement("div");
    cell.className = "cell";
    cell.dataset.cell = String(i);
    cell.dataset.window = cellWindow(i);
    const label = doc.createElement("span");
    label.className = "cell-label";
    // Drawn over the scene, which is no lighter in the light theme.
    label.dataset.onScene = "";
    labels.push(label);
    cell.append(label);
    viewportElement.append(cell);
    return cell;
  });

  const focus = (e: Event) => {
    const i = cells.indexOf((e.target as Element).closest?.(".cell") as HTMLDivElement);
    if (i >= 0 && i !== layout.get().focused) layout.set({ ...layout.get(), focused: i });
  };
  viewportElement.addEventListener("pointerdown", focus, { capture: true });
  viewportElement.addEventListener("focusin", focus);

  // The Host replaces a taken canvas in place with a clone on dispose or rebuild, so always query the live DOM.
  const allCanvases = (): HTMLCanvasElement[] => [
    ...viewportElement.querySelectorAll<HTMLCanvasElement>("canvas[data-app]"),
    ...gameElement.querySelectorAll<HTMLCanvasElement>("canvas[data-app]"),
  ];
  const canvasesOf = (appId: string, window: string): HTMLCanvasElement[] =>
    allCanvases().filter((c) => c.dataset.app === appId && c.dataset.window === window);
  const canvasOf = (appId: string, window: string): Optional<HTMLCanvasElement> =>
    canvasesOf(appId, window)[0];
  const focused = () => layout.get().focused;
  const listedShown = (): Optional<string> => {
    const shown = deps.apps.shown();
    return deps.apps.apps().some((a) => a.appId === shown) ? shown : undefined;
  };
  const error = (e: unknown) => deps.report(e as Error);
  /** Whether the Edit App has been listed yet: once it is, its leaving the list means it is gone. */
  const listed = state(false);
  let cellControls: readonly (() => Optional<ViewportControl>)[] = [];
  let playControl: Optional<() => Optional<ViewportControl>>;
  const activeControl = (): Optional<ViewportControl> =>
    deps.apps.shown() === "edit" ? cellControls[focused()]?.() : playControl?.();

  return {
    viewportElement,
    gameElement,
    layout,
    axes,
    gizmo,
    stats,
    viewMode: {
      get: () => (viewModes[focused()] as State<ViewMode>).get(),
      set: (mode) => viewModes[focused()]?.set(mode),
    },
    upscaling: {
      get: () => (upscalings[focused()] as State<ViewportUpscaling>).get(),
      set: (next) => upscalings[focused()]?.set(next),
    },
    canvas(appId, window) {
      const parent =
        appId === "edit"
          ? cells.find((c) => c.dataset.window === window)
          : window === "viewport"
            ? viewportElement
            : window === "main" && gameElement;
      if (!parent) return undefined;
      for (const old of canvasesOf(appId, window)) old.remove();
      const canvas = doc.createElement("canvas");
      canvas.dataset.app = appId;
      canvas.dataset.window = window;
      canvas.hidden = appId !== untrack(listedShown);
      // The Game's keys go to it, not to the Editor.
      if (parent === gameElement) canvas.tabIndex = 0;
      const dpr = doc.defaultView?.devicePixelRatio ?? 1;
      // The Window's first size; a hidden cell's is made right once it shows.
      canvas.width = Math.max(1, Math.round(parent.clientWidth * dpr));
      canvas.height = Math.max(1, Math.round(parent.clientHeight * dpr));
      parent.append(canvas);
      return canvas;
    },
    ready: () => activeControl() !== undefined,
    async focusSelection() {
      await activeControl()?.focusSelection();
    },
    async place(asset) {
      await activeControl()?.place(asset);
    },
    gamePercent: gamePercent.get,
    overlayState() {
      const list = deps.apps.apps();
      const app = list.find((a) => a.appId === deps.apps.shown());
      if (app) return app.mode === "play" ? { kind: "play", status: app.status } : { kind: "edit" };
      const failed = deps.openError();
      if (failed !== undefined) return { kind: "failed", message: failed };
      return { kind: listed.get() ? "gone" : "opening" };
    },
    overlayError() {
      const shown = deps.apps.shown();
      const upscaleErr = upscalingError.get();
      if (upscaleErr && upscaleErr.appId === shown) return upscaleErr;
      const message = deps.apps.apps().find((a) => a.appId === shown)?.lastError;
      return message === undefined ? undefined : { appId: shown, message };
    },
    shownStats: shownStats.get,
    attach() {
      const edit = createMemo(deps.apps.edit);
      const session = createMemo(deps.apps.session);
      /** The Edit App's Session each cell's Window was last added in; `main` it always has. */
      const added = cellIndexes.map(() => state<Optional<Session>>(undefined));
      const adding: Optional<Session>[] = [];

      createEffect(() => [deps.apps.apps(), deps.apps.shown(), layout.get()] as const, {
        effect: ([apps, shown, currentLayout]) => {
          if (apps.some((a) => a.appId === "edit")) listed.set(true);
          const active = apps.some((a) => a.appId === shown) ? shown : undefined;
          const { split, focused: focusedCell } = currentLayout;
          // Cells keep their places while no App shows, so a canvas made then has its cell's size.
          const visible =
            active === undefined || active === "edit" ? shownCells(currentLayout) : [];
          viewportElement.dataset.split = String(split);
          cells.forEach((cell, i) => {
            cell.hidden = !visible.includes(i);
            if (split > 1 && i === focusedCell) cell.dataset.focused = "";
            else delete cell.dataset.focused;
          });
          for (const canvas of allCanvases()) canvas.hidden = canvas.dataset.app !== active;
        },
        error,
      });

      // A cell's Window, added once it first shows and kept, disabled while the cell is hidden, for
      // as long as the Edit App lasts; a rebuild carries it over, and adding it again does nothing.
      createEffect(
        () => {
          const session = edit();
          return session && deps.apps.shown() === "edit"
            ? { session, shown: shownCells(layout.get()) }
            : undefined;
        },
        {
          effect: (cellsShown) => {
            if (!cellsShown) return;
            const { session, shown } = cellsShown;
            for (const i of shown) {
              if (i === 0 || added[i]?.get() === session || adding[i] === session) continue;
              adding[i] = session;
              deps.apps.addWindow("edit", cellWindow(i)).then(
                () => {
                  if (adding[i] === session) adding[i] = undefined;
                  if (untrack(edit) === session) added[i]?.set(session);
                },
                (e) => {
                  if (adding[i] === session) adding[i] = undefined;
                  // A rebuild still under way after the retries: its new Session adds the Window.
                  if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) deps.report(e);
                },
              );
            }
          },
          error,
        },
      );

      createMemo(() => {
        const session = edit();
        if (session) showSelection(session);
      });

      // Each cell's Viewport, set up again on each build of the Edit App: the old App took its
      // render-side state (editor camera, Gizmo, Window size) with it, and its canvas is a new copy.
      // What a build's Viewport watches stops when the next one is set up.
      const controls: (() => Optional<ViewportControl>)[] = [];
      cellControls = controls;
      for (const i of cellIndexes) {
        let previous: Optional<ViewportControl>;
        controls[i] = createMemo<Optional<ViewportControl>>(() => {
          const session = edit();
          if (!session || (i > 0 && added[i]?.get() !== session)) return undefined;
          const window = cellWindow(i);
          const canvas = canvasOf("edit", window);
          if (!canvas) return undefined;
          const preset = () => layout.get().presets[i] ?? "perspective";
          // A new cell starts at the first one's pivot, through its own preset.
          const first = untrack(() => controls[0]?.())?.looking();
          const carried = previous?.camera() ?? (first && presetCamera(first, untrack(preset)));
          const control = controlViewport(session, canvas, {
            window,
            axes: axes.get,
            mode: gizmo.get,
            preset,
            viewMode: () => viewModes[i]?.get() ?? "lit",
            upscaling: () => upscalings[i]?.get() ?? defaultViewportUpscaling,
            ...upscalingHandlers("edit", () => i),
            snap: (keys) => activeSnap(deps.settings.snap(), deps.settings.steps(), keys, deps.mac),
            grid: deps.settings.grid,
            carried,
            perspective: previous?.perspective(),
            mac: deps.mac,
          });
          previous = control;
          fitWindow(session.client, canvas, window, deps.report, control.resized);
          return control;
        });
      }

      createEffect(
        () =>
          cellIndexes.map((i) =>
            m().viewport.cellLabel({
              camera: presetTitles[layout.get().presets[i] ?? "perspective"](m()),
              mode: viewModeTitles[viewModes[i]?.get() ?? "lit"](m()),
            }),
          ),
        {
          effect: (texts) => {
            labels.forEach((label, i) => {
              label.textContent = texts[i] ?? "";
            });
          },
          error,
        },
      );

      // A Window renders only while its cell and the viewport panel show.
      createEffect(
        () => {
          const session = edit();
          if (!session) return;
          const shown = shownCells(layout.get());
          const panel = deps.panelShown("viewport");
          const windows = cellIndexes
            .filter((i) => i === 0 || added[i]?.get() === session)
            .map((i) => ({ window: cellWindow(i), enabled: panel && shown.includes(i) }));
          return { session, windows };
        },
        {
          effect: (enabled) => {
            for (const params of enabled?.windows ?? []) {
              enabled?.session.client.call("render.set_enabled", params).catch(deps.report);
            }
          },
          error,
        },
      );

      // The statistics follow the App shown: a new Session, as Play starts or the App rebuilds,
      // stops the old polling and starts anew.
      createEffect(() => (stats.get() ? session() : undefined), {
        effect: (s) => {
          shownStats.set(s && {});
          return s && pollStats(s.client, shownStats.set);
        },
        error,
      });

      // During Play the Game View shows the Play App's `main` Window, and the viewport its
      // `viewport` Window through an editor camera.
      const playSession = createMemo(() =>
        deps.apps.shown() === "play" ? deps.apps.session() : undefined,
      );
      /** The Play App's Session its `viewport` Window was last added in. */
      const playAdded = state<Optional<Session>>(undefined);
      createEffect(playSession, {
        effect: (session) => {
          if (!session) return;
          deps.apps.addWindow("play", "viewport").then(
            () => {
              if (untrack(playSession) === session) playAdded.set(session);
            },
            (e) => {
              // A Play App stopped or rebuilt meanwhile: its next Session adds the Window.
              if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) deps.report(e);
            },
          );
        },
        error,
      });

      createMemo(() => {
        const session = playSession();
        if (session && playAdded.get() === session) showSelection(session, ["viewport"]);
      });

      createMemo(() => {
        const session = playSession();
        const canvas = canvasOf("play", "main");
        if (session && canvas) {
          fitGame(
            session.client,
            gameElement,
            canvas,
            deps.gameSettings,
            deps.report,
            gamePercent.set,
          );
        }
      });

      // The Play App's Viewport, set up again on each of its builds; it starts from the camera of
      // the cell focused as Play starts, and goes with the Play App.
      let previousPlay: Optional<ViewportControl>;
      playControl = createMemo<Optional<ViewportControl>>(() => {
        const session = playSession();
        if (!session) {
          previousPlay = undefined;
          return undefined;
        }
        if (playAdded.get() !== session) return undefined;
        const canvas = canvasOf("play", "viewport");
        if (!canvas) return undefined;
        const cell = untrack(() => controls[focused()]?.());
        const control = controlViewport(session, canvas, {
          window: "viewport",
          axes: axes.get,
          mode: gizmo.get,
          preset: () => layout.get().presets[focused()] ?? "perspective",
          viewMode: () => viewModes[focused()]?.get() ?? "lit",
          upscaling: () => upscalings[focused()]?.get() ?? defaultViewportUpscaling,
          ...upscalingHandlers("play", focused),
          snap: (keys) => activeSnap(deps.settings.snap(), deps.settings.steps(), keys, deps.mac),
          grid: deps.settings.grid,
          carried: previousPlay?.camera() ?? cell?.looking(),
          perspective: previousPlay?.perspective() ?? cell?.perspective(),
          mac: deps.mac,
        });
        previousPlay = control;
        fitWindow(session.client, canvas, "viewport", deps.report, control.resized);
        return control;
      });

      // Each Play Window renders only while its panel shows.
      createEffect(
        () => {
          const session = playSession();
          if (!session) return;
          const windows = [{ window: "main", enabled: deps.panelShown("game") }];
          if (playAdded.get() === session) {
            windows.push({ window: "viewport", enabled: deps.panelShown("viewport") });
          }
          return { session, windows };
        },
        {
          effect: (play) => {
            for (const params of play?.windows ?? []) {
              play?.session.client.call("render.set_enabled", params).catch(deps.report);
            }
          },
          error,
        },
      );
    },
  };
}
