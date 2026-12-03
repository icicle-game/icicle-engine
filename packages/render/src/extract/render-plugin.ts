import {
  changeFeed,
  createFeed,
  defineMethod,
  definePlugin,
  defineSystem,
  type Entity,
  Extract,
  FramePacing,
  IcicleError,
  invalidParams,
  type JsonObject,
  logger,
  type Optional,
  PerfCounterKind,
  type Plugin,
  type PresentationTarget,
  query,
  RedrawRequest,
  Render,
  read,
  StepNumber,
  schema,
  Time,
  unknownName,
  type World,
  world,
} from "@icicle-engine/core";
import {
  createFrameStats,
  createGpuSession,
  createRenderGraph,
  type GpuSession,
  type GraphSnapshot,
  type GraphTexture,
  type RenderFeature,
  type RenderGraph,
} from "@icicle-engine/gpu";
import { compositeFeature } from "../features/composite.ts";
import { skyFeature } from "../features/sky.ts";
import { materialJsonSchema } from "../materials/material.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import type {
  DeviceInfo,
  GpuProfiles,
  RenderFrameStats,
  RenderLightingInfo,
  RenderPathData,
  RenderPathsInfo,
} from "../protocol.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable, type TextureTableEntry } from "../textures/texture-table.ts";
import { createMotionVectorsFeature } from "../upscale/motion-vectors.ts";
import { createUpscaleFeature } from "../upscale/upscale-feature.ts";
import { boundsMethod } from "./bounds.ts";
import { Camera } from "./camera.ts";
import { pick, pickFeature, pickRect, screenshot } from "./capture.ts";
import { debugDraw } from "./debug-draw.ts";
import { gridFeature } from "./grid.ts";
import { highlight } from "./highlight.ts";
import { imageCopyFeature, withImageCopies } from "./image-targets.ts";
import {
  type DefinedRenderFeature,
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type RenderFeatureContext,
  type RenderFeatureFactory,
  RenderFeatureKind,
  RenderPathKind,
} from "./render-feature.ts";
import {
  down,
  type GpuProfileLog,
  liveRenderer,
  lost,
  noFrameYet,
  Renderer,
  type RendererState,
  type RenderWindow,
  rendererOf,
  rendererStateOf,
  renderingRenderer,
  stateOf,
  states,
  type WindowSize,
  windowOf,
} from "./renderer.ts";
import {
  defaultLighting,
  ExtractedLighting,
  frameInputs,
  SceneLighting,
} from "./scene-lighting.ts";
import {
  createScreenOverlay,
  createScreenText,
  type ScreenLayouts,
  setScreenLayout,
} from "./screen-overlay.ts";
import { thumbnailMethod } from "./thumbnails.ts";
import { viewModeFeature } from "./view-mode-feature.ts";
import {
  createRenderViews,
  RenderViews,
  RenderViewsPlugin,
  viewsOf,
  windowParam,
} from "./views.ts";

export {
  type DefinedRenderFeature,
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type RenderFeatureContext,
  type RenderFeatureFactory,
  RenderFeatureKind,
  RenderPathKind,
};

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
function present(
  presented: Optional<PresentationTarget>,
  { device }: GpuSession,
  format: GPUTextureFormat,
): void {
  const usage = GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC;
  presented?.configure({ device, format, usage, alphaMode: "opaque" });
}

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
        if (w.presented && (w.presented.canvas.width === 0 || w.presented.canvas.height === 0)) {
          continue;
        }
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
    if (down(state) || !state.enabled) return;
    for (const w of state.windows.values()) w.target = views.targets.windows.get(w.id);
    const advances = !views.redraws(world);
    state.graph.render(withImageCopies(views.views, state.images), {
      advances,
      stats: state.frameStats,
      // A Redraw keeps the Step's number, so it would keep a duplicate GPU Frame Profile under it.
      step: advances ? world.resource(StepNumber)?.value : undefined,
    });
    state.screen.draw(
      [...state.windows.values()].flatMap((window) => {
        const { target } = window;
        const rendered = views.views.some((v) => v.target === target);
        return target ? [{ window, target, rendered }] : [];
      }),
    );
    for (const w of state.windows.values()) {
      if (w.target) w.presented?.present?.();
    }
    if (advances) views.frameRendered(world);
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

/** `size`, failing with icicle.invalid_params unless each side is in [1, the device's largest texture]. */
function checkSize(state: RendererState, size: WindowSize): WindowSize {
  const max = state.session.device.limits.maxTextureDimension2D;
  for (const key of ["width", "height"] as const) {
    if (size[key] < 1 || size[key] > max) {
      throw invalidParams(key, `must be in [1, ${max}]`);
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
      throw invalidParams("window", `must match ${windowId.source}`);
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
    present(
      presented,
      state.session,
      host.name === "desktop"
        ? (host.gpu?.getPreferredCanvasFormat?.() ?? "bgra8unorm")
        : "rgba8unorm",
    );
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
      throw invalidParams("window", "is the main Window, which cannot be removed");
    }
    const window = windowOf(app, state, id);
    window.presented?.unconfigure();
    window.own?.destroy();
    state.windows.delete(id);
    state.screenLayouts.delete(id);
    state.screen.forget(id);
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
    limit: schema.optional(schema.integer(1)),
  }),
  result: schema.raw<GpuProfiles>({ type: "object" }),
  handle({ since, limit }, app) {
    const { session, gpuProfiles: log } = rendererStateOf(app);
    const { records, cursor } = log.kept.read(since, limit);
    return {
      cursor,
      profiles: records,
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
    throw unknownName("Render Path", id, state.paths.keys(), "id");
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
      throw unknownName("Render Feature", feature, state.features, `features[${i}]`);
    });
    state.paths.set(id, options ? { id, features, options } : { id, features });
    return pathOf(state, id);
  },
});

const listPaths = defineMethod({
  id: "render.paths",
  summary:
    "Lists every registered Render Path with its active Render Features and options, and every registered Render Feature id. Answers without a GPU.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<RenderPathsInfo>({ type: "object" }),
  handle(_, app): RenderPathsInfo {
    const renderer = app.world.resource(Renderer);
    if (renderer) {
      const state = stateOf(renderer);
      return {
        paths: [...state.paths.keys()].map((id) => pathOf(state, id)),
        features: [...state.features],
      };
    }
    return {
      paths: app.registry
        .entries(RenderPathKind)
        .filter((e) => e.enabled)
        .map(({ id, value: { features, options } }) => ({
          id,
          features: [...features],
          ...(options && { options }),
        })),
      features: app.registry
        .entries(RenderFeatureKind)
        .filter((e) => e.enabled)
        .map((e) => e.id),
    };
  },
});

const lightingInfo = defineMethod({
  id: "render.lighting_info",
  summary:
    "Returns the active lighting (sun direction/color, sky/ground hemisphere), dynamic light count, shadow settings, sky environment, and post-process state.",
  effect: "read",
  params: schema.empty(),
  result: schema.raw<RenderLightingInfo>({ type: "object" }),
  handle(_, app): RenderLightingInfo {
    const extracted = app.world.resource(ExtractedLighting);
    const scene = app.world.resource(SceneLighting) ?? defaultLighting;
    const lighting = extracted?.overridesLighting ? extracted.lighting : scene;
    return {
      lighting: {
        sunDirection: [...lighting.sunDirection],
        sunColor: [...lighting.sunColor],
        sky: [...lighting.sky],
        ground: [...lighting.ground],
      },
      overridesLighting: extracted?.overridesLighting ?? false,
      lightCount: extracted?.lightCount ?? 0,
      castShadows: extracted?.castShadows ?? true,
      ...(extracted?.shadowDistance !== undefined
        ? { shadowDistance: extracted.shadowDistance }
        : {}),
      ...(extracted?.sky !== undefined ? { sky: { ...extracted.sky } } : {}),
      ...(extracted?.postProcess !== undefined
        ? { postProcess: { ...extracted.postProcess } }
        : {}),
    };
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
      ExtractedLighting,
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
      listPaths,
      lightingInfo,
      defineRenderFeature({
        id: "icicle.image",
        create: ({ world }) => imageCopyFeature(() => (world.resource(Renderer) as Renderer).pages),
      }),
      defineRenderFeature({
        id: "icicle.sky",
        create: ({ session, world }) => skyFeature(session, frameInputs(world)),
      }),
      defineRenderFeature({
        id: "icicle.tonemap",
        create: ({ session, world }) => compositeFeature(session, frameInputs(world)),
      }),
      setWindowSize,
      setScreenLayout,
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
      createGpuSession(gpuDevice ? await gpuDevice() : (gpu as GPU), {
        generation,
        lostError: lost,
      });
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
    // shortcut: keeps the last 300 frames; raise it if a panel needs more history.
    const gpuProfiles: GpuProfileLog = { passTiming: false, kept: createFeed(300) };
    const screenLayouts: ScreenLayouts = new Map();
    const screenText = createScreenText(world, host, (message) =>
      notices.push(["warn", `Screen messages are not drawn: ${message}`]),
    );
    stopText.set(world, screenText.dispose);
    let current: RendererState;

    /** The Renderer and its internal state for a new GPU Session, its Render Graph built by its first frame. */
    const open = (session: GpuSession): RendererState => {
      let graph: Optional<RenderGraph>;
      const buildGraph = (): RenderGraph => {
        const made = features.map(({ id, value, before, after }) => {
          const feature = "create" in value ? value.create({ session, world, host }) : value;
          return {
            ...feature,
            id,
            before: [...(feature.before ?? []), ...before],
            after: [...(feature.after ?? []), ...after],
          } as RenderFeature;
        });
        return createRenderGraph(session, {
          features: [...made, pickFeature(session)],
          disable: features.filter((f) => !f.enabled).map((f) => f.id),
        });
      };
      // sRGB, as the tonemap writes display-encoded colors, which Materials sample as linear ones.
      const pages = new TexturePages(session, {
        renderTargets: { format: "rgba8unorm-srgb", size: 1, layers: 1 },
        bindGroup: 1,
      });
      const textures = new TextureTable(pages.white);
      const presentFormat: GPUTextureFormat =
        host.name === "desktop"
          ? (host.gpu?.getPreferredCanvasFormat?.() ?? "bgra8unorm")
          : "rgba8unorm";
      for (const w of windows.values()) {
        present(w.presented, session, presentFormat);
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
          keep: gpuProfiles.kept.push,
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
        dispose() {
          graph?.dispose();
          session.dispose();
        },
        features: features.map((f) => f.id),
        screen: createScreenOverlay(session, world, screenText, screenLayouts),
        screenLayouts,
      };
      states.set(opened, state);
      // The whole render side is made again on a new device; the World never notices.
      onLost(session.device, world, ({ reason, message }) => {
        state.rebuilding = true;
        notices.push([
          "warn",
          "The GPU device was lost; rebuilding the render side on a new one.",
          { reason, message },
        ]);
        rebuilt = rebuilt.then(async () => {
          try {
            state.dispose();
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
    stopText.get(world)?.();
    const renderer = world.resource(Renderer);
    if (!renderer) return;
    const state = stateOf(renderer);
    lossListeners.get(state.session.device)?.delete(world);
    state.dispose();
  },
});

/** What stops each World's screen messages from following the Text Engine. */
const stopText = new WeakMap<World, () => void>();
/** Worlds whose App was disposed, so their device's loss is no reason to rebuild. */
const disposed = new WeakSet<World>();
/** Devices that were lost. */
const lostDevices = new WeakSet<GPUDevice>();
/** What each device's loss calls, by World. */
const lossListeners = new WeakMap<GPUDevice, Map<World, (info: GPUDeviceLostInfo) => void>>();
/** Through one listener for each device, which keeps no World once it is disposed, as its promise would until the device is lost. */
function onLost(
  device: GPUDevice,
  world: World,
  listener: (info: GPUDeviceLostInfo) => void,
): void {
  const known = lossListeners.get(device);
  if (lostDevices.has(device)) {
    void device.lost.then(listener);
    return;
  }
  if (known) {
    known.set(world, listener);
    return;
  }
  const listeners = new Map([[world, listener]]);
  lossListeners.set(device, listeners);
  void device.lost.then((info) => {
    lostDevices.add(device);
    for (const listen of listeners.values()) listen(info);
  });
}
