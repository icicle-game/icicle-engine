import {
  type App,
  defineKind,
  definePlugin,
  Extract,
  type Host,
  IcicleError,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type Kind,
  type ObjectResource,
  objectResource,
  type Plugin,
  Render,
  ResourceKind,
  res,
  schema,
  system,
  Time,
  world,
} from "@icicle-engine/core";
import {
  createGpuSession,
  createRenderGraph,
  type GpuSession,
  type GraphSnapshot,
  type RenderFeature,
  type RenderGraph,
  type RenderPath,
} from "@icicle-engine/gpu";
import { CameraPlugin, type CameraView, extractViews } from "./camera.ts";

/** Render Features: Plugins add, replace, disable and order them by id. */
export const RenderFeatureKind: Kind<RenderFeature> = defineKind<RenderFeature>(
  "icicle.renderFeature",
  { verbs: ["add", "replace", "disable", "order"] },
);

/** Render Paths by the name Cameras run them under; `render.set_path` changes them at run time. */
export const RenderPathKind: Kind<RenderPath> = defineKind<RenderPath>("icicle.renderPath", {
  verbs: ["add", "replace"],
});

/** The render side's state: what the last Step's Extract handed it and the frame it rendered. */
export interface Renderer {
  readonly host: Host;
  readonly session: GpuSession;
  readonly graph: RenderGraph;
  /** The Render Paths by id, as `render.set_path` last left them. */
  readonly paths: Map<string, RenderPath>;
  /** The texture the window Views render to in the coming frame. */
  window(): GPUTexture;
  /** The last Extract's Views, onto the window texture `target`. */
  views: readonly CameraView[];
  target: GPUTexture | undefined;
  /** The last Step's Graph Snapshot, kept before a capture renders the frame again. */
  snapshot: GraphSnapshot | undefined;
}

export const Renderer: ObjectResource<Renderer> = objectResource<Renderer>("icicle.Renderer", 1, {
  state: false,
});

const extractFrame = system(
  "icicle.render.extract",
  { renderer: res(Renderer), world: world() },
  ({ renderer, world }) => {
    if (!renderer) return;
    const target = renderer.window();
    renderer.views = extractViews(world, { window: target, paths: [...renderer.paths.values()] });
    renderer.target = target;
  },
);

const renderFrame = system("icicle.render.frame", { renderer: res(Renderer) }, ({ renderer }) => {
  if (!renderer) return;
  renderer.graph.render(renderer.views);
  renderer.snapshot = undefined;
});

function rendererOf(app: App): Renderer {
  const renderer = app.world.resource(Renderer);
  if (!renderer) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return renderer;
}

/** The last Step's Views, with `renderer.snapshot` kept, for rendering that frame again. */
function lastFrame(renderer: Renderer): { views: readonly CameraView[]; target: GPUTexture } {
  const { target, views } = renderer;
  if (!target) {
    throw new IcicleError("icicle.bad_state", "No Step has rendered a frame yet.", {
      hint: "Call app.step first.",
    });
  }
  renderer.snapshot ??= renderer.graph.snapshot();
  return { views, target };
}

/** Copies an 8-bit RGBA texture to the CPU, rows top to bottom without padding. */
async function readPixels({ device }: GpuSession, texture: GPUTexture): Promise<Uint8Array> {
  const { width, height } = texture;
  const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
  const buffer = device.createBuffer({
    label: "screenshot readback",
    size: bytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture }, { buffer, bytesPerRow }, [width, height]);
  device.queue.submit([encoder.finish()]);
  await buffer.mapAsync(GPUMapMode.READ);
  const padded = new Uint8Array(buffer.getMappedRange());
  const pixels = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    pixels.set(padded.subarray(y * bytesPerRow, y * bytesPerRow + width * 4), y * width * 4);
  }
  buffer.destroy();
  return pixels;
}

/** 32-bit FNV-1a of `bytes`, as 8 hex digits. */
function fnv1a(bytes: Uint8Array): string {
  let hash = 0x811c9dc5;
  for (const byte of bytes) hash = Math.imul(hash ^ byte, 0x01000193);
  return (hash >>> 0).toString(16).padStart(8, "0");
}

/** What `render.screenshot` wrote, and statistics of its pixels. */
export interface Screenshot {
  readonly name: string;
  /** The Step that rendered the frame, as `app.step` counts. */
  readonly frame: number;
  readonly view: string;
  readonly path: string;
  readonly width: number;
  readonly height: number;
  readonly pixelHash: string;
  /** Every pixel is the same color. */
  readonly likelyBlank: boolean;
  /** Mean RGBA, each 0 to 255. */
  readonly meanColor: readonly number[];
}

type ScreenshotParams = { name?: string | undefined; path?: string | undefined };

const screenshot: InspectionMethod<ScreenshotParams, Screenshot> = inspectionMethod({
  id: "render.screenshot",
  summary:
    "Writes the last completed Step's frame as a PNG file and returns its path and pixel statistics. A paused App renders that frame again without changing the World.",
  effect: "read",
  params: schema.object({
    /** `frame-<frame>` by default. */
    name: schema.optional(schema.string()),
    /** The file to write; `.icicle/out/<name>.png` by default. */
    path: schema.optional(schema.string()),
  }),
  result: schema.object({
    name: schema.string(),
    frame: schema.integer(),
    view: schema.string(),
    path: schema.string(),
    width: schema.integer(),
    height: schema.integer(),
    pixelHash: schema.string(),
    likelyBlank: schema.boolean(),
    meanColor: schema.array(schema.number()),
  }),
  async handle(params, app) {
    const renderer = rendererOf(app);
    const { host } = renderer;
    if (!host.writeImage) {
      throw new IcicleError("icicle.bad_state", "The Host cannot write files.");
    }
    await renderer.session.pipelines.ready();
    const { views, target } = lastFrame(renderer);
    // Time counts the Step once it ends, so this is the Step that rendered the frame.
    const { frame } = app.world.resource(Time);
    const { width, height } = target;
    const texture = renderer.session.createTexture({
      label: "screenshot",
      size: [width, height],
      format: target.format,
      usage: target.usage,
    });
    renderer.graph.render(views.map((v) => (v.target === target ? { ...v, target: texture } : v)));
    const data = await readPixels(renderer.session, texture);
    texture.destroy();
    const name = params.name ?? `frame-${frame}`;
    const path = params.path ?? `.icicle/out/${name}.png`;
    await host.writeImage(path, { width, height, data });
    const pixels = width * height;
    const meanColor = [0, 1, 2, 3].map((c) => {
      let sum = 0;
      for (let i = c; i < data.length; i += 4) sum += data[i] as number;
      return Math.round(sum / pixels);
    });
    return {
      name,
      frame,
      view: "window",
      path,
      width,
      height,
      pixelHash: fnv1a(data),
      likelyBlank: data.every((byte, i) => byte === data[i % 4]),
      meanColor,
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
  requires: [CameraPlugin],
  defaults: { width: 1280, height: 720 },
  build(app) {
    app
      .add(ResourceKind, Renderer)
      .add(InspectionMethodKind, screenshot)
      .addSystems(Extract, [extractFrame])
      .addSystems(Render, [renderFrame]);
  },
  async start({ registry, world, host }, { width, height }) {
    if (!host.gpu) return;
    const session = await createGpuSession(host.gpu);
    const features = registry.entries(RenderFeatureKind);
    const graph = createRenderGraph(session, {
      features: features.map(
        ({ id, value, before, after }) =>
          ({
            ...value,
            id,
            before: [...(value.before ?? []), ...before],
            after: [...(value.after ?? []), ...after],
          }) as RenderFeature,
      ),
      disable: features.filter((f) => !f.enabled).map((f) => f.id),
    });
    const paths = new Map(registry.entries(RenderPathKind).map((e) => [e.id, e.value]));
    const usage = GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC;
    const presented = host.presentationTarget;
    presented?.configure({ device: session.device, format: "rgba8unorm", usage });
    const own = presented
      ? undefined
      : session.createTexture({
          label: "window",
          size: [width, height],
          format: "rgba8unorm",
          usage,
        });
    world.insertResource(Renderer, {
      host,
      session,
      graph,
      paths,
      window: () => own ?? (presented as GPUCanvasContext).getCurrentTexture(),
      views: [],
      target: undefined,
      snapshot: undefined,
    });
  },
  dispose({ world }) {
    world.resource(Renderer)?.session.device.destroy();
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.screenshot": { params: ScreenshotParams; result: Screenshot };
  }
}
