import {
  type App,
  defineObjectResource,
  type Feed,
  IcicleError,
  type JsonValue,
  type LogLevel,
  type ObjectResource,
  type Optional,
  type PresentationTarget,
} from "@icicle-engine/core";
import type {
  FrameStatsCollector,
  GpuFrameProfile,
  GpuSession,
  GraphSnapshot,
  RenderGraph,
  RenderPath,
} from "@icicle-engine/gpu";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";
import type { CameraView } from "./camera.ts";
import type { ScreenLayouts, ScreenOverlay } from "./screen-overlay.ts";
import { knownWindow, viewsOf } from "./views.ts";

export type WindowSize = { width: number; height: number };

/** The GPU Frame Profiles `render.gpu_profiles` reads, and whether `render.set_pass_timing` turned pass timing on. */
export interface GpuProfileLog {
  passTiming: boolean;
  readonly kept: Feed<GpuFrameProfile>;
}

/**
 * The render side's public state on the current GPU Session. A device loss replaces this Resource
 * with a new instance on the new GPU Session and re-runs every Session Setup registered with
 * `onSession`.
 */
export interface Renderer {
  readonly session: GpuSession;
  /** The Texture Pages every Render Path samples through, bound at `@group(1)`. */
  readonly pages: TexturePages;
  /** Texture Handles of the Textures resident in `pages`; one not loaded yet samples as white. */
  readonly textures: TextureTable;
  /** The Render Paths by id, as `render.set_path` last left them. */
  readonly paths: ReadonlyMap<string, RenderPath>;
  /** Whether Steps render a frame, as `render.set_enabled` last left it; true at first. */
  readonly enabled: boolean;
  /** From a device loss until every Session Setup has run on the new GPU Session; no frame renders meanwhile. */
  readonly rebuilding: boolean;
  /** How many frames Steps have rendered, as the perf counter `icicle.render.frames` reads. */
  readonly frames: number;
  /**
   * Adds a Session Setup: runs `setup` with this Renderer, and after each device loss with the new
   * one before it renders a frame, in the order setups were added. Render-side state made from the
   * GPU Session belongs in one, so it is made again on the new device. Steps run while one awaits.
   */
  onSession(setup: (renderer: Renderer) => void | Promise<void>): Promise<void>;
}

/** Internal mutable runtime state backing one public `Renderer` instance. */
export interface RendererState {
  readonly renderer: Renderer;
  readonly session: GpuSession;
  rebuilding: boolean;
  failed: Optional<string>;
  enabled: boolean;
  frames: number;
  draws: number;
  readonly frameStats: FrameStatsCollector;
  readonly gpuProfiles: GpuProfileLog;
  readonly notices: [LogLevel, string, JsonValue?][];
  readonly graph: RenderGraph;
  readonly paths: Map<string, RenderPath>;
  readonly windows: Map<string, RenderWindow>;
  texture(window: RenderWindow): GPUTexture;
  placeImages(sizes: ReadonlyMap<number, readonly [number, number]>): Map<number, GPUTexture>;
  readonly images: ReadonlyMap<number, GPUTexture>;
  readonly views: readonly CameraView[];
  stale(): boolean;
  snapshot: Optional<GraphSnapshot>;
  /** Destroys the Render Graph, when a frame built it, and then the GPU Session. */
  dispose(): void;
  readonly features: readonly string[];
  readonly screen: ScreenOverlay;
  readonly screenLayouts: ScreenLayouts;
}

export const states: WeakMap<Renderer, RendererState> = new WeakMap();

export function stateOf(renderer: Renderer): RendererState {
  const state = states.get(renderer);
  if (!state) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return state;
}

/** Appends `featureId` to each registered Render Path named in `pathIds` when absent. */
export function enableFeatureOnPaths(
  renderer: Renderer,
  pathIds: readonly string[],
  featureId: string,
): void {
  const state = stateOf(renderer);
  for (const id of pathIds) {
    const existing = state.paths.get(id);
    if (!existing || existing.features.includes(featureId)) continue;
    state.paths.set(id, { ...existing, features: [...existing.features, featureId] });
  }
}

/** One Window of the App: a canvas the Host presents, or a texture of its own. */
export interface RenderWindow {
  readonly id: string;
  size: WindowSize;
  /** What render.set_window_size asked for, until the next frame takes it. */
  resize: Optional<WindowSize>;
  /** As render.set_enabled {window} last left it; true at first. */
  enabled: boolean;
  readonly presented: Optional<PresentationTarget>;
  /** The texture of its own when nothing presents it; made again on each GPU Session. */
  own: Optional<GPUTexture>;
  /** The texture its Views rendered to in the last frame; undefined when it had none. */
  target: Optional<GPUTexture>;
}

export const Renderer: ObjectResource<Renderer> = defineObjectResource<Renderer>(
  "icicle.Renderer",
  { state: false },
);

export function rendererOf(app: App): Renderer {
  const renderer = app.world.resource(Renderer);
  if (!renderer) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return renderer;
}

export function rendererStateOf(app: App): RendererState {
  return stateOf(rendererOf(app));
}

/** Whether the render side is on no live device: rebuilding, or failed to rebuild. */
export const down = ({ rebuilding, failed }: RendererState): boolean =>
  rebuilding || failed !== undefined;

export const lost = (failed?: string): IcicleError =>
  failed === undefined
    ? new IcicleError(
        "icicle.bad_state",
        "The GPU device was lost; the render side is rebuilding on a new one.",
        { hint: "Step the App until render.graph_snapshot answers, then try again." },
      )
    : new IcicleError(
        "icicle.bad_state",
        `The GPU device was lost and rebuilding the render side failed: ${failed}`,
      );

/**
 * The Renderer, failing with icicle.bad_state while the render side rebuilds on a new device, or
 * once that has failed.
 */
export function liveRenderer(app: App): Renderer {
  const state = rendererStateOf(app);
  if (down(state)) throw lost(state.failed);
  return state.renderer;
}

/** Fails with icicle.bad_state unless the render side is live and enabled. */
export function rendering(state: RendererState): void {
  if (down(state)) throw lost(state.failed);
  if (!state.enabled) {
    throw new IcicleError("icicle.bad_state", "Rendering is disabled.", {
      hint: 'Call render.set_enabled {"enabled": true}, then app.step.',
    });
  }
}

/**
 * The Renderer, failing with icicle.bad_state unless the render side is live and enabled.
 */
export function renderingRenderer(app: App): Renderer {
  const state = stateOf(liveRenderer(app));
  rendering(state);
  return state.renderer;
}

/** The Window `id`, `main` by default; icicle.unknown_name when there is none. */
export function windowOf(app: App, state: RendererState, id = "main"): RenderWindow {
  return state.windows.get(knownWindow(viewsOf(app), id)) as RenderWindow;
}

export const noFrameYet = (): IcicleError =>
  new IcicleError("icicle.bad_state", "No Step has rendered a frame yet.", {
    hint: "Call app.step first.",
  });
