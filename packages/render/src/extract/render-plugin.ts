import {
  type App,
  changeFeed,
  closest,
  defineKind,
  definePlugin,
  type Entity,
  Extract,
  FramePacing,
  type Host,
  IcicleError,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type JsonObject,
  type JsonValue,
  type Kind,
  type LogLevel,
  logger,
  type ObjectResource,
  objectResource,
  PerfCounterKind,
  type Plugin,
  type PresentationTarget,
  query,
  RedrawRequest,
  Render,
  ResourceKind,
  read,
  SceneId,
  StepNumber,
  schema,
  system,
  Time,
  type World,
  world,
} from "@icicle-engine/core";
import {
  type CapabilityTier,
  createFrameStats,
  createGpuSession,
  createRenderGraph,
  type FrameStats,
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
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable, type TextureTableEntry } from "../textures/texture-table.ts";
import { Camera, type CameraView } from "./camera.ts";
import { type DebugShape, debugDraw } from "./debug-draw.ts";
import { gridFeature, setGrid } from "./grid.ts";
import { highlight } from "./highlight.ts";
import { imageCopyFeature, withImageCopies } from "./image-targets.ts";
import { MeshExtract } from "./mesh-renderer.ts";
import { fnv1a, pngBase64, previewSize, type Rgba, shrink } from "./preview.ts";
import { SpritePool } from "./sprites.ts";
import { thumbnailMethod } from "./thumbnails.ts";
import { forgetWindowMode, ViewModePlugin } from "./view-mode.ts";
import { viewModeFeature } from "./view-mode-feature.ts";
import { ViewOverridePlugin, viewOverrides } from "./view-override.ts";
import { knownWindow, RenderViews, RenderViewsPlugin, viewsOf, windowParam } from "./views.ts";

/** What a Render Feature factory makes its feature from. */
export interface RenderFeatureContext {
  readonly session: GpuSession;
  readonly world: World;
}

/**
 * A Render Feature that needs the App's GPU Session: RenderPlugin calls `create` once, when the
 * first frame builds the Render Graph, after every Plugin's `start`.
 */
export interface RenderFeatureFactory {
  readonly id: string;
  create(context: RenderFeatureContext): RenderFeature;
}

/** Render Features: Plugins add, replace, disable and order them by id. */
export const RenderFeatureKind: Kind<RenderFeature | RenderFeatureFactory> = defineKind<
  RenderFeature | RenderFeatureFactory
>("icicle.renderFeature", { verbs: ["add", "replace", "disable", "order"] });

/** Render Paths by the name Cameras run them under; `render.set_path` changes them at run time. */
export const RenderPathKind: Kind<RenderPath> = defineKind<RenderPath>("icicle.renderPath", {
  verbs: ["add", "replace"],
});

/** The GPU Frame Profiles `render.gpu_profiles` reads, and whether `render.set_pass_timing` turned pass timing on. */
export interface GpuProfileLog {
  passTiming: boolean;
  /** The last 300 kept, oldest first. */
  readonly kept: GpuFrameProfile[];
  /** How many were ever kept: one past the cursor of the newest. */
  count: number;
  /** The Step number of the last frame Render ran for: a Redraw runs again under the same one. */
  rendered: number;
}

/**
 * The render side's state: what the last Step's Extract handed it and the frame it rendered. A
 * device loss replaces it with one on a new GPU Session.
 */
export interface Renderer {
  readonly host: Host;
  readonly session: GpuSession;
  /** From a device loss until every Session Setup has run on the new GPU Session; no frame renders meanwhile. */
  rebuilding: boolean;
  /** Why rebuilding after a device loss failed; no frame renders once it is set. */
  failed: string | undefined;
  /** Whether Steps render a frame, as `render.set_enabled` last left it; true at first. */
  enabled: boolean;
  /** How many frames Steps have rendered, as the perf counter `icicle.render.frames` reads. */
  frames: number;
  /** The draws of the last frame a Step rendered, as the perf counter `icicle.render.draws` reads. */
  draws: number;
  /** Frame Stats of the frames Steps render on this GPU Session. */
  readonly frameStats: FrameStatsCollector;
  /** The GPU Frame Profiles of window frames since the App started; survives a device loss. */
  readonly gpuProfiles: GpuProfileLog;
  /**
   * Adds a Session Setup: runs `setup` with this Renderer, and after each device loss with the new
   * one before it renders a frame, in the order setups were added. Render-side state made from the
   * GPU Session belongs in one, so it is made again on the new device. Steps run while one awaits.
   */
  onSession(setup: (renderer: Renderer) => void | Promise<void>): Promise<void>;
  /** What happened to the GPU Session, for the next Step to log. */
  readonly notices: [LogLevel, string, JsonValue?][];
  /** Built by the first frame, which makes every factory's Render Feature. */
  readonly graph: RenderGraph;
  /** The Texture Pages every Render Path samples through, bound at `@group(1)`. */
  readonly pages: TexturePages;
  /** Texture Handles of the Textures resident in `pages`; one not loaded yet samples as white. */
  readonly textures: TextureTable;
  /** The Render Paths by id, as `render.set_path` last left them. */
  readonly paths: Map<string, RenderPath>;
  /** Every Window in the order they were added, `main` first; survives a device loss. */
  readonly windows: Map<string, RenderWindow>;
  /** The Window's texture this frame, taking a pending resize; acquires the canvas texture. */
  texture(window: RenderWindow): GPUTexture;
  /**
   * The textures Views onto each image of `sizes` render to this frame, by image number in the order
   * of their render-target pages, each made again when its size changes. Texture Handle
   * `icicle.image:<image>` samples the image's page; an image left out samples as white again.
   */
  placeImages(sizes: ReadonlyMap<number, readonly [number, number]>): Map<number, GPUTexture>;
  /** The images of the last Step's Views, as `placeImages` gave them. */
  readonly images: ReadonlyMap<number, GPUTexture>;
  /** The last rendered Step's Views as RenderViews holds them, onto each Window's `target`. */
  readonly views: readonly CameraView[];
  /** Whether the World changed since the last Step completed, so a capture of its frame lags it. */
  stale(): boolean;
  /** The last Step's Graph Snapshot, kept before a capture renders the frame again. */
  snapshot: GraphSnapshot | undefined;
  /** Every registered Render Feature id. */
  readonly features: readonly string[];
  /** Registered Render Features that publish `icicle.sceneId`, known once `graph` is built. */
  readonly sceneIdFeatures: ReadonlySet<string>;
  /**
   * While `render.pick` renders: the texels to copy out of Views' `icicle.sceneId`, 4 bytes each,
   * then out of their `icicle.sceneDepth` where they publish one, 4 bytes each after those.
   */
  pick: { readonly buffer: GPUBuffer; readonly texels: readonly PickTexel[] } | undefined;
}

/** One Window of the App: a canvas the Host presents, or a texture of its own. */
export interface RenderWindow {
  readonly id: string;
  size: WindowSize;
  /** What render.set_window_size asked for, until the next frame takes it. */
  resize: WindowSize | undefined;
  /** As render.set_enabled {window} last left it; true at first. */
  enabled: boolean;
  readonly presented: PresentationTarget | undefined;
  /** The texture of its own when nothing presents it; made again on each GPU Session. */
  own: GPUTexture | undefined;
  /** The texture its Views rendered to in the last frame; undefined when it had none. */
  target: GPUTexture | undefined;
}

/** An enabled Window that has rendered nothing yet. */
const newWindow = (
  id: string,
  size: WindowSize,
  presented: PresentationTarget | undefined,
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
export const maxWindows = 4;

const windowId = /^[a-z0-9][a-z0-9-]{0,31}$/;

/** Configures a Window's canvas for the frames of `session`. */
function present(presented: PresentationTarget | undefined, { device }: GpuSession): void {
  const usage = GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC;
  presented?.configure({ device, format: "rgba8unorm", usage });
}

interface PickTexel {
  readonly view: CameraView;
  readonly x: number;
  readonly y: number;
}

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /**
     * r32uint, one Pick ID per pixel: 0 for nothing, else a slot + 1, with the high bit set for a
     * Sprite Pool slot and clear for an Instance Pool slot.
     */
    "icicle.sceneId": GraphTexture;
  }
}

const spriteBit = 0x80000000;

/** A texture View `view` published as `name`, or undefined when it has none. */
function publishedIn(graph: GraphBuilder, name: string, view: string): GraphTexture | undefined {
  try {
    return graph.published(name, view) as GraphTexture;
  } catch {
    return undefined;
  }
}

/** The texel of `texture`, which a View renders over its whole size, under a pick's window pixel. */
function texelOf(texture: GPUTexture, { view, x, y }: PickTexel): [number, number] {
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
 * `icicle.sceneDepth` where it has one, 0 where it has none.
 */
const pickFeature = (renderer: () => Renderer | undefined): ViewFeature => ({
  id: "icicle.pick",
  setup(graph) {
    const pick = renderer()?.pick;
    if (!pick) return;
    const { texels } = pick;
    const ids = texels.map((t) => graph.published("icicle.sceneId", t.view.id));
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
    const reads = [...ids, ...(row ? [row] : [])].map((t) => [t, "copy-src"] as const);
    graph.copyPass("pick", { reads, writes: [[out, "copy-dst"]] }, (encoder, r) => {
      const buffer = r.buffer(out);
      texels.forEach((texel, i) => {
        const texture = r.texture(ids[i] as GraphTexture);
        const origin = texelOf(texture, texel);
        encoder.copyTextureToBuffer({ texture, origin }, { buffer, offset: 4 * i }, [1, 1]);
      });
      if (row) {
        const destination = { buffer, offset: 4 * texels.length };
        encoder.copyTextureToBuffer({ texture: r.texture(row) }, destination, [texels.length, 1]);
      }
    });
    graph.output(out);
  },
});

export const Renderer: ObjectResource<Renderer> = objectResource<Renderer>("icicle.Renderer", 1, {
  state: false,
});

const cameras = query([read(Camera)]);

/**
 * Hands the View list this frame's texture of each enabled Window that has Views, the Cameras'
 * images and the Render Paths as they are now. A Window other than `main` has Views only with a
 * View Override.
 */
const extractTargets = system("icicle.render.targets", { world: world() }, ({ world }) => {
  const [renderer, views] = [world.resource(Renderer), world.resource(RenderViews)];
  if (!renderer || !views) return;
  if (down(renderer) || !renderer.enabled) {
    views.enabled = false;
    views.targets = { windows: new Map(), paths: [] };
    return;
  }
  views.enabled = true;
  const overrides = viewOverrides(world);
  const windows = new Map<string, GPUTexture>();
  for (const w of renderer.windows.values()) {
    if (w.enabled && (w.id === "main" || overrides.has(w.id))) {
      windows.set(w.id, renderer.texture(w));
    }
  }
  const main = renderer.windows.get("main") as RenderWindow;
  const fallback = main.resize ?? main.size;
  const max = renderer.session.device.limits.maxTextureDimension2D;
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
  const images = renderer.placeImages(
    new Map(ordered.map(([image, { width, height }]) => [image, [width, height]])),
  );
  views.targets = { windows, images, paths: [...renderer.paths.values()] };
});

const renderFrame = system(
  "icicle.render.frame",
  { world: world(), log: logger() },
  ({ world, log }) => {
    const [renderer, views] = [world.resource(Renderer), world.resource(RenderViews)];
    if (!(renderer && views)) return;
    for (const [level, msg, data] of renderer.notices.splice(0)) log[level](msg, data);
    const step = world.resource(StepNumber)?.value ?? -1;
    // A Redraw keeps the Step's number, and timing it would keep a second profile under that number.
    const redraw = step === renderer.gpuProfiles.rendered;
    renderer.gpuProfiles.rendered = step;
    if (down(renderer) || !renderer.enabled) return;
    for (const w of renderer.windows.values()) w.target = views.targets.windows.get(w.id);
    renderer.graph.render(
      withImageCopies(views.views, renderer.images),
      redraw ? undefined : renderer.frameStats.frame(step),
    );
    renderer.frames++;
    renderer.draws = renderer.graph.snapshot().passes.reduce((n, p) => n + p.draws, 0);
    renderer.snapshot = undefined;
    // A pipeline this frame first requested draws nothing until compiled, so a paused App redraws then.
    const { pipelines } = renderer.session;
    if (pipelines.entries().some(([, p]) => p.status === "pending")) {
      void pipelines.ready().then(() => world.resource(RedrawRequest)?.request());
    }
  },
);

function rendererOf(app: App): Renderer {
  const renderer = app.world.resource(Renderer);
  if (!renderer) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return renderer;
}

/** Whether the render side is on no live device: rebuilding, or failed to rebuild. */
const down = ({ rebuilding, failed }: Renderer): boolean => rebuilding || failed !== undefined;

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
  const renderer = rendererOf(app);
  if (down(renderer)) throw lost(renderer.failed);
  return renderer;
}

/** Fails with icicle.bad_state unless the render side is live and enabled. */
function rendering(renderer: Renderer): void {
  if (down(renderer)) throw lost(renderer.failed);
  if (!renderer.enabled) {
    throw new IcicleError("icicle.bad_state", "Rendering is disabled.", {
      hint: 'Call render.set_enabled {"enabled": true}, then app.step.',
    });
  }
}

/** The Window `id`, `main` by default; icicle.unknown_name when there is none. */
function windowOf(app: App, renderer: Renderer, id = "main"): RenderWindow {
  return renderer.windows.get(knownWindow(viewsOf(app), id)) as RenderWindow;
}

const noFrameYet = () =>
  new IcicleError("icicle.bad_state", "No Step has rendered a frame yet.", {
    hint: "Call app.step first.",
  });

/** The texture of `window` in the last Step's frame. */
function lastTarget(renderer: Renderer, window: RenderWindow): GPUTexture {
  rendering(renderer);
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
  renderer: Renderer,
  view: CameraView | undefined,
  window: string | undefined,
): RenderWindow {
  if (view?.window !== undefined && window !== undefined && view.window !== window) {
    throw new IcicleError(
      "icicle.invalid_params",
      `View "${view.id}" renders to Window "${view.window}", not "${window}".`,
      { path: "view" },
    );
  }
  return windowOf(app, renderer, view?.window ?? window);
}

/** What a capture's result adds when the World changed since the frame it shows. */
function lag(app: App, renderer: Renderer): { stale: true; hint: string } | undefined {
  if (!renderer.stale()) return undefined;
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
function renderAgain(
  renderer: Renderer,
  window: RenderWindow,
  pick?: Renderer["pick"],
): GPUTexture {
  const target = lastTarget(renderer, window);
  const { session, graph, views } = renderer;
  renderer.snapshot ??= graph.snapshot();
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
    ? [{ id: "pick", path: { id: "icicle.pick", features: ["icicle.pick"] }, target: texture }]
    : [];
  renderer.pick = pick;
  try {
    graph.render([...withImageCopies(again, renderer.images), ...extra]);
  } finally {
    renderer.pick = undefined;
  }
  return texture;
}

/**
 * Renders the last Step's frame again once every pipeline it requests has settled, so it shows
 * render-side state set since the Step, such as a Highlight whose pipeline it requests first.
 */
async function capture(
  renderer: Renderer,
  window: RenderWindow,
  pick?: Renderer["pick"],
): Promise<GPUTexture> {
  const { pipelines } = renderer.session;
  // A frame requests its pipelines as it renders; once they settle, the next one draws with them.
  for (let attempt = 0; ; attempt++) {
    const texture = renderAgain(renderer, window, pick);
    const pending = pipelines.entries().some(([, p]) => p.status === "pending");
    // shortcut: gives up after 3 frames in case each requests new pipelines; none does so far.
    if (!pending || attempt === 2) return texture;
    texture.destroy();
    await pipelines.ready();
  }
}

/** The last Step's View `id`, as `render.view_info` lists it. */
function viewOf(renderer: Renderer, id: string): CameraView {
  rendering(renderer);
  const view = renderer.views.find((v) => v.id === id);
  if (!view) {
    throw new IcicleError("icicle.unknown_name", `The last frame has no View "${id}".`, {
      path: "view",
      candidates: closest(
        id,
        renderer.views.map((v) => v.id),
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

/** What `render.screenshot` wrote, and statistics of its pixels. */
export interface Screenshot {
  readonly name: string;
  /** The Step that rendered the frame, as `app.step` counts. */
  readonly frame: number;
  readonly view: string;
  /** The Window it shows; null for a View onto an image. */
  readonly window: string | null;
  readonly path: string;
  readonly width: number;
  readonly height: number;
  readonly pixelHash: string;
  /** Every pixel is the same color. */
  readonly likelyBlank: boolean;
  /** Mean RGBA, each 0 to 255. */
  readonly meanColor: readonly number[];
  /**
   * The pipelines requested so far that failed, by Graph Snapshot key, with why; absent when none
   * did. What they draw is missing from the frame or drawn in the error color.
   */
  readonly failedPipelines?: Readonly<Record<string, readonly ShaderDiagnostic[]>> | undefined;
  /** The World changed since the frame; absent when it did not. */
  readonly stale?: true | undefined;
  /** What to do to see the World as it is now; given with `stale`. */
  readonly hint?: string | undefined;
  /** With `inline: "preview"`: the image scaled down to fit `previewSize`, as a base64 PNG. */
  readonly preview?:
    | { readonly width: number; readonly height: number; readonly base64: string }
    | undefined;
}

type ScreenshotParams = {
  name?: string | undefined;
  path?: string | undefined;
  view?: string | undefined;
  window?: string | undefined;
  inline?: "preview" | undefined;
};

const previewSide = schema.raw<number>({ type: "integer", minimum: 1, maximum: previewSize });

const screenshot: InspectionMethod<ScreenshotParams, Screenshot> = inspectionMethod({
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
    const renderer = rendererOf(app);
    const { host } = renderer;
    if (!host.writeImage) {
      throw new IcicleError("icicle.bad_state", "The Host cannot write files.");
    }
    // Time counts the Step once it ends, so this is the Step that rendered the frame.
    const { frame } = app.world.resource(Time);
    const view = params.view === undefined ? undefined : viewOf(renderer, params.view);
    const window = windowFor(app, renderer, view, params.window);
    const captured = await capture(renderer, window);
    // A View onto an image renders into that image's texture, which the capture renders again too.
    const texture = view && view.window === undefined ? view.target : captured;
    const region = view?.viewport ?? ([0, 0, captured.width, captured.height] as const);
    const [, , width, height] = region;
    const data = await readPixels(renderer.session, texture, region);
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
    const failed = renderer.session.pipelines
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
      ...lag(app, renderer),
      ...(params.inline === "preview" && { preview: await preview({ width, height, data }) }),
    };
  },
});

async function preview(image: Rgba): Promise<NonNullable<Screenshot["preview"]>> {
  const small = shrink(image);
  return { width: small.width, height: small.height, base64: await pngBase64(small) };
}

/**
 * The Entity a Pick ID points to, its Scene Id if it has one, and the world-space point hit where
 * the View has depth.
 */
export interface Picked {
  readonly entity: Entity;
  readonly sceneId?: string | undefined;
  readonly point?: [number, number, number] | undefined;
}

/** A pick on a frame the World changed since: what the frame shows, `entity` null for nothing. */
export interface StalePick {
  readonly entity: Entity | null;
  readonly sceneId?: string | undefined;
  readonly point?: [number, number, number] | undefined;
  readonly stale: true;
  readonly hint: string;
}

/** The Entity whose slot `id` names, alive and still in that pool slot since the last Extract. */
function pickedEntity(world: World, id: number): Picked | null {
  const slot = (id & ~spriteBit) - 1;
  const entity =
    id & spriteBit
      ? world.resource(SpritePool)?.entityOf(slot)
      : world.resource(MeshExtract)?.instances.entityOf(slot);
  if (entity === undefined || !world.alive(entity)) return null;
  const sceneId = world.get(entity, SceneId);
  return sceneId === undefined ? { entity } : { entity, sceneId };
}

type Pick = Picked | StalePick | null;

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
  window?: string | undefined;
  view?: string | undefined;
};

const pick: InspectionMethod<PickParams, Pick> = inspectionMethod({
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
    const renderer = rendererOf(app);
    const picked = await pickAt(app, renderer, params);
    const behind = lag(app, renderer);
    return behind ? { ...(picked ?? { entity: null }), ...behind } : picked;
  },
});

async function pickAt(app: App, renderer: Renderer, { x, y, view, ...params }: PickParams) {
  const only = view === undefined ? undefined : viewOf(renderer, view);
  const window = windowFor(app, renderer, only, params.window);
  const target = only?.target ?? lastTarget(renderer, window);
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
  const texels = renderer.views
    .filter((v) => only === undefined || v === only)
    .filter(
      ({ target: t, viewport: [vx, vy, vw, vh], path }) =>
        t === target &&
        x >= vx &&
        x < vx + vw &&
        y >= vy &&
        y < vy + vh &&
        path.features.some((f) => renderer.sceneIdFeatures.has(f)),
    )
    .reverse()
    .map((view) => ({ view, x, y }));
  if (texels.length === 0) return null;
  const buffer = renderer.session.device.createBuffer({
    label: "pick readback",
    size: 8 * texels.length,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  (await capture(renderer, window, { buffer, texels })).destroy();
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

/** The world-space point at a pick's window pixel, `depth` deep in its View's clip space. */
function unproject({ view, x, y }: PickTexel, depth: number): [number, number, number] {
  const [vx, vy, vw, vh] = view.viewport;
  const ndc = [((x - vx + 0.5) / vw) * 2 - 1, 1 - ((y - vy + 0.5) / vh) * 2, depth] as const;
  return project(multiply(fromAffine(view.transform), invert(view.projection)), ndc);
}

type WindowSize = { width: number; height: number };

/** `size`, failing with icicle.invalid_params unless each side is in [1, the device's largest texture]. */
function checkSize(renderer: Renderer, size: WindowSize): WindowSize {
  const max = renderer.session.device.limits.maxTextureDimension2D;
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

type SetWindowSizeParams = WindowSize & { window?: string | undefined };

const setWindowSize: InspectionMethod<SetWindowSizeParams, Record<never, never>> = inspectionMethod(
  {
    id: "render.set_window_size",
    summary:
      "Resizes a Window, the `main` Window by default, in pixels, from the next frame; the Views on it get viewports and projections for the new size. The World is unchanged.",
    effect: "control",
    params: schema.object({ ...windowParam, width: schema.integer(), height: schema.integer() }),
    result: schema.object({}),
    handle({ window, width, height }, app) {
      const renderer = rendererOf(app);
      const size = checkSize(renderer, { width, height });
      windowOf(app, renderer, window).resize = size;
      return {};
    },
  },
);

type SetEnabledParams = { enabled: boolean; window?: string | undefined };

const setEnabled: InspectionMethod<SetEnabledParams, Record<never, never>> = inspectionMethod({
  id: "render.set_enabled",
  summary:
    "Stops or restarts rendering. While disabled, Steps run as before but render no frame and submit no GPU work, and render.screenshot, render.pick and render.graph_snapshot fail with icicle.bad_state; enabled again, the next Step renders. With window, stops or restarts only that Window: while disabled it has no View and leaves its canvas showing its last frame, and render.screenshot and render.pick of it fail with icicle.bad_state. The World is unchanged.",
  effect: "control",
  params: schema.object({ enabled: schema.boolean(), ...windowParam }),
  result: schema.object({}),
  handle({ enabled, window }, app) {
    const renderer = rendererOf(app);
    if (window === undefined) renderer.enabled = enabled;
    else windowOf(app, renderer, window).enabled = enabled;
    return {};
  },
});

type AddWindowParams = { window: string; width?: number | undefined; height?: number | undefined };

const addWindow: InspectionMethod<AddWindowParams, Record<never, never>> = inspectionMethod({
  id: "render.add_window",
  summary: `Adds a Window: it presents to the canvas the Host gives that id, else renders to a texture of its own, sized width by height pixels, by default the canvas's size, else the main Window's. It has no View until render.set_view_override gives it one, and every render.* method that takes window reaches it. Does nothing when the App has a Window by that id. An App has at most ${maxWindows} Windows, main among them. The World is unchanged.`,
  effect: "control",
  params: schema.object({
    /** Lowercase letters, digits and hyphens, at most 32, not starting with a hyphen. */
    window: schema.string(),
    width: schema.optional(schema.integer()),
    height: schema.optional(schema.integer()),
  }),
  result: schema.object({}),
  handle({ window: id, width, height }, app) {
    const renderer = liveRenderer(app);
    const { windows, host } = renderer;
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
    const fallback = presented?.canvas ?? main.resize ?? main.size;
    const size = checkSize(renderer, {
      width: width ?? fallback.width,
      height: height ?? fallback.height,
    });
    if (presented) {
      presented.canvas.width = size.width;
      presented.canvas.height = size.height;
    }
    present(presented, renderer.session);
    windows.set(id, newWindow(id, size, presented));
    return {};
  },
});

const removeWindow: InspectionMethod<{ window: string }, Record<never, never>> = inspectionMethod({
  id: "render.remove_window",
  summary:
    "Removes a Window that render.add_window added, with its View Override, View Mode and ground grid; the main Window stays. The World is unchanged.",
  effect: "control",
  params: schema.object({ window: schema.string() }),
  result: schema.object({}),
  handle({ window: id }, app) {
    const renderer = rendererOf(app);
    if (id === "main") {
      throw new IcicleError("icicle.invalid_params", "The main Window cannot be removed.", {
        path: "window",
      });
    }
    const window = windowOf(app, renderer, id);
    window.presented?.unconfigure();
    window.own?.destroy();
    renderer.windows.delete(id);
    viewOverrides(app.world).delete(id);
    forgetWindowMode(app.world, id);
    const views = viewsOf(app);
    views.grids?.delete(id);
    views.views = views.views.filter((v) => v.window !== id);
    return {};
  },
});

const ready: InspectionMethod<Record<never, never>, Record<never, never>> = inspectionMethod({
  id: "render.ready",
  summary: "Resolves once every pipeline requested so far has compiled or failed.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({}),
  async handle(_, app) {
    await rendererOf(app).session.pipelines.ready();
    return {};
  },
});

export interface ShadingModels {
  /** Every enabled Shading Model, in Registry order, with the JSON Schema of a Material of it. */
  readonly models: { readonly id: string; readonly schema: JsonObject }[];
  /** The Shading Model a new Material starts with. */
  readonly default: string;
}

const shadingModels: InspectionMethod<Record<never, never>, ShadingModels> = inspectionMethod({
  id: "render.shading_models",
  summary:
    'Lists every enabled Shading Model as "<id>@<version>" with the JSON Schema of a Material of it, and the one a new Material starts with: icicle.pbr where the App has the forward+ Render Path, else icicle.unlit. Answers without a GPU.',
  effect: "read",
  params: schema.object({}),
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

const graphSnapshot: InspectionMethod<Record<never, never>, GraphSnapshot> = inspectionMethod({
  id: "render.graph_snapshot",
  summary:
    "The Graph Snapshot of the last frame, of a Step or a Redraw: its Views, passes with draw, dispatch and per-Draw-Bucket counts, resources, and each pipeline's status with why it failed.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<GraphSnapshot>({ type: "object" }),
  handle(_, app) {
    const renderer = rendererOf(app);
    rendering(renderer);
    if (![...renderer.windows.values()].some((w) => w.target)) throw noFrameYet();
    return renderer.snapshot ?? renderer.graph.snapshot();
  },
});

/** Frame Stats together with the active GPU Session's Capability Tier. */
export type RenderFrameStats = FrameStats & { readonly tier: CapabilityTier };

const frameStats: InspectionMethod<Record<never, never>, RenderFrameStats> = inspectionMethod({
  id: "render.frame_stats",
  summary:
    "Frame rate, GPU frame time over the last second of window frames, and the GPU Session's Capability Tier: frames completed per second by the GPU, Driver frames requested per second, frames in flight, and the mean GPU time of a frame when the device can time it.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<RenderFrameStats>({ type: "object" }),
  handle(_, app) {
    const renderer = liveRenderer(app);
    return { ...renderer.frameStats.read(), tier: renderer.session.tier };
  },
});

type GpuProfilesParams = { since?: number | undefined; limit?: number | undefined };
type GpuProfiles = {
  /** Counts every GPU Frame Profile kept since the App started, across device losses. */
  cursor: number;
  profiles: GpuFrameProfile[];
  /** Whether `render.set_pass_timing` turned pass timing on. */
  passTiming: boolean;
  /** Present when the device lacks timestamp-query, so no frame is ever timed. */
  gpuUnavailable?: "unsupported";
};

// Neither fails while the render side rebuilds: a failed read would end an rpc.subscribe subscription.
const readGpuProfiles: InspectionMethod<GpuProfilesParams, GpuProfiles> = inspectionMethod({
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
    const { session, gpuProfiles: log } = rendererOf(app);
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

const setPassTiming: InspectionMethod<
  { enabled: boolean },
  Record<never, never>
> = inspectionMethod({
  id: "render.set_pass_timing",
  summary:
    "Turns per-pass GPU timing of window frames on or off; off at first. Each timed pass costs two timestamp queries.",
  effect: "control",
  params: schema.object({ enabled: schema.boolean() }),
  result: schema.object({}),
  handle({ enabled }, app) {
    rendererOf(app).gpuProfiles.passTiming = enabled;
    return {};
  },
});

const pathSchema = {
  id: schema.string(),
  features: schema.array(schema.string()),
  options: schema.optional(schema.raw<Record<string, unknown>>({ type: "object" })),
};

type PathParams = {
  id: string;
  features: string[];
  options?: Record<string, unknown> | undefined;
};

/** The Render Path `id` as `render.set_path` last left it, as JSON. */
function pathOf(renderer: Renderer, id: string): PathParams {
  const path = renderer.paths.get(id);
  if (!path) {
    throw new IcicleError("icicle.unknown_name", `No Render Path "${id}" is registered.`, {
      path: "id",
      candidates: closest(id, [...renderer.paths.keys()]),
    });
  }
  const { features, options } = path;
  return { id, features: [...features], ...(options && { options }) };
}

const getPath: InspectionMethod<{ id: string }, PathParams> = inspectionMethod({
  id: "render.get_path",
  summary: "A Render Path as data: the Render Features it enables and their options.",
  effect: "read",
  params: schema.object({ id: schema.string() }),
  result: schema.object(pathSchema),
  handle: ({ id }, app) => pathOf(rendererOf(app), id),
});

const setPath: InspectionMethod<PathParams, PathParams> = inspectionMethod({
  id: "render.set_path",
  summary:
    "Replaces a registered Render Path's features and options; every View running it renders with them from the next frame.",
  effect: "control",
  params: schema.object(pathSchema),
  result: schema.object(pathSchema),
  handle({ id, features, options }, app) {
    const renderer = rendererOf(app);
    pathOf(renderer, id);
    features.forEach((feature, i) => {
      if (renderer.features.includes(feature)) return;
      throw new IcicleError(
        "icicle.unknown_name",
        `No Render Feature "${feature}" is registered.`,
        {
          path: `features.${i}`,
          candidates: closest(feature, renderer.features),
        },
      );
    });
    renderer.paths.set(id, options ? { id, features, options } : { id, features });
    return pathOf(renderer, id);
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
  requires: [RenderViewsPlugin, ViewOverridePlugin, ViewModePlugin],
  defaults: { width: 1280, height: 720 },
  build(app) {
    const debug = debugDraw(rendererOf);
    const outline = highlight(rendererOf);
    app
      .add(ResourceKind, Renderer)
      .add(RenderFeatureKind, debug.feature)
      .add(InspectionMethodKind, debug.method)
      .add(RenderFeatureKind, outline.feature)
      .add(InspectionMethodKind, outline.method)
      .add(RenderFeatureKind, viewModeFeature)
      .add(RenderFeatureKind, gridFeature)
      .add(InspectionMethodKind, setGrid)
      .add(InspectionMethodKind, screenshot)
      .add(InspectionMethodKind, pick)
      .add(InspectionMethodKind, ready)
      .add(InspectionMethodKind, graphSnapshot)
      .add(InspectionMethodKind, frameStats)
      .add(InspectionMethodKind, readGpuProfiles)
      .add(InspectionMethodKind, setPassTiming)
      .add(InspectionMethodKind, thumbnailMethod)
      .add(InspectionMethodKind, shadingModels)
      .add(InspectionMethodKind, getPath)
      .add(InspectionMethodKind, setPath)
      .add(RenderFeatureKind, {
        id: "icicle.image",
        create: ({ world }) => imageCopyFeature(() => (world.resource(Renderer) as Renderer).pages),
      })
      .add(RenderFeatureKind, {
        id: "icicle.tonemap",
        create: ({ session, world }) =>
          compositeFeature(session, world.resource(RenderViews) as RenderViews),
      })
      .add(InspectionMethodKind, setWindowSize)
      .add(InspectionMethodKind, setEnabled)
      .add(InspectionMethodKind, addWindow)
      .add(InspectionMethodKind, removeWindow)
      .add(PerfCounterKind, {
        id: "icicle.render.frames",
        read: (app) => app.world.resource(Renderer)?.frames ?? 0,
      })
      .add(PerfCounterKind, {
        id: "icicle.render.draws",
        read: (app) => app.world.resource(Renderer)?.draws ?? 0,
      })
      .addSystems(Extract, [extractTargets], { before: ["icicle.views.extract"] })
      .addSystems(Render, [renderFrame]);
  },
  async start({ registry, world, host, onStep }, { width, height }) {
    const { gpu } = host;
    if (!gpu) return;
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
    const notices: Renderer["notices"] = [];
    const size = presented
      ? { width: presented.canvas.width, height: presented.canvas.height }
      : { width, height };
    const windows = new Map([["main", newWindow("main", size, presented)]]);
    const gpuProfiles: GpuProfileLog = { passTiming: false, kept: [], count: 0, rendered: -1 };
    let renderer: Renderer;

    /** The Renderer of a new GPU Session, its Render Graph built by its first frame. */
    const open = (session: GpuSession): Renderer => {
      const sceneIdFeatures = new Set<string>();
      let graph: RenderGraph | undefined;
      const buildGraph = (): RenderGraph => {
        const made = features.map(({ id, value, before, after }) => {
          const feature = "create" in value ? value.create({ session, world }) : value;
          if (feature.publishes?.includes("icicle.sceneId")) sceneIdFeatures.add(id);
          return {
            ...feature,
            id,
            before: [...(feature.before ?? []), ...before],
            after: [...(feature.after ?? []), ...after],
          } as RenderFeature;
        });
        return createRenderGraph(session, {
          features: [...made, pickFeature(() => renderer)],
          disable: features.filter((f) => !f.enabled).map((f) => f.id),
        });
      };
      // sRGB, as the tonemap writes display-encoded colors, which Materials sample as linear ones.
      const pages = new TexturePages(session, {
        renderTargets: { format: "rgba8unorm-srgb", size: 1, layers: 1 },
        bindGroup: 1,
      });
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
        host,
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
        onSession: async (setup) => {
          setups.push(setup);
          await setup(renderer);
        },
        notices,
        get graph() {
          graph ??= buildGraph();
          return graph;
        },
        pages,
        textures: new TextureTable(pages.white),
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
            opened.textures.place(`icicle.image:${image}`, pages.white);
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
            opened.textures.place(`icicle.image:${image}`, entry);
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
        pick: undefined,
      };
      // The whole render side is made again on a new device; the World never notices.
      void session.device.lost.then(({ reason, message }) => {
        lostDevices.add(session.device);
        if (disposed.has(world)) return;
        opened.rebuilding = true;
        notices.push([
          "warn",
          "The GPU device was lost; rebuilding the render side on a new one.",
          { reason, message },
        ]);
        rebuilt = rebuilt.then(async () => {
          try {
            const next = await createGpuSession(gpu, { generation: session.generation + 1 });
            if (disposed.has(world)) return next.device.destroy();
            const { enabled, frames } = renderer;
            renderer = open(next);
            Object.assign(renderer, { enabled, frames });
            renderer.rebuilding = true;
            world.insertResource(Renderer, renderer);
            for (const setup of setups) await setup(renderer);
            if (!lostDevices.has(next.device)) renderer.rebuilding = false;
            notices.push([
              "info",
              `The render side was rebuilt on GPU Session generation ${next.generation}.`,
            ]);
          } catch (e) {
            renderer.rebuilding = false;
            renderer.failed = (e as Error).message;
            notices.push(["error", `Rebuilding the render side failed: ${renderer.failed}`]);
          }
        });
      });
      return opened;
    };
    let rebuilt = Promise.resolve();
    renderer = open(await createGpuSession(gpu));
    world.insertResource(RenderViews, {
      targets: { windows: new Map(), paths: [] },
      views: [],
      windows,
    });
    world.insertResource(Renderer, renderer);
    // A Renderer that submits no frames never holds the Driver back.
    world.insertResource(FramePacing, {
      ready: () => down(renderer) || !renderer.enabled || renderer.frameStats.ready(),
    });
  },
  dispose({ world }) {
    disposed.add(world);
    world.resource(Renderer)?.session.device.destroy();
  },
});

/** Worlds whose App was disposed, so their device's loss is no reason to rebuild. */
const disposed = new WeakSet<World>();
/** Devices that were lost. */
const lostDevices = new WeakSet<GPUDevice>();

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.screenshot": { params: ScreenshotParams; result: Screenshot };
    "render.pick": { params: PickParams; result: Pick };
    "render.ready": { params: Record<never, never>; result: Record<never, never> };
    "render.shading_models": { params: Record<never, never>; result: ShadingModels };
    "render.graph_snapshot": { params: Record<never, never>; result: GraphSnapshot };
    "render.frame_stats": { params: Record<never, never>; result: RenderFrameStats };
    "render.gpu_profiles": { params: GpuProfilesParams; result: GpuProfiles };
    "render.set_pass_timing": { params: { enabled: boolean }; result: Record<never, never> };
    "render.get_path": { params: { id: string }; result: PathParams };
    "render.set_path": { params: PathParams; result: PathParams };
    "render.set_window_size": { params: SetWindowSizeParams; result: Record<never, never> };
    "render.set_enabled": { params: SetEnabledParams; result: Record<never, never> };
    "render.add_window": { params: AddWindowParams; result: Record<never, never> };
    "render.remove_window": { params: { window: string }; result: Record<never, never> };
    "render.debug_draw": {
      params: { layer: string; shapes: DebugShape[] | null; windows?: string[] | undefined };
      result: Record<never, never>;
    };
  }
}
