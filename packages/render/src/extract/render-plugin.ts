import {
  type App,
  changeFeed,
  closest,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  Extract,
  FramePacing,
  IcicleError,
  type JsonObject,
  type JsonValue,
  type LogLevel,
  logger,
  type Nullable,
  type ObjectResource,
  type Optional,
  PerfCounterKind,
  type Plugin,
  type PresentationTarget,
  query,
  RedrawRequest,
  Render,
  read,
  SceneId,
  StepNumber,
  schema,
  Time,
  type World,
  world,
} from "@icicle-engine/core";
import {
  createFrameStats,
  createGpuSession,
  createRenderGraph,
  type FrameStatsCollector,
  type GpuFrameProfile,
  type GpuSession,
  type GraphBuilder,
  type GraphSnapshot,
  type GraphTexture,
  type RenderFeature,
  type RenderGraph,
  type RenderPath,
  type ShaderDiagnostic,
  type ViewFeature,
} from "@icicle-engine/gpu";
import { compositeFeature } from "../features/composite.ts";
import { fromAffine, invert, multiply, project } from "../forward-plus/view-math.ts";
import { materialJsonSchema } from "../materials/material.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import type {
  DeviceInfo,
  GpuProfiles,
  Picked,
  RenderFrameStats,
  RenderPathData,
  Screenshot,
  ShadingModels,
  StalePick,
} from "../protocol.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable, type TextureTableEntry } from "../textures/texture-table.ts";
import { createMotionVectorsFeature } from "../upscale/motion-vectors.ts";
import { createUpscaleFeature } from "../upscale/upscale-feature.ts";
import { boundsMethod } from "./bounds.ts";
import { Camera, type CameraView } from "./camera.ts";
import { debugDraw } from "./debug-draw.ts";
import { gridFeature } from "./grid.ts";
import { highlight } from "./highlight.ts";
import { imageCopyFeature, withImageCopies } from "./image-targets.ts";
import { MeshExtract } from "./mesh-renderer.ts";
import { fnv1a, pngBase64, previewSize, type Rgba, shrink } from "./preview.ts";
import {
  type DefinedRenderFeature,
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type RenderFeatureContext,
  type RenderFeatureFactory,
  RenderFeatureKind,
  RenderPathKind,
} from "./render-feature.ts";
import { defaultLighting, SceneLighting } from "./scene-lighting.ts";
import { SpritePool } from "./sprites.ts";
import { thumbnailMethod } from "./thumbnails.ts";
import { viewModeFeature } from "./view-mode-feature.ts";
import {
  createRenderViews,
  knownWindow,
  RenderViews,
  RenderViewsPlugin,
  viewsOf,
  windowParam,
} from "./views.ts";

export {
  type DefinedRenderFeature,
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type Picked,
  type RenderFeatureContext,
  type RenderFeatureFactory,
  RenderFeatureKind,
  type RenderFrameStats,
  RenderPathKind,
  type Screenshot,
  type ShadingModels,
  type StalePick,
};

/** The GPU Frame Profiles `render.gpu_profiles` reads, and whether `render.set_pass_timing` turned pass timing on. */
interface GpuProfileLog {
  passTiming: boolean;
  /** The last 300 kept, oldest first. */
  readonly kept: GpuFrameProfile[];
  /** How many were ever kept: one past the cursor of the newest. */
  count: number;
  /** The Step number of the last frame Render ran for: a Redraw runs again under the same one. */
  rendered: number;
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
interface RendererState {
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
  readonly features: readonly string[];
  readonly sceneIdFeatures: ReadonlySet<string>;
}

const states = new WeakMap<Renderer, RendererState>();

function stateOf(renderer: Renderer): RendererState {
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
interface RenderWindow {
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

/** An enabled Window that has rendered nothing yet. */
const newWindow = (
  id: string,
  size: WindowSize,
  presented: Optional<PresentationTarget>,
): RenderWindow => ({
  id,
  size,
  resize: undefined,
  enabled: true,
  presented,
  own: undefined,
  target: undefined,
});

/** The most Windows an App has, `main` among them. */
const maxWindows = 4;

const windowId = /^[a-z0-9][a-z0-9-]{0,31}$/;

/** Configures a Window's canvas for the frames of `session`. */
function present(presented: Optional<PresentationTarget>, { device }: GpuSession): void {
  const usage = GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC;
  presented?.configure({ device, format: "rgba8unorm", usage });
}

interface PickTexel {
  readonly view: CameraView;
  readonly x: number;
  readonly y: number;
}

/** A rectangle of window pixels inside one View's viewport, read from its `icicle.sceneId`. */
interface PickRegion {
  readonly view: CameraView;
  readonly rect: readonly [number, number, number, number];
  /** Where the copy of the region's texels went, set as the capture renders. */
  read?: Optional<{
    readonly buffer: GPUBuffer;
    readonly bytesPerRow: number;
    /** The first texel copied, and the size of the whole texture. */
    readonly origin: readonly [number, number];
    readonly size: readonly [number, number];
  }>;
}

interface PickRequest {
  readonly buffer: GPUBuffer;
  readonly texels: readonly PickTexel[];
  readonly regions?: Optional<readonly PickRegion[]>;
}

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /**
     * r32uint, one Pick ID per pixel: 0 for nothing, else a slot + 1, with the high bit set for a
     * Sprite Pool slot and clear for an Instance Pool slot.
     */
    "icicle.sceneId": GraphTexture;
    /** r32float power-of-two Reversed-Z min-depth HZB pyramid, carried across frames via history. */
    "icicle.hzb": GraphTexture;
    /** r32uint hardware Visibility Buffer: 0 for background, else ((visibleClusterIdx << 7) | triIdx) + 1. */
    "icicle.visBuffer": GraphTexture;
  }
}

const spriteBit = 0x80000000;

/** A texture View `view` published as `name`, or undefined when it has none. */
function publishedIn(graph: GraphBuilder, name: string, view: string): Optional<GraphTexture> {
  try {
    return graph.published(name, view) as GraphTexture;
  } catch {
    return undefined;
  }
}

/** The texel of `texture`, which a View renders over its whole size, under a pick's window pixel. */
function texelOf(
  texture: { readonly width: number; readonly height: number },
  { view, x, y }: PickTexel,
): [number, number] {
  const [vx, vy, vw, vh] = view.viewport;
  return [
    Math.floor(((x - vx + 0.5) / vw) * texture.width),
    Math.floor(((y - vy + 0.5) / vh) * texture.height),
  ];
}

// A depth texture copies out only whole, so a draw loads the one texel into a color target. The
// texel rides in the draw's firstInstance (x) and firstVertex / 3 (y).
const depthTexelShader = /* wgsl */ `
@group(0) @binding(0) var depth: texture_depth_2d;

struct Texel {
  @builtin(position) position: vec4f,
  @location(0) @interpolate(flat) at: vec2u,
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) x: u32) -> Texel {
  let k = v % 3u;
  let p = vec2f(f32((k << 1u) & 2u), f32(k & 2u)) * 2.0 - 1.0;
  return Texel(vec4f(p, 0.0, 1.0), vec2u(x, v / 3u));
}

@fragment fn fs(t: Texel) -> @location(0) vec4f {
  return vec4f(textureLoad(depth, t.at, 0), 0.0, 0.0, 0.0);
}
`;

const depthTexelPipelines = new WeakMap<GPUDevice, GPURenderPipeline>();

function depthTexelPipeline(device: GPUDevice): GPURenderPipeline {
  let pipeline = depthTexelPipelines.get(device);
  if (!pipeline) {
    const module = device.createShaderModule({ label: "pick depth", code: depthTexelShader });
    pipeline = device.createRenderPipeline({
      label: "pick depth",
      layout: "auto",
      vertex: { module },
      fragment: { module, targets: [{ format: "r32float" }] },
    });
    depthTexelPipelines.set(device, pipeline);
  }
  return pipeline;
}

/**
 * Copies the texels of a pending `render.pick` out of each View's `icicle.sceneId`, then out of its
 * `icicle.sceneDepth` where it has one, 0 where it has none; and those of each region of a
 * `render.pick_rect`, into a buffer of its own.
 */
const pickFeature: ViewFeature = {
  id: "icicle.pick",
  setup(graph, view) {
    const pick = view.options.pick as Optional<PickRequest>;
    if (!pick) return;
    const { texels, regions = [] } = pick;
    const ids = texels.map((t) => graph.published("icicle.sceneId", t.view.id));
    const regionIds = regions.map((g) => graph.published("icicle.sceneId", g.view.id));
    const depths = texels.map((t) => publishedIn(graph, "icicle.sceneDepth", t.view.id));
    const sampled = depths.filter((t) => t !== undefined);
    const out = graph.importBuffer("pick", pick.buffer);
    // Texel i holds the depth under texel i of the pick; cleared to 0 where no draw loads one.
    const row =
      sampled.length > 0
        ? graph.createTexture("pick depth", { format: "r32float", size: [texels.length, 1] })
        : undefined;
    if (row) {
      const reads = sampled.map((t) => [t, "sampled"] as const);
      graph.rasterPass("pick depth", { color: [row], reads }, (pass, r) => {
        const pipeline = depthTexelPipeline(r.device);
        const layout = pipeline.getBindGroupLayout(0);
        pass.setPipeline(pipeline);
        texels.forEach((texel, i) => {
          const depth = depths[i];
          if (!depth) return;
          const texture = r.texture(depth);
          const [x, y] = texelOf(texture, texel);
          const entries = [{ binding: 0, resource: texture.createView() }];
          pass.setBindGroup(0, r.device.createBindGroup({ layout, entries }));
          pass.setViewport(i, 0, 1, 1, 0, 1);
          pass.draw(3, 1, 3 * y, x);
        });
      });
    }
    const reads = [...ids, ...regionIds, ...(row ? [row] : [])].map(
      (t) => [t, "copy-src"] as const,
    );
    graph.copyPass("pick", { reads, writes: [[out, "copy-dst"]] }, (encoder, r) => {
      const buffer = r.buffer(out);
      texels.forEach((texel, i) => {
        const texture = r.texture(ids[i] as GraphTexture);
        const origin = texelOf(texture, texel);
        encoder.copyTextureToBuffer({ texture, origin }, { buffer, offset: 4 * i }, [1, 1]);
      });
      regions.forEach((region, i) => {
        const texture = r.texture(regionIds[i] as GraphTexture);
        const [x, y, width, height] = region.rect;
        const [x0, y0] = texelOf(texture, { view: region.view, x, y });
        const [x1, y1] = texelOf(texture, {
          view: region.view,
          x: x + width - 1,
          y: y + height - 1,
        });
        const size = [x1 - x0 + 1, y1 - y0 + 1] as const;
        const bytesPerRow = Math.ceil((size[0] * 4) / 256) * 256;
        // The capture may render more than once; only its last copy is read.
        region.read?.buffer.destroy();
        const read = r.device.createBuffer({
          label: "pick rect readback",
          size: bytesPerRow * size[1],
          usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
        });
        region.read = {
          buffer: read,
          bytesPerRow,
          origin: [x0, y0],
          size: [texture.width, texture.height],
        };
        encoder.copyTextureToBuffer(
          { texture, origin: [x0, y0] },
          { buffer: read, bytesPerRow },
          size,
        );
      });
      if (row) {
        const destination = { buffer, offset: 4 * texels.length };
        encoder.copyTextureToBuffer({ texture: r.texture(row) }, destination, [texels.length, 1]);
      }
    });
    graph.output(out);
  },
};

export const Renderer: ObjectResource<Renderer> = defineObjectResource<Renderer>(
  "icicle.Renderer",
  { state: false },
);

const cameras = query([read(Camera)]);

/**
 * Hands the View list this frame's texture of each enabled Window that has Views, the Cameras'
 * images and the Render Paths as they are now. A Window other than `main` has Views only with a
 * View Override.
 */
const extractTargets = defineSystem({
  id: "icicle.render.targets",
  on: Extract,
  before: ["icicle.views.extract"],
  params: { world: world() },
  run({ world }) {
    const [renderer, views] = [world.resource(Renderer), world.resource(RenderViews)];
    if (!renderer || !views) return;
    const state = stateOf(renderer);
    if (down(state) || !state.enabled) {
      views.enabled = false;
      return;
    }
    views.enabled = true;
    const windows = new Map<string, GPUTexture>();
    for (const w of state.windows.values()) {
      if (w.enabled && (w.id === "main" || views.hasOverride(w.id))) {
        windows.set(w.id, state.texture(w));
      }
    }
    const main = state.windows.get("main") as RenderWindow;
    const fallback = main.resize ?? main.size;
    const max = state.session.device.limits.maxTextureDimension2D;
    const sizes = new Map<number, { camera: Entity; width: number; height: number }>();
    world.query(cameras).forEach(({ target, image, width: w, height: h }, camera) => {
      if (target !== "image") return;
      const [width, height] = [w || fallback.width, h || fallback.height];
      const other = sizes.get(image);
      if (other && (other.width !== width || other.height !== height)) {
        throw new Error(
          `Cameras ${other.camera} and ${camera} give image ${image} different sizes: ${other.width}×${other.height} and ${width}×${height}.`,
        );
      }
      if (width > max || height > max) {
        throw new Error(
          `Camera ${camera} gives image ${image} a size of ${width}×${height}, past the device's largest texture of ${max}.`,
        );
      }
      sizes.set(image, { camera, width, height });
    });
    // By image number, so the pages are the same however the Cameras are stored.
    const ordered = [...sizes].sort(([a], [b]) => a - b);
    const images = state.placeImages(
      new Map(ordered.map(([image, { width, height }]) => [image, [width, height]])),
    );
    views.targets = { windows, images, paths: [...state.paths.values()] };
  },
});

const renderFrame = defineSystem({
  id: "icicle.render.frame",
  on: Render,
  params: { world: world(), log: logger() },
  run({ world, log }) {
    const [renderer, views] = [world.resource(Renderer), world.resource(RenderViews)];
    if (!(renderer && views)) return;
    const state = stateOf(renderer);
    for (const [level, msg, data] of state.notices.splice(0)) log[level](msg, data);
    const step = world.resource(StepNumber)?.value ?? -1;
    // A Redraw keeps the Step's number, so omit `step` to avoid keeping a duplicate GPU Frame Profile.
    const redraw = step === state.gpuProfiles.rendered;
    state.gpuProfiles.rendered = step;
    if (down(state) || !state.enabled) return;
    for (const w of state.windows.values()) w.target = views.targets.windows.get(w.id);
    state.graph.render(
      withImageCopies(views.views, state.images),
      redraw
        ? { stats: state.frameStats, preserveHistory: true }
        : { stats: state.frameStats, step },
    );
    for (const w of state.windows.values()) {
      if (w.target) w.presented?.present?.();
    }
    if (!redraw) views.advanceTemporal();
    state.frames++;
    state.draws = state.graph.snapshot().passes.reduce((n, p) => n + p.draws, 0);
    state.snapshot = undefined;
    // A pipeline this frame first requested draws nothing until compiled, so a paused App redraws then.
    const { pipelines } = state.session;
    if (pipelines.entries().some(([, p]) => p.status === "pending")) {
      void pipelines.ready().then(() => world.resource(RedrawRequest)?.request());
    }
  },
});

function rendererOf(app: App): Renderer {
  const renderer = app.world.resource(Renderer);
  if (!renderer) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return renderer;
}

function rendererStateOf(app: App): RendererState {
  return stateOf(rendererOf(app));
}

/** Whether the render side is on no live device: rebuilding, or failed to rebuild. */
const down = ({ rebuilding, failed }: RendererState): boolean => rebuilding || failed !== undefined;

const lost = (failed?: string) =>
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
function rendering(state: RendererState): void {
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

/**
 * Calls `draw` until no GPU pipeline it requested is still pending, up to three passes, so a
 * capture or thumbnail reflects pipelines first requested on this frame.
 */
export async function renderSettled(session: GpuSession, draw: () => void): Promise<void> {
  const { pipelines } = session;
  // A frame requests its pipelines as it renders; once they settle, the next one draws with them.
  for (let attempt = 0; ; attempt++) {
    draw();
    const pending = pipelines.entries().some(([, p]) => p.status === "pending");
    // shortcut: gives up after 3 frames in case each requests new pipelines; none does so far.
    if (!pending || attempt === 2) return;
    await pipelines.ready();
  }
}

/** The Window `id`, `main` by default; icicle.unknown_name when there is none. */
function windowOf(app: App, state: RendererState, id = "main"): RenderWindow {
  return state.windows.get(knownWindow(viewsOf(app), id)) as RenderWindow;
}

const noFrameYet = () =>
  new IcicleError("icicle.bad_state", "No Step has rendered a frame yet.", {
    hint: "Call app.step first.",
  });

/** The texture of `window` in the last Step's frame. */
function lastTarget(state: RendererState, window: RenderWindow): GPUTexture {
  rendering(state);
  const { id, enabled, target } = window;
  if (!enabled) {
    throw new IcicleError("icicle.bad_state", `Window "${id}" is disabled.`, {
      hint: `Call render.set_enabled {"window": "${id}", "enabled": true}, then app.step.`,
    });
  }
  if (target) return target;
  if (id === "main") throw noFrameYet();
  throw new IcicleError("icicle.bad_state", `Window "${id}" had no View in the last frame.`, {
    hint: `Set a View Override on it with render.set_view_override {"window": "${id}", …}, then call app.step.`,
  });
}

/**
 * The Window a View of `view` names and `window` agrees with: the View's own Window, or `window`
 * for a View onto an image or none.
 */
function windowFor(
  app: App,
  state: RendererState,
  view: Optional<CameraView>,
  window: Optional<string>,
): RenderWindow {
  if (view?.window !== undefined && window !== undefined && view.window !== window) {
    throw new IcicleError(
      "icicle.invalid_params",
      `View "${view.id}" renders to Window "${view.window}", not "${window}".`,
      { path: "view" },
    );
  }
  return windowOf(app, state, view?.window ?? window);
}

/** What a capture's result adds when the World changed since the frame it shows. */
function lag(app: App, state: RendererState): Optional<{ stale: true; hint: string }> {
  if (!state.stale()) return undefined;
  const { frame } = app.world.resource(Time);
  // A Driver renders at its next frame: a Step, or a paused App's Redraw.
  const next = app.world.resource(RedrawRequest)
    ? "the Driver renders it at the next frame"
    : "call app.step to render it";
  return { stale: true, hint: `World changed since frame ${frame}; ${next}.` };
}

/**
 * Renders the Views onto images and onto `window` of the last Step's frame again from what its
 * Extract left on the render side, without reading the World, into a new texture like the
 * Window's that the caller destroys. Other Windows' textures, a canvas's expired once presented,
 * are never touched. `pick` Views run after the frame's own.
 */
function renderAgain(state: RendererState, window: RenderWindow, pick?: PickRequest): GPUTexture {
  const target = lastTarget(state, window);
  const { session, graph, views } = state;
  state.snapshot ??= graph.snapshot();
  const texture = session.createTexture({
    label: "capture",
    size: [target.width, target.height],
    format: target.format,
    usage: target.usage,
  });
  const again = views
    .filter((v) => v.window === undefined || v.window === window.id)
    .map((v) => (v.target === target ? { ...v, target: texture } : v));
  const extra = pick
    ? [
        {
          id: "pick",
          path: { id: "icicle.pick", features: ["icicle.pick"], options: { pick } },
          target: texture,
        },
      ]
    : [];
  graph.render([...withImageCopies(again, state.images), ...extra], { preserveHistory: true });
  return texture;
}

/**
 * Renders the last Step's frame again once every pipeline it requests has settled, so it shows
 * render-side state set since the Step, such as a Highlight whose pipeline it requests first.
 */
async function capture(
  state: RendererState,
  window: RenderWindow,
  pick?: PickRequest,
): Promise<GPUTexture> {
  let texture: Optional<GPUTexture>;
  try {
    await renderSettled(state.session, () => {
      texture?.destroy();
      texture = undefined;
      texture = renderAgain(state, window, pick);
    });
    return texture as GPUTexture;
  } catch (e) {
    texture?.destroy();
    throw e;
  }
}

/** The last Step's View `id`, as `render.view_info` lists it. */
function viewOf(state: RendererState, id: string): CameraView {
  rendering(state);
  const view = state.views.find((v) => v.id === id);
  if (!view) {
    throw new IcicleError("icicle.unknown_name", `The last frame has no View "${id}".`, {
      path: "view",
      candidates: closest(
        id,
        state.views.map((v) => v.id),
      ),
      hint: "render.view_info lists the Views.",
    });
  }
  return view;
}

/** Copies an 8-bit RGBA texture's `[x, y, width, height]` region to the CPU, rows top to bottom without padding. */
export async function readPixels(
  { device }: GpuSession,
  texture: GPUTexture,
  [x, y, width, height]: readonly [number, number, number, number],
): Promise<Uint8Array> {
  const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
  const buffer = device.createBuffer({
    label: "screenshot readback",
    size: bytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture, origin: [x, y] }, { buffer, bytesPerRow }, [
    width,
    height,
  ]);
  device.queue.submit([encoder.finish()]);
  await mapped(buffer);
  const padded = new Uint8Array(buffer.getMappedRange());
  const pixels = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    pixels.set(padded.subarray(y * bytesPerRow, y * bytesPerRow + width * 4), y * width * 4);
  }
  buffer.destroy();
  return pixels;
}

/** Maps a readback buffer; only a device lost meanwhile fails that. */
async function mapped(buffer: GPUBuffer): Promise<void> {
  try {
    await buffer.mapAsync(GPUMapMode.READ);
  } catch {
    throw lost();
  }
}

const previewSide = schema.raw<number>({ type: "integer", minimum: 1, maximum: previewSize });

const screenshot = defineMethod({
  id: "render.screenshot",
  summary:
    'Writes the last frame, of a Step or a Redraw, as a PNG file and returns its path and pixel statistics: the whole of a Window, the `main` Window by default, or with view, the viewport of that View, whether it renders to a Window or an image. With inline "preview", the result also carries the image as a base64 PNG scaled down to at most 256 pixels a side. A paused App renders that frame again without changing the World, with render-side state set since, once every pipeline it requests has compiled or failed; failedPipelines names the failed ones.',
  effect: "read",
  params: schema.object({
    /**
     * `frame-<frame>` for the main Window, `frame-<frame>-<window>` for another, or
     * `frame-<frame>-<view>` with a view, by default.
     */
    name: schema.optional(schema.string()),
    /** The file to write; `.icicle/out/<name>.png` by default. */
    path: schema.optional(schema.string()),
    /** The id of a View `render.view_info` lists; the whole Window by default. */
    view: schema.optional(schema.string()),
    /** The View's Window, else `main`, by default. */
    ...windowParam,
    /** `preview` also returns the image, scaled down, in the result. */
    inline: schema.optional(schema.literal("preview")),
  }),
  result: schema.object({
    name: schema.string(),
    frame: schema.integer(),
    view: schema.string(),
    window: schema.union(schema.string(), schema.literal(null)),
    path: schema.string(),
    width: schema.integer(),
    height: schema.integer(),
    pixelHash: schema.string(),
    likelyBlank: schema.boolean(),
    meanColor: schema.array(schema.number()),
    failedPipelines: schema.optional(
      schema.raw<Record<string, readonly ShaderDiagnostic[]>>({ type: "object" }),
    ),
    stale: schema.optional(schema.literal(true)),
    hint: schema.optional(schema.string()),
    preview: schema.optional(
      schema.object({ width: previewSide, height: previewSide, base64: schema.string() }),
    ),
  }),
  async handle(params, app) {
    const state = rendererStateOf(app);
    const { host } = app;
    if (!host.writeImage) {
      throw new IcicleError("icicle.bad_state", "The Host cannot write files.");
    }
    // Time counts the Step once it ends, so this is the Step that rendered the frame.
    const { frame } = app.world.resource(Time);
    const view = params.view === undefined ? undefined : viewOf(state, params.view);
    const window = windowFor(app, state, view, params.window);
    const captured = await capture(state, window);
    // A View onto an image renders into that image's texture, which the capture renders again too.
    const texture = view && view.window === undefined ? view.target : captured;
    const region = view?.viewport ?? ([0, 0, captured.width, captured.height] as const);
    const [, , width, height] = region;
    const data = await readPixels(state.session, texture, region);
    captured.destroy();
    const name =
      params.name ??
      (view
        ? `frame-${frame}-${view.id}`
        : window.id === "main"
          ? `frame-${frame}`
          : `frame-${frame}-${window.id}`);
    const path = params.path ?? `.icicle/out/${name}.png`;
    await host.writeImage(path, { width, height, data });
    const pixels = width * height;
    const meanColor = [0, 1, 2, 3].map((c) => {
      let sum = 0;
      for (let i = c; i < data.length; i += 4) sum += data[i] as number;
      return Math.round(sum / pixels);
    });
    const failed = state.session.pipelines
      .entries()
      .filter(([, p]) => p.status === "failed")
      .map(([key, p]) => [key, p.diagnostics]);
    return {
      name,
      frame,
      view: view?.id ?? "window",
      window: view ? (view.window ?? null) : window.id,
      path,
      width,
      height,
      pixelHash: fnv1a(data),
      likelyBlank: data.every((byte, i) => byte === data[i % 4]),
      meanColor,
      ...(failed.length > 0 && { failedPipelines: Object.fromEntries(failed) }),
      ...lag(app, state),
      ...(params.inline === "preview" && { preview: await preview({ width, height, data }) }),
    };
  },
});

async function preview(image: Rgba): Promise<NonNullable<Screenshot["preview"]>> {
  const small = shrink(image);
  return { width: small.width, height: small.height, base64: await pngBase64(small) };
}

/** The Entity whose slot `id` names, alive and still in that pool slot since the last Extract. */
function pickedEntity(world: World, id: number): Nullable<Picked> {
  const slot = (id & ~spriteBit) - 1;
  const entity =
    id & spriteBit
      ? world.resource(SpritePool)?.entityOf(slot)
      : world.resource(MeshExtract)?.instances.entityOf(slot);
  if (entity === undefined || !world.alive(entity)) return null;
  const sceneId = world.get(entity, SceneId);
  return sceneId === undefined ? { entity } : { entity, sceneId };
}

/** x, y and z in meters, world space. */
const hitPoint = schema.optional(
  schema.raw<[number, number, number]>({
    type: "array",
    items: { type: "number" },
    minItems: 3,
    maxItems: 3,
  }),
);

type PickParams = {
  x: number;
  y: number;
  window?: Optional<string>;
  view?: Optional<string>;
};

const pick = defineMethod({
  id: "render.pick",
  summary:
    "The Entity drawn at pixel (x, y) of a Window, the `main` Window by default, in the last frame, of a Step or a Redraw, from the topmost View there that writes icicle.sceneId; with view, only from that View, (x, y) a pixel of its target; and, where the View has depth, point: the world-space point hit. Null for none. When the World changed since that frame, an object with stale, a hint and entity null for none.",
  effect: "read",
  params: schema.object({
    x: schema.integer(),
    y: schema.integer(),
    /** The View's Window, else `main`, by default. */
    ...windowParam,
    /** The id of a View `render.view_info` lists; every View on the Window by default. */
    view: schema.optional(schema.string()),
  }),
  result: schema.union(
    schema.object({
      entity: schema.integer(),
      sceneId: schema.optional(schema.string()),
      point: hitPoint,
    }),
    schema.object({
      entity: schema.union(schema.integer(), schema.literal(null)),
      sceneId: schema.optional(schema.string()),
      point: hitPoint,
      stale: schema.literal(true),
      hint: schema.string(),
    }),
    schema.literal(null),
  ),
  async handle(params, app) {
    const state = rendererStateOf(app);
    const picked = await pickAt(app, state, params);
    const behind = lag(app, state);
    return behind ? { ...(picked ?? { entity: null }), ...behind } : picked;
  },
});

async function pickAt(app: App, state: RendererState, { x, y, view, ...params }: PickParams) {
  const only = view === undefined ? undefined : viewOf(state, view);
  const window = windowFor(app, state, only, params.window);
  const target = only?.target ?? lastTarget(state, window);
  for (const [key, value, size] of [
    ["x", x, target.width],
    ["y", y, target.height],
  ] as const) {
    if (value < 0 || value >= size) {
      throw new IcicleError(
        "icicle.invalid_params",
        `Invalid params: "${key}" must be in [0, ${size}).`,
        { path: key },
      );
    }
  }
  const texels = state.views
    .filter((v) => only === undefined || v === only)
    .filter(
      ({ target: t, viewport: [vx, vy, vw, vh], path }) =>
        t === target &&
        x >= vx &&
        x < vx + vw &&
        y >= vy &&
        y < vy + vh &&
        path.features.some((f) => state.sceneIdFeatures.has(f)),
    )
    .reverse()
    .map((view) => ({ view, x, y }));
  if (texels.length === 0) return null;
  const buffer = state.session.device.createBuffer({
    label: "pick readback",
    size: 8 * texels.length,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  (await capture(state, window, { buffer, texels })).destroy();
  await mapped(buffer);
  const range = buffer.getMappedRange();
  const ids = new Uint32Array(range, 0, texels.length);
  const i = ids.findIndex((v) => v !== 0);
  const depth = new Float32Array(range, 4 * texels.length)[i] ?? 0;
  const picked = i < 0 ? null : pickedEntity(app.world, ids[i] as number);
  buffer.destroy();
  const texel = texels[i];
  // Reverse Z clears depth to 0, the far plane, where nothing was drawn.
  return picked && texel && depth > 0 ? { ...picked, point: unproject(texel, depth) } : picked;
}

type PickRectParams = {
  x: number;
  y: number;
  width: number;
  height: number;
  window?: Optional<string>;
};

const pickRect = defineMethod({
  id: "render.pick_rect",
  summary:
    "The Entities with at least one pixel in the rectangle from (x, y), width by height pixels, of a Window, the `main` Window by default, in the last frame, of a Step or a Redraw, as the topmost View that writes icicle.sceneId shows each pixel; most pixels first. When the World changed since that frame, with stale and a hint.",
  effect: "read",
  params: schema.object({
    ...windowParam,
    x: schema.integer(),
    y: schema.integer(),
    width: schema.integer(),
    height: schema.integer(),
  }),
  result: schema.object({
    entities: schema.array(
      schema.object({ entity: schema.integer(), sceneId: schema.optional(schema.string()) }),
    ),
    stale: schema.optional(schema.literal(true)),
    hint: schema.optional(schema.string()),
  }),
  async handle(params, app) {
    const state = rendererStateOf(app);
    const entities = await pickRectIn(app, state, params);
    return { entities, ...lag(app, state) };
  },
});

async function pickRectIn(app: App, state: RendererState, params: PickRectParams) {
  const { x, y, width, height } = params;
  const window = windowOf(app, state, params.window);
  const target = lastTarget(state, window);
  for (const [key, value, min, max] of [
    ["x", x, 0, target.width - 1],
    ["y", y, 0, target.height - 1],
    ["width", width, 1, target.width - x],
    ["height", height, 1, target.height - y],
  ] as const) {
    if (value < min || value > max) {
      throw new IcicleError(
        "icicle.invalid_params",
        `Invalid params: "${key}" must be in [${min}, ${max}].`,
        { path: key },
      );
    }
  }
  // Topmost first: each pixel counts for the first of these that drew something there.
  const regions: PickRegion[] = state.views
    .filter((v) => v.target === target && v.path.features.some((f) => state.sceneIdFeatures.has(f)))
    .reverse()
    .flatMap((view) => {
      const [vx, vy, vw, vh] = view.viewport;
      const [x0, y0] = [Math.max(x, vx), Math.max(y, vy)];
      const [x1, y1] = [Math.min(x + width, vx + vw), Math.min(y + height, vy + vh)];
      return x1 > x0 && y1 > y0 ? [{ view, rect: [x0, y0, x1 - x0, y1 - y0] as const }] : [];
    });
  if (regions.length === 0) return [];
  const buffer = state.session.device.createBuffer({
    label: "pick rect",
    size: 4,
    usage: GPUBufferUsage.COPY_DST,
  });
  try {
    (await capture(state, window, { buffer, texels: [], regions })).destroy();
    const reads = regions.map((g) => g.read);
    await Promise.all(reads.map((read) => read && mapped(read.buffer)));
    const words = reads.map((read) => read && new Uint32Array(read.buffer.getMappedRange()));
    /** Pixels by Pick ID, in the order first met. */
    const counts = new Map<number, number>();
    for (let py = y; py < y + height; py++) {
      for (let px = x; px < x + width; px++) {
        for (const [i, { view, rect }] of regions.entries()) {
          const [rx, ry, rw, rh] = rect;
          const read = reads[i];
          if (!read || px < rx || px >= rx + rw || py < ry || py >= ry + rh) continue;
          const [size, origin] = [{ width: read.size[0], height: read.size[1] }, read.origin];
          const [tx, ty] = texelOf(size, { view, x: px, y: py });
          const id = words[i]?.[((ty - origin[1]) * read.bytesPerRow) / 4 + tx - origin[0]] ?? 0;
          if (id === 0) continue;
          counts.set(id, (counts.get(id) ?? 0) + 1);
          break;
        }
      }
    }
    /** Pixels by Entity: one may draw under more than one Pick ID. */
    const entities = new Map<number, { picked: Picked; pixels: number }>();
    for (const [id, pixels] of counts) {
      const picked = pickedEntity(app.world, id);
      if (!picked) continue;
      const known = entities.get(picked.entity);
      entities.set(picked.entity, { picked, pixels: pixels + (known?.pixels ?? 0) });
    }
    return [...entities.values()].sort((a, b) => b.pixels - a.pixels).map((e) => e.picked);
  } finally {
    buffer.destroy();
    for (const region of regions) region.read?.buffer.destroy();
  }
}

/** The world-space point at a pick's window pixel, `depth` deep in its View's clip space. */
function unproject({ view, x, y }: PickTexel, depth: number): [number, number, number] {
  const [vx, vy, vw, vh] = view.viewport;
  const ndc = [((x - vx + 0.5) / vw) * 2 - 1, 1 - ((y - vy + 0.5) / vh) * 2, depth] as const;
  return project(multiply(fromAffine(view.transform), invert(view.projection)), ndc);
}

type WindowSize = { width: number; height: number };

/** `size`, failing with icicle.invalid_params unless each side is in [1, the device's largest texture]. */
function checkSize(state: RendererState, size: WindowSize): WindowSize {
  const max = state.session.device.limits.maxTextureDimension2D;
  for (const key of ["width", "height"] as const) {
    if (size[key] < 1 || size[key] > max) {
      throw new IcicleError(
        "icicle.invalid_params",
        `Invalid params: "${key}" must be in [1, ${max}].`,
        { path: key },
      );
    }
  }
  return size;
}

const setWindowSize = defineMethod({
  id: "render.set_window_size",
  summary:
    "Resizes a Window, the `main` Window by default, in pixels, from the next frame; the Views on it get viewports and projections for the new size. The World is unchanged.",
  effect: "control",
  params: schema.object({ ...windowParam, width: schema.integer(), height: schema.integer() }),
  result: schema.empty(),
  handle({ window, width, height }, app) {
    const state = rendererStateOf(app);
    const size = checkSize(state, { width, height });
    windowOf(app, state, window).resize = size;
    return {};
  },
});

const setEnabled = defineMethod({
  id: "render.set_enabled",
  summary:
    "Stops or restarts rendering. While disabled, Steps run as before but render no frame and submit no GPU work, and render.screenshot, render.pick and render.graph_snapshot fail with icicle.bad_state; enabled again, the next Step renders. With window, stops or restarts only that Window: while disabled it has no View and leaves its canvas showing its last frame, and render.screenshot and render.pick of it fail with icicle.bad_state. The World is unchanged.",
  effect: "control",
  params: schema.object({ enabled: schema.boolean(), ...windowParam }),
  result: schema.empty(),
  handle({ enabled, window }, app) {
    const state = rendererStateOf(app);
    if (window === undefined) state.enabled = enabled;
    else windowOf(app, state, window).enabled = enabled;
    return {};
  },
});

const addWindow = defineMethod({
  id: "render.add_window",
  summary: `Adds a Window: it presents to the canvas the Host gives that id, else renders to a texture of its own, sized width by height pixels, by default the canvas's size, else the main Window's. It has no View until render.set_view_override gives it one, and every render.* method that takes window reaches it. Does nothing when the App has a Window by that id. An App has at most ${maxWindows} Windows, main among them. The World is unchanged.`,
  effect: "control",
  params: schema.object({
    /** Lowercase letters, digits and hyphens, at most 32, not starting with a hyphen. */
    window: schema.string(),
    width: schema.optional(schema.integer()),
    height: schema.optional(schema.integer()),
  }),
  result: schema.empty(),
  handle({ window: id, width, height }, app) {
    const state = stateOf(liveRenderer(app));
    const { windows } = state;
    const { host } = app;
    if (!windowId.test(id)) {
      throw new IcicleError(
        "icicle.invalid_params",
        `Invalid params: "window" must match ${windowId.source}.`,
        { path: "window" },
      );
    }
    if (windows.has(id)) return {};
    if (windows.size >= maxWindows) {
      throw new IcicleError(
        "icicle.bad_state",
        `The App has ${maxWindows} Windows, as many as it may.`,
        { hint: "Remove one with render.remove_window first." },
      );
    }
    const presented = host.presentationTargets?.get(id);
    const main = windows.get("main") as RenderWindow;
    // A target of no size yet, such as a Window Texture, follows the Window's size.
    const fallback = presented?.canvas.width ? presented.canvas : (main.resize ?? main.size);
    const size = checkSize(state, {
      width: width ?? fallback.width,
      height: height ?? fallback.height,
    });
    if (presented) {
      presented.canvas.width = size.width;
      presented.canvas.height = size.height;
    }
    present(presented, state.session);
    windows.set(id, newWindow(id, size, presented));
    return {};
  },
});

const removeWindow = defineMethod({
  id: "render.remove_window",
  summary:
    "Removes a Window that render.add_window added, with its View Override, View Mode and ground grid; the main Window stays. The World is unchanged.",
  effect: "control",
  params: schema.object({ window: schema.string() }),
  result: schema.empty(),
  handle({ window: id }, app) {
    const state = rendererStateOf(app);
    if (id === "main") {
      throw new IcicleError("icicle.invalid_params", "The main Window cannot be removed.", {
        path: "window",
      });
    }
    const window = windowOf(app, state, id);
    window.presented?.unconfigure();
    window.own?.destroy();
    state.windows.delete(id);
    viewsOf(app).removeWindow(id);
    return {};
  },
});

const ready = defineMethod({
  id: "render.ready",
  summary: "Resolves once every pipeline requested so far has compiled or failed.",
  effect: "read",
  params: schema.empty(),
  result: schema.empty(),
  async handle(_, app) {
    await rendererOf(app).session.pipelines.ready();
    return {};
  },
});

const shadingModels = defineMethod({
  id: "render.shading_models",
  summary:
    'Lists every enabled Shading Model as "<id>@<version>" with the JSON Schema of a Material of it, and the one a new Material starts with: icicle.pbr where the App has the forward+ Render Path, else icicle.unlit. Answers without a GPU.',
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    models: schema.array(
      schema.object({ id: schema.string(), schema: schema.raw<JsonObject>({ type: "object" }) }),
    ),
    default: schema.string(),
  }),
  async handle(_, { registry }) {
    const models = registry
      .entries(ShadingModelKind)
      .filter((e) => e.enabled)
      .map(({ value: model }) => ({
        id: `${model.id}@${model.version}`,
        schema: materialJsonSchema(model),
      }));
    const forwardPlus = registry
      .entries(RenderPathKind)
      .some((e) => e.enabled && e.id === "icicle.forwardPlus");
    const start = forwardPlus ? "icicle.pbr@" : "icicle.unlit@";
    return { models, default: models.find((m) => m.id.startsWith(start))?.id ?? "" };
  },
});

const graphSnapshot = defineMethod({
  id: "render.graph_snapshot",
  summary:
    "The Graph Snapshot of the last frame, of a Step or a Redraw: its Views, passes with draw, dispatch and per-Draw-Bucket counts, resources, and each pipeline's status with why it failed.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<GraphSnapshot>({ type: "object" }),
  handle(_, app) {
    const state = stateOf(renderingRenderer(app));
    if (![...state.windows.values()].some((w) => w.target)) throw noFrameYet();
    return state.snapshot ?? state.graph.snapshot();
  },
});

const frameStats = defineMethod({
  id: "render.frame_stats",
  summary:
    "Frame rate, GPU frame time over the last second of window frames, and the GPU Session's Capability Tier: frames completed per second by the GPU, Driver frames requested per second, frames in flight, and the mean GPU time of a frame when the device can time it.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<RenderFrameStats>({ type: "object" }),
  handle(_, app) {
    const state = stateOf(liveRenderer(app));
    return { ...state.frameStats.read(), tier: state.session.tier };
  },
});

const deviceInfo = defineMethod({
  id: "render.device_info",
  summary:
    "The GPU the App renders on: its adapter's vendor, architecture, device and description and whether it is a software fallback, the native graphics API the Host names (`unknown` when it does not), and the GPU Session's Capability Tier.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<DeviceInfo>({ type: "object" }),
  handle(_, app) {
    const { session } = stateOf(liveRenderer(app));
    const info = (session.device as GPUDevice & { readonly adapterInfo?: GPUAdapterInfo })
      .adapterInfo;
    return {
      adapter: {
        vendor: info?.vendor ?? "",
        architecture: info?.architecture ?? "",
        device: info?.device ?? "",
        description: info?.description ?? "",
        fallback:
          (info as Optional<{ readonly isFallbackAdapter?: boolean }>)?.isFallbackAdapter ?? false,
      },
      backend: app.host.gpuBackend ?? "unknown",
      tier: session.tier,
    };
  },
});

// Neither fails while the render side rebuilds: a failed read would end an rpc.subscribe subscription.
const readGpuProfiles = defineMethod({
  id: "render.gpu_profiles",
  summary:
    "Reads the GPU times of the last 300 timed window frames from a cursor, each with its Step number, and each pass's time while pass timing is on; a frame's times come a few Steps after it.",
  effect: "read",
  params: schema.object({
    since: schema.optional(schema.integer()),
    limit: schema.optional(schema.integer()),
  }),
  result: schema.raw<GpuProfiles>({ type: "object" }),
  handle({ since = 0, limit = Infinity }, app) {
    const { session, gpuProfiles: log } = rendererStateOf(app);
    const oldest = log.count - log.kept.length;
    const from = Math.max(since, oldest);
    const given = log.kept.slice(from - oldest).slice(0, Math.max(0, limit));
    return {
      // Past the newest, the cursor is where the next one kept will be.
      cursor: Math.min(from + given.length, log.count),
      profiles: given,
      passTiming: log.passTiming,
      ...(!session.device.features.has("timestamp-query") && {
        gpuUnavailable: "unsupported" as const,
      }),
    };
  },
});

const setPassTiming = defineMethod({
  id: "render.set_pass_timing",
  summary:
    "Turns per-pass GPU timing of window frames on or off; off at first. Each timed pass costs two timestamp queries.",
  effect: "control",
  params: schema.object({ enabled: schema.boolean() }),
  result: schema.empty(),
  handle({ enabled }, app) {
    rendererStateOf(app).gpuProfiles.passTiming = enabled;
    return {};
  },
});

const pathSchema = {
  id: schema.string(),
  features: schema.array(schema.string()),
  options: schema.optional(schema.raw<Record<string, unknown>>({ type: "object" })),
};

/** The Render Path `id` as `render.set_path` last left it, as JSON. */
function pathOf(state: RendererState, id: string): RenderPathData {
  const path = state.paths.get(id);
  if (!path) {
    throw new IcicleError("icicle.unknown_name", `No Render Path "${id}" is registered.`, {
      path: "id",
      candidates: closest(id, [...state.paths.keys()]),
    });
  }
  const { features, options } = path;
  return { id, features: [...features], ...(options && { options }) };
}

const getPath = defineMethod({
  id: "render.get_path",
  summary: "A Render Path as data: the Render Features it enables and their options.",
  effect: "read",
  params: schema.object({ id: schema.string() }),
  result: schema.object(pathSchema),
  handle: ({ id }, app) => pathOf(rendererStateOf(app), id),
});

const setPath = defineMethod({
  id: "render.set_path",
  summary:
    "Replaces a registered Render Path's features and options; every View running it renders with them from the next frame.",
  effect: "control",
  params: schema.object(pathSchema),
  result: schema.object(pathSchema),
  handle({ id, features, options }, app) {
    const state = rendererStateOf(app);
    pathOf(state, id);
    features.forEach((feature, i) => {
      if (state.features.includes(feature)) return;
      throw new IcicleError(
        "icicle.unknown_name",
        `No Render Feature "${feature}" is registered.`,
        {
          path: `features.${i}`,
          candidates: closest(feature, state.features),
        },
      );
    });
    state.paths.set(id, options ? { id, features, options } : { id, features });
    return pathOf(state, id);
  },
});

/** The size of the window when the Host presents nowhere, as in a Headless run. */
export type RenderConfig = { readonly width: number; readonly height: number };

/**
 * The render side of the App: a GPU Session, the Render Graph of every registered Render Feature,
 * a frame of the Cameras' Views each Step, and the `render.*` Inspection Methods.
 */
export const RenderPlugin: Plugin<RenderConfig> = definePlugin<RenderConfig>({
  name: "icicle.render",
  requires: [RenderViewsPlugin],
  defaults: { width: 1280, height: 720 },
  register() {
    const debug = debugDraw();
    const outline = highlight();
    return [
      Renderer,
      SceneLighting,
      debug.feature,
      debug.method,
      outline.feature,
      outline.method,
      viewModeFeature,
      gridFeature,
      defineRenderFeature({
        id: "icicle.motion_vectors",
        create: ({ session, world }) =>
          createMotionVectorsFeature(session, world.resource(RenderViews) as RenderViews),
      }),
      defineRenderFeature({
        id: "icicle.upscale",
        create: ({ session, world, host }) =>
          createUpscaleFeature({
            session,
            views: world.resource(RenderViews) as RenderViews,
            upscaler: host?.upscaler,
            deltaTimeMs: () => {
              const dt = world.resource(Time)?.dt;
              return dt && dt > 0 ? dt * 1000 : 1000 / 60;
            },
          }),
      }),
      boundsMethod,
      screenshot,
      pick,
      pickRect,
      ready,
      graphSnapshot,
      frameStats,
      deviceInfo,
      readGpuProfiles,
      setPassTiming,
      thumbnailMethod,
      shadingModels,
      getPath,
      setPath,
      defineRenderFeature({
        id: "icicle.image",
        create: ({ world }) => imageCopyFeature(() => (world.resource(Renderer) as Renderer).pages),
      }),
      defineRenderFeature({
        id: "icicle.tonemap",
        create: ({ session, world }) =>
          compositeFeature(session, world.resource(RenderViews) as RenderViews),
      }),
      setWindowSize,
      setEnabled,
      addWindow,
      removeWindow,
      PerfCounterKind.define({
        id: "icicle.render.frames",
        read: (app) => app.world.resource(Renderer)?.frames ?? 0,
      }),
      PerfCounterKind.define({
        id: "icicle.render.draws",
        read: (app) => {
          const renderer = app.world.resource(Renderer);
          return renderer ? stateOf(renderer).draws : 0;
        },
      }),
      extractTargets,
      renderFrame,
    ];
  },
  async start({ registry, world, host, onStep }, { width, height }) {
    world.insertResource(SceneLighting, defaultLighting);
    const { gpu, gpuDevice } = host;
    if (!gpu && !gpuDevice) return;
    /** A GPU Session on the Host's Shared Device when it lends one, else on a device of its own. */
    const newSession = async (generation = 1) =>
      createGpuSession(gpuDevice ? await gpuDevice() : (gpu as GPU), { generation });
    // Writes between frames move the Change Feed cursor; a Step's or Redraw's own writes are in its frame.
    const feed = changeFeed(world);
    let stepped = feed.cursor();
    onStep(() => {
      stepped = feed.cursor();
    });
    const features = registry.entries(RenderFeatureKind);
    const paths = new Map(registry.entries(RenderPathKind).map((e) => [e.id, e.value]));
    const usage = GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC;
    const presented = host.presentationTargets?.get("main");
    const setups: Parameters<Renderer["onSession"]>[0][] = [];
    const notices: RendererState["notices"] = [];
    const size = presented?.canvas.width
      ? { width: presented.canvas.width, height: presented.canvas.height }
      : { width, height };
    // A target of no size yet, such as a Window Texture, takes the configured size.
    if (presented && !presented.canvas.width) {
      presented.canvas.width = size.width;
      presented.canvas.height = size.height;
    }
    const windows = new Map([["main", newWindow("main", size, presented)]]);
    const gpuProfiles: GpuProfileLog = { passTiming: false, kept: [], count: 0, rendered: -1 };
    let current: RendererState;

    /** The Renderer and its internal state for a new GPU Session, its Render Graph built by its first frame. */
    const open = (session: GpuSession): RendererState => {
      const sceneIdFeatures = new Set<string>();
      let graph: Optional<RenderGraph>;
      const buildGraph = (): RenderGraph => {
        const made = features.map(({ id, value, before, after }) => {
          const feature = "create" in value ? value.create({ session, world, host }) : value;
          if (feature.publishes?.includes("icicle.sceneId")) sceneIdFeatures.add(id);
          return {
            ...feature,
            id,
            before: [...(feature.before ?? []), ...before],
            after: [...(feature.after ?? []), ...after],
          } as RenderFeature;
        });
        return createRenderGraph(session, {
          features: [...made, pickFeature],
          disable: features.filter((f) => !f.enabled).map((f) => f.id),
        });
      };
      // sRGB, as the tonemap writes display-encoded colors, which Materials sample as linear ones.
      const pages = new TexturePages(session, {
        renderTargets: { format: "rgba8unorm-srgb", size: 1, layers: 1 },
        bindGroup: 1,
      });
      const textures = new TextureTable(pages.white);
      for (const w of windows.values()) {
        present(w.presented, session);
        Object.assign(w, { own: undefined, target: undefined });
      }
      const texture = (label: string, { width, height }: WindowSize) =>
        session.createTexture({ label, size: [width, height], format: "rgba8unorm", usage });
      const images = new Map<number, GPUTexture>();
      /** Each image's Texture Table entry as last placed, as JSON. */
      const placed = new Map<number, string>();
      const opened: Renderer = {
        session,
        pages,
        textures,
        paths,
        get enabled() {
          return state.enabled;
        },
        get rebuilding() {
          return state.rebuilding;
        },
        get frames() {
          return state.frames;
        },
        onSession: async (setup) => {
          setups.push(setup);
          await setup(current.renderer);
        },
      };
      const state: RendererState = {
        renderer: opened,
        session,
        rebuilding: false,
        failed: undefined,
        enabled: true,
        frames: 0,
        draws: 0,
        // biome-ignore lint/style/noRestrictedGlobals: Frame Stats measure the machine, never the World, on the Host clock when it has one.
        frameStats: createFrameStats(session, () => host.now?.() ?? performance.now(), {
          passTiming: () => gpuProfiles.passTiming,
          keep(profile) {
            gpuProfiles.kept.push(profile);
            gpuProfiles.count++;
            // shortcut: keeps the last 300 frames; raise it if a panel needs more history.
            if (gpuProfiles.kept.length > 300) gpuProfiles.kept.shift();
          },
        }),
        gpuProfiles,
        notices,
        get graph() {
          graph ??= buildGraph();
          return graph;
        },
        paths,
        windows,
        texture(w) {
          const { resize, presented } = w;
          w.resize = undefined;
          if (resize) w.size = resize;
          if (resize && presented) {
            presented.canvas.width = resize.width;
            presented.canvas.height = resize.height;
          } else if (resize) {
            w.own?.destroy();
            w.own = undefined;
          }
          if (!presented) {
            w.own ??= texture(w.id === "main" ? "window" : `window:${w.id}`, w.size);
            return w.own;
          }
          const current = presented.getCurrentTexture();
          w.size = { width: current.width, height: current.height };
          return current;
        },
        placeImages(sizes) {
          for (const [image, made] of images) {
            if (sizes.has(image)) continue;
            made.destroy();
            images.delete(image);
            placed.delete(image);
            textures.place(`icicle.image:${image}`, pages.white);
          }
          const entries = pages.placeImages([...sizes.values()]);
          const out = new Map<number, GPUTexture>();
          [...sizes].forEach(([image, [width, height]], i) => {
            let made = images.get(image);
            if (made?.width !== width || made.height !== height) {
              made?.destroy();
              made = texture(`icicle.image:${image}`, { width, height });
              images.set(image, made);
            }
            out.set(image, made);
            const entry = entries[i] as TextureTableEntry;
            const key = JSON.stringify(entry);
            if (placed.get(image) === key) return;
            placed.set(image, key);
            textures.place(`icicle.image:${image}`, entry);
          });
          return out;
        },
        get images() {
          return world.resource(RenderViews)?.targets.images ?? new Map();
        },
        // A View Override changes RenderViews between Steps, and a capture must render that.
        get views() {
          return world.resource(RenderViews)?.views ?? [];
        },
        stale: () => feed.cursor() !== stepped,
        snapshot: undefined,
        features: features.map((f) => f.id),
        sceneIdFeatures,
      };
      states.set(opened, state);
      // The whole render side is made again on a new device; the World never notices.
      void session.device.lost.then(({ reason, message }) => {
        lostDevices.add(session.device);
        if (disposed.has(world)) return;
        state.rebuilding = true;
        notices.push([
          "warn",
          "The GPU device was lost; rebuilding the render side on a new one.",
          { reason, message },
        ]);
        rebuilt = rebuilt.then(async () => {
          try {
            const next = await newSession(session.generation + 1);
            if (disposed.has(world)) return next.dispose();
            const { enabled, frames } = current;
            current = open(next);
            current.enabled = enabled;
            current.frames = frames;
            current.rebuilding = true;
            world.insertResource(Renderer, current.renderer);
            for (const setup of setups) await setup(current.renderer);
            if (!lostDevices.has(next.device)) current.rebuilding = false;
            notices.push([
              "info",
              `The render side was rebuilt on GPU Session generation ${next.generation}.`,
            ]);
          } catch (e) {
            current.rebuilding = false;
            current.failed = (e as Error).message;
            notices.push(["error", `Rebuilding the render side failed: ${current.failed}`]);
          }
        });
      });
      return state;
    };
    let rebuilt = Promise.resolve();
    current = open(await newSession());
    world.insertResource(
      RenderViews,
      createRenderViews({ windows: new Map(), paths: [] }, windows, {
        upscaler: host.upscaler,
        adapterInfo: (
          current.session.device as GPUDevice & { readonly adapterInfo?: GPUAdapterInfo }
        ).adapterInfo,
      }),
    );
    world.insertResource(Renderer, current.renderer);
    // A Renderer that submits no frames never holds the Driver back.
    world.insertResource(FramePacing, {
      ready: () => down(current) || !current.enabled || current.frameStats.ready(),
    });
  },
  dispose({ world }) {
    disposed.add(world);
    world.resource(Renderer)?.session.dispose();
  },
});

/** Worlds whose App was disposed, so their device's loss is no reason to rebuild. */
const disposed = new WeakSet<World>();
/** Devices that were lost. */
const lostDevices = new WeakSet<GPUDevice>();
