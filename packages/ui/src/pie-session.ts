import {
  type App,
  type AppOptions,
  createApp,
  type Entity,
  type Host,
  type JsonObject,
  loadScene,
  type Nullable,
  type Optional,
  type PluginRef,
  type Scene,
  SceneId,
} from "@icicle-engine/core";
import { Renderer, RenderViews } from "@icicle-engine/render";
import { setDockActiveTab } from "./dock.ts";
import {
  captureEditorScene,
  createGpuEditorPlugin,
  ensureEditorHudCamera,
  type GpuEditorOptions,
  type GpuEditorState,
  GpuEditorStateResource,
  getActiveViewportTab,
  pullRenderSettingsFromViews,
  rebuildEditorUiNow,
  syncSceneCameraOverride,
} from "./editor-workbench.ts";
import { UiRuntime } from "./ui-plugin.ts";

export interface PieEditorSessionOptions {
  /** Root Plugins for the project (Game, RenderPlugins, Asset Sources, Inspection, etc.). */
  readonly plugins: readonly PluginRef[];
  /** Host backing both the Edit App and disposable Play Apps. */
  readonly host?: Optional<Host>;
  /** Initial Scene loaded into the Edit App on `start()`. */
  readonly scene?: Optional<Scene>;
  readonly configure?: Optional<Readonly<Record<string, JsonObject>>>;
  readonly without?: Optional<readonly string[]>;
  readonly executor?: Optional<AppOptions["executor"]>;
  readonly workers?: Optional<number>;
  readonly profile?: Optional<boolean>;
  readonly ambiguity?: Optional<AppOptions["ambiguity"]>;
  /** Self-hosted GPU Editor appearance/interaction options. */
  readonly editor?: Optional<Omit<GpuEditorOptions, "sharedState">>;
  /**
   * Optional async hook invoked before unconfiguring or disposing the active PresentationTarget's
   * GPUDevice (for example flushing pending desktop readbacks).
   */
  readonly beforeSwitchTarget?: Optional<() => Promise<void> | void>;
}

/**
 * Unreal PIE-style Dual-App session for the self-hosted GPU Editor:
 * - `editApp` (`mode: "edit"`) owns the authoritative Edit World; simulation Systems never run on it.
 * - Entering Play clones the full edited Scene via `saveScene` into a fresh `playApp` (`mode: "play"`).
 * - Exiting Play disposes `playApp` completely and rebinds presentation back to `editApp` untouched.
 */
export interface PieEditorSession {
  readonly editApp: App;
  readonly playApp: Optional<App>;
  /** Currently active App (`playApp` during Play/Paused mode, otherwise `editApp`). */
  readonly app: App;
  readonly state: GpuEditorState;
  start(): Promise<void>;
  /** Advances one frame of the active App and applies any queued Play/Stop transition. */
  tick(dt: number): Promise<void>;
  enterPlay(options?: { readonly paused?: Optional<boolean> }): Promise<void>;
  pausePlay(): void;
  resumePlay(): void;
  stepPlay(): void;
  exitPlay(): Promise<void>;
  dispose(): Promise<void>;
}

function findEntityBySceneId(app: App, sceneId: string): Nullable<Entity> {
  const stack: Entity[] = [...app.world.roots()];
  while (stack.length > 0) {
    const e = stack.pop() as Entity;
    if (app.world.get(e, SceneId) === sceneId) return e;
    for (const child of app.world.children(e)) stack.push(child);
  }
  return null;
}

function syncRenderSettings(app: App, state: GpuEditorState, windowId: string): void {
  const views = app.world.resource(RenderViews);
  if (!views) return;
  views.setMode(windowId, state.viewMode);
  syncSceneCameraOverride(app.world, state, windowId);
  try {
    if (state.upscaleBackend === "none") {
      views.setUpscaling(windowId, { enabled: false });
      state.lastExternalUpscaleKey = "none";
    } else {
      views.setUpscaling(windowId, {
        enabled: true,
        backend: state.upscaleBackend,
        quality: state.upscaleQuality,
        sharpness: state.upscaleSharpness,
      });
      state.lastExternalUpscaleKey = `${state.upscaleBackend}:${state.upscaleQuality}:${state.upscaleSharpness}`;
    }
  } catch (e) {
    state.errorBanner = e instanceof Error ? e.message : String(e);
  }
}

function rebindPresentationTarget(targetApp: App, host: Optional<Host>, windowId: string): void {
  const presented = host?.presentationTargets?.get(windowId);
  const renderer = targetApp.world.resource(Renderer);
  if (!presented || !renderer) return;
  presented.configure({
    device: renderer.session.device,
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
}

function clearTransientUi(state: GpuEditorState): void {
  state.openMenuId = null;
  state.openPopover = null;
  state.settingsOpen = false;
  state.commandPaletteOpen = false;
  state.activeTooltip = null;
  state.activeGizmoHandle = null;
  state.sceneFlyActive = false;
  state.vpPointerDownPos = null;
  state.vpDragged = false;
  state.hoverTooltipId = null;
  state.hoverElapsedMs = 0;
  state.timeline.playing = false;
  state.lastSyncedCamViewport = "";
  state.lastSceneOverrideKey = "";
  state.lastMain3dViewportKey = "";
  state.pendingPlayTransition = null;
  state.dirty = true;
}

function blurUiController(app: App, windowId: string): void {
  const surface = app.world.resource(UiRuntime)?.windowSurface(windowId);
  surface?.controller?.dispatchEvent(surface.tree, {
    kind: "focus",
    window: windowId,
    focused: false,
  });
}

/**
 * Creates a dual-App PIE session sharing one self-hosted GPU Editor UI shell across an untouched
 * Edit App (`mode: "edit"`) and disposable Play Apps (`mode: "play"`).
 */
export function createPieEditorSession(options: PieEditorSessionOptions): PieEditorSession {
  const windowId = options.editor?.window ?? "main";
  const host = options.host;

  const baseAppOptions = (): Omit<AppOptions, "plugins" | "mode"> => ({
    ...(host !== undefined ? { host } : {}),
    ...(options.configure !== undefined ? { configure: options.configure } : {}),
    ...(options.without !== undefined ? { without: options.without } : {}),
    ...(options.executor !== undefined ? { executor: options.executor } : {}),
    ...(options.workers !== undefined ? { workers: options.workers } : {}),
    ...(options.profile !== undefined ? { profile: options.profile } : {}),
    ...(options.ambiguity !== undefined ? { ambiguity: options.ambiguity } : {}),
  });

  const editApp = createApp({
    ...baseAppOptions(),
    mode: "edit",
    plugins: [...options.plugins, createGpuEditorPlugin(options.editor)],
  });

  let playApp: Optional<App>;
  let sharedState: Optional<GpuEditorState>;
  let savedEditSelection: Nullable<Entity> = null;
  let savedEditViewportTab: Optional<"viewport" | "game">;
  let transitioning = false;
  let disposed = false;

  const requireState = (): GpuEditorState => {
    if (!sharedState) {
      throw new Error("PieEditorSession has not been started yet; call start() first.");
    }
    return sharedState;
  };

  const pushLog = (state: GpuEditorState, msg: string): void => {
    state.logs.push(msg);
    if (state.logs.length > 60) state.logs.shift();
    state.dirty = true;
  };

  const safeFlushAndUnconfigure = async (): Promise<void> => {
    try {
      await options.beforeSwitchTarget?.();
    } catch {
      // Keep teardown/rebind progressing even if a readback flush fails on a closing device.
    }
    host?.presentationTargets?.get(windowId)?.unconfigure();
  };

  const enterPlay = async (opts?: { readonly paused?: Optional<boolean> }): Promise<void> => {
    if (disposed || transitioning || playApp !== undefined) return;
    const state = requireState();
    const paused = opts?.paused ?? false;
    transitioning = true;
    let nextPlayApp: Optional<App>;
    let targetDetached = false;
    try {
      // Pull any external CLI/RPC upscaling settings from Edit App before switching.
      pullRenderSettingsFromViews(editApp.world, state, windowId);
      savedEditSelection = state.selectedEntity;
      const savedSceneId =
        savedEditSelection !== null && editApp.world.alive(savedEditSelection)
          ? editApp.world.get(savedEditSelection, SceneId)
          : undefined;

      const { scene, uncovered } = captureEditorScene(editApp.world);
      if (uncovered.length > 0) {
        pushLog(state, `[PIE] Note: uncovered runtime-only state: ${uncovered.join(", ")}`);
      }
      blurUiController(editApp, windowId);
      clearTransientUi(state);
      state.errorBanner = undefined;

      nextPlayApp = createApp({
        ...baseAppOptions(),
        mode: "play",
        plugins: [
          ...options.plugins,
          createGpuEditorPlugin({ ...options.editor, sharedState: state }),
        ],
      });

      await safeFlushAndUnconfigure();
      targetDetached = true;
      await nextPlayApp.start();
      if (disposed) {
        await safeFlushAndUnconfigure();
        await nextPlayApp.dispose().catch(() => {});
        return;
      }
      loadScene(nextPlayApp.world, scene, "replace");
      ensureEditorHudCamera(nextPlayApp.world);
      await nextPlayApp.assets.settled();
      if (disposed) {
        await safeFlushAndUnconfigure();
        await nextPlayApp.dispose().catch(() => {});
        return;
      }
      if (state.focusGameOnPlay) {
        savedEditViewportTab = getActiveViewportTab(state.dock);
        state.dock = setDockActiveTab(state.dock, "viewport-group", "game");
      } else {
        savedEditViewportTab = undefined;
      }
      syncRenderSettings(nextPlayApp, state, windowId);
      playApp = nextPlayApp;
      state.selectedEntity =
        savedSceneId !== undefined ? findEntityBySceneId(nextPlayApp, savedSceneId) : null;
      state.playMode = paused ? "paused" : "playing";
      state.stepOnceRequested = paused;
      pushLog(state, paused ? "[PIE] Entered Play Mode (Paused)" : "[PIE] Entered Play Mode");
      // Rebuild immediately so the very next First input phase binds to Play App's live World.
      rebuildEditorUiNow(nextPlayApp.world);
    } catch (err) {
      if (nextPlayApp) {
        await safeFlushAndUnconfigure();
        await nextPlayApp.dispose().catch(() => {});
      }
      if (!disposed) {
        if (targetDetached) {
          rebindPresentationTarget(editApp, host, windowId);
        }
        if (savedEditViewportTab !== undefined) {
          state.dock = setDockActiveTab(state.dock, "viewport-group", savedEditViewportTab);
          savedEditViewportTab = undefined;
        }
        state.playMode = "edit";
        state.stepOnceRequested = false;
        state.selectedEntity =
          savedEditSelection !== null && editApp.world.alive(savedEditSelection)
            ? savedEditSelection
            : null;
        state.errorBanner = err instanceof Error ? err.message : String(err);
        pushLog(state, `[Error] Failed to enter Play Mode: ${state.errorBanner}`);
        state.lastSceneOverrideKey = "";
        syncRenderSettings(editApp, state, windowId);
        rebuildEditorUiNow(editApp.world);
      }
      throw err;
    } finally {
      transitioning = false;
    }
  };

  const exitPlay = async (): Promise<void> => {
    if (transitioning || !playApp) return;
    const state = requireState();
    transitioning = true;
    const dead = playApp;
    try {
      // Preserve any external/RPC upscaling adjustments made during Play.
      pullRenderSettingsFromViews(dead.world, state, windowId);
      blurUiController(dead, windowId);
      await safeFlushAndUnconfigure();
      playApp = undefined;
      try {
        await dead.dispose();
      } catch (err) {
        state.errorBanner = err instanceof Error ? err.message : String(err);
        pushLog(state, `[Error] Play App dispose failed: ${state.errorBanner}`);
      }
    } finally {
      if (!disposed) {
        rebindPresentationTarget(editApp, host, windowId);
        clearTransientUi(state);
        state.playMode = "edit";
        state.stepOnceRequested = false;
        state.selectedEntity =
          savedEditSelection !== null && editApp.world.alive(savedEditSelection)
            ? savedEditSelection
            : null;
        savedEditSelection = null;
        if (savedEditViewportTab !== undefined) {
          state.dock = setDockActiveTab(state.dock, "viewport-group", savedEditViewportTab);
          savedEditViewportTab = undefined;
        }
        syncRenderSettings(editApp, state, windowId);
        pushLog(state, "[PIE] Stopped Play App and returned to Edit World");
        // Rebuild immediately so the next First input phase never hits disposed Play World closures.
        rebuildEditorUiNow(editApp.world);
      }
      transitioning = false;
    }
  };

  const processPendingTransition = async (dt: number): Promise<boolean> => {
    const state = sharedState;
    if (!state || state.pendingPlayTransition === null) return false;
    const action = state.pendingPlayTransition;
    state.pendingPlayTransition = null;
    try {
      if (action === "play") {
        await enterPlay({ paused: false });
      } else if (action === "play-paused") {
        await enterPlay({ paused: true });
        if (playApp && state.stepOnceRequested) {
          state.stepOnceRequested = false;
          playApp.step(dt);
          return true;
        }
      } else if (action === "stop") {
        await exitPlay();
      }
    } catch {
      // UI-triggered transition errors are surfaced in state.errorBanner and Console without crashing the host loop.
    }
    return false;
  };

  return {
    editApp,
    get playApp() {
      return playApp;
    },
    get app() {
      return playApp ?? editApp;
    },
    get state() {
      return requireState();
    },
    async start() {
      await editApp.start();
      if (options.scene) {
        loadScene(editApp.world, options.scene, "replace");
        ensureEditorHudCamera(editApp.world);
        await editApp.assets.settled();
      }
      sharedState = editApp.world.resource(GpuEditorStateResource);
      if (!sharedState) {
        throw new Error("GpuEditorPlugin did not initialize GpuEditorStateResource.");
      }
      sharedState.playMode = "edit";
      sharedState.dirty = true;
      rebuildEditorUiNow(editApp.world);
    },
    async tick(dt: number) {
      const state = requireState();
      const steppedDuringTransition = await processPendingTransition(dt);
      if (!steppedDuringTransition) {
        if (playApp) {
          if (state.playMode === "playing") {
            playApp.step(dt);
          } else if (state.stepOnceRequested) {
            state.stepOnceRequested = false;
            playApp.step(dt);
          } else {
            if (!playApp.redraw()) playApp.step(0);
            if (state.stepOnceRequested) {
              state.stepOnceRequested = false;
              playApp.step(dt);
            }
          }
        } else {
          editApp.step(0);
        }
      }
      await processPendingTransition(dt);
    },
    enterPlay,
    pausePlay() {
      const state = requireState();
      if (playApp && state.playMode === "playing") {
        state.playMode = "paused";
        state.dirty = true;
      }
    },
    resumePlay() {
      const state = requireState();
      if (playApp && state.playMode === "paused") {
        state.playMode = "playing";
        state.dirty = true;
      }
    },
    stepPlay() {
      const state = requireState();
      if (!playApp) {
        state.pendingPlayTransition = "play-paused";
        state.dirty = true;
        return;
      }
      state.playMode = "paused";
      state.stepOnceRequested = true;
      state.dirty = true;
    },
    exitPlay,
    async dispose() {
      if (disposed) return;
      disposed = true;
      try {
        await safeFlushAndUnconfigure();
        if (playApp) {
          const dead = playApp;
          playApp = undefined;
          await dead.dispose();
        }
      } finally {
        await editApp.dispose();
      }
    },
  };
}
