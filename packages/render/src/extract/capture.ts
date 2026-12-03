import {
  type App,
  defineMethod,
  IcicleError,
  invalidParams,
  type MethodOf,
  type Nullable,
  type Optional,
  RedrawRequest,
  SceneId,
  schema,
  Time,
  unknownName,
  type World,
} from "@icicle-engine/core";
import {
  type GpuSession,
  rawShader,
  type ShaderDiagnostic,
  type ViewFeature,
} from "@icicle-engine/gpu";
import { fullscreenPass, fullscreenVertex } from "../features/fullscreen.ts";
import { fromAffine, invert, multiply, project } from "../forward-plus/view-math.ts";
import type { Picked, Screenshot } from "../protocol.ts";
import type { CameraView } from "./camera.ts";
import { withImageCopies } from "./image-targets.ts";
import { MeshExtract } from "./mesh-renderer.ts";
import { fnv1a, ownedPath, pngBase64, previewSize, type Rgba, shrink } from "./preview.ts";
import {
  noFrameYet,
  type RendererState,
  type RenderWindow,
  rendererStateOf,
  rendering,
  windowOf,
} from "./renderer.ts";
import { SpritePool } from "./sprites.ts";
import { windowParam } from "./views.ts";

type Rect = readonly [number, number, number, number];

/** What a capture's `icicle.pick` View draws. */
interface Pick {
  /** Pixels of the last frame's texture the Views render to. */
  readonly rect: Rect;
  /** Those Views, in the order they ran. */
  readonly views: readonly CameraView[];
}

const spriteBit = 0x80000000;

// The Pick ID under each pixel of a pick, the View that wrote it and how deep it lies there.
const pickShader = rawShader(
  "icicle.pick",
  /* wgsl */ `
// The pick's origin relative to the View's viewport, the viewport's size and the View's index.
struct Region { offset: vec2i, size: vec2u, view: u32 }

@group(0) @binding(0) var<uniform> region: Region;
@group(0) @binding(1) var scene_id: texture_2d<u32>;
@group(0) @binding(2) var scene_depth: texture_depth_2d;

// The texel, of a texture the View renders over its whole size, under a pixel of the pick.
fn texel(position: vec4f, size: vec2u) -> vec2u {
  let pixel = vec2u(vec2i(position.xy) + region.offset);
  return (2u * pixel + 1u) * size / (2u * region.size);
}

fn picked(position: vec4f) -> u32 {
  let id = textureLoad(scene_id, texel(position, textureDimensions(scene_id)), 0).r;
  if (id == 0u) { discard; }
  return id;
}

@fragment fn flat_ids(@builtin(position) position: vec4f) -> @location(0) vec4u {
  return vec4u(picked(position), region.view, 0u, 0u);
}

@fragment fn deep_ids(@builtin(position) position: vec4f) -> @location(0) vec4u {
  let id = picked(position);
  let depth = textureLoad(scene_depth, texel(position, textureDimensions(scene_depth)), 0);
  return vec4u(id, region.view, bitcast<u32>(depth), 0u);
}
${fullscreenVertex}`,
);

/**
 * Draws what each pixel of a pick shows into the View's target, 0 where nothing drew: the topmost
 * View's Pick ID, and in an rgba32uint target also that View's index and, where it has
 * `icicle.sceneDepth`, the depth.
 */
export function pickFeature(session: GpuSession): ViewFeature {
  return {
    id: "icicle.pick",
    setup(graph, { target, view: { target: into }, options }) {
      const { rect, views } = options.pick as Pick;
      const [x, y, width, height] = rect;
      views.forEach((view, i) => {
        const [vx, vy, vw, vh] = view.viewport;
        const [x0, y0] = [Math.max(x, vx), Math.max(y, vy)];
        const [x1, y1] = [Math.min(x + width, vx + vw), Math.min(y + height, vy + vh)];
        const sceneId = graph.tryPublished("icicle.sceneId", view.id);
        if (x1 <= x0 || y1 <= y0 || !sceneId) return;
        const depth =
          into.format === "rgba32uint"
            ? graph.tryPublished("icicle.sceneDepth", view.id)
            : undefined;
        const entryPoint = depth ? "deep_ids" : "flat_ids";
        fullscreenPass(graph, session, {
          name: `pick ${view.id}`,
          key: `icicle.pick/${entryPoint}/${into.format}`,
          shader: () => pickShader,
          fragment: { entryPoint, targets: [{ format: into.format }] },
          color: [target],
          scissor: [x0 - x, y0 - y, x1 - x0, y1 - y0],
          bindings: {
            0: [
              graph.uploadBuffer(
                `region ${view.id}`,
                new Int32Array([x - vx, y - vy, vw, vh, i, 0]),
              ),
              "uniform",
            ],
            1: [sceneId, "sampled"],
            ...(depth && { 2: [depth, "sampled"] as const }),
          },
        });
      });
    },
  };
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
 * Renders the Views onto images and onto `window` of the last Step's frame again from what its
 * Extract left on the render side, without reading the World, into a texture like the Window's,
 * which `read` reads from; once every pipeline that requests has settled, so it shows render-side
 * state set since the Step, such as a Highlight whose pipeline it requests first. Other Windows'
 * textures, a canvas's expired once presented, are never touched. `picking` draws a pick of those
 * Views after the frame's own, `messages` the Window's screen messages.
 */
async function captured<T>(
  state: RendererState,
  window: RenderWindow,
  read: (texture: GPUTexture) => Promise<T>,
  {
    picking,
    messages,
  }: {
    readonly picking?: { readonly into: GPUTexture; pick(): Pick };
    readonly messages?: Optional<boolean>;
  } = {},
): Promise<T> {
  let texture: Optional<GPUTexture>;
  if (messages) await state.screen.ready();
  try {
    await renderSettled(state.session, () => {
      texture?.destroy();
      const target = lastTarget(state, window);
      const { session, graph, views } = state;
      state.snapshot ??= graph.snapshot();
      const copy = session.createTexture({
        label: "capture",
        size: [target.width, target.height],
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
      });
      texture = copy;
      const again = views
        .filter((v) => v.window === undefined || v.window === window.id)
        .map((v) => (v.target === target ? { ...v, target: copy } : v));
      const pick = picking && {
        id: "pick",
        path: { id: "icicle.pick", features: ["icicle.pick"], options: { pick: picking.pick() } },
        target: picking.into,
        clear: [0, 0, 0, 0],
      };
      graph.render([...withImageCopies(again, state.images), ...(pick ? [pick] : [])], {
        advances: false,
      });
      const rendered = again.some((v) => v.target === copy);
      if (messages) state.screen.draw([{ window, target: copy, rendered }]);
    });
    return await read(texture as GPUTexture);
  } finally {
    texture?.destroy();
  }
}

/**
 * The texels of a pick of `rect`, as `pickFeature` draws them, and the Views it shows: those of the
 * last frame on `window`, or only the View `only`.
 */
async function pickTexels(
  state: RendererState,
  window: RenderWindow,
  rect: Rect,
  format: "r32uint" | "rgba32uint",
  only?: string,
): Promise<{ bytes: ArrayBuffer; views: readonly CameraView[] }> {
  const { session } = state;
  const into = session.createTexture({
    label: "pick",
    size: [rect[2], rect[3]],
    format,
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  let views: readonly CameraView[] = [];
  // Those of the frame rendered again, as another may have rendered while pipelines settled.
  const pick = () => {
    views = state.views.filter((v) =>
      only === undefined ? v.window === window.id : v.id === only,
    );
    return { rect, views };
  };
  try {
    const read = () => session.readTexture(into);
    const { buffer } = await captured(state, window, read, { picking: { into, pick } });
    return { bytes: buffer, views };
  } finally {
    into.destroy();
  }
}

/** The last Step's View `id`, as `render.view_info` lists it. */
function viewOf(state: RendererState, id: string): CameraView {
  rendering(state);
  const view = state.views.find((v) => v.id === id);
  if (!view) {
    const known = state.views.map((v) => v.id);
    throw unknownName("View in the last frame", id, known, "view", {
      hint: "render.view_info lists the Views.",
    });
  }
  return view;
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
    throw invalidParams("view", `renders to Window "${view.window}", not "${window}"`);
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

const previewSide = schema.raw<number>({ type: "integer", minimum: 1, maximum: previewSize });

export const screenshot: MethodOf<"render.screenshot"> = defineMethod({
  id: "render.screenshot",
  summary:
    'Writes the last frame, of a Step or a Redraw, as a PNG file and returns its path and pixel statistics: the whole of a Window, the `main` Window by default, or with view, the viewport of that View, whether it renders to a Window or an image. The messages of screen.print show only with messages true. With inline "preview", the result also carries the image as a base64 PNG scaled down to at most 256 pixels a side. A paused App renders that frame again without changing the World, with render-side state set since, once every pipeline it requests has compiled or failed; failedPipelines names the failed ones.',
  effect: "read",
  writeParams: ["path"],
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
    /** Also draws the messages screen.print shows; false by default. */
    messages: schema.optional(schema.boolean()),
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
    const name =
      params.name ??
      (view
        ? `frame-${frame}-${view.id}`
        : window.id === "main"
          ? `frame-${frame}`
          : `frame-${frame}-${window.id}`);
    const path = params.path ?? ownedPath(".icicle/out", name, "name");
    const { width, height, data } = await captured(
      state,
      window,
      async (capture) => {
        // A View onto an image renders into that image's texture, which the capture renders again too.
        const texture = view && view.window === undefined ? view.target : capture;
        const region = view?.viewport ?? ([0, 0, capture.width, capture.height] as const);
        const [, , width, height] = region;
        return { width, height, data: await state.session.readTexture(texture, region) };
      },
      params,
    );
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

export const pick: MethodOf<"render.pick"> = defineMethod({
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

async function pickAt(
  app: App,
  state: RendererState,
  { x, y, view, ...params }: PickParams,
): Promise<Nullable<Picked>> {
  const only = view === undefined ? undefined : viewOf(state, view);
  const window = windowFor(app, state, only, params.window);
  const target = only?.target ?? lastTarget(state, window);
  for (const [key, value, size] of [
    ["x", x, target.width],
    ["y", y, target.height],
  ] as const) {
    if (value < 0 || value >= size) {
      throw invalidParams(key, `must be in [0, ${size})`);
    }
  }
  const at = [x, y, 1, 1] as const;
  const { bytes, views } = await pickTexels(state, window, at, "rgba32uint", only?.id);
  const [id = 0, index = 0] = new Uint32Array(bytes);
  const picked = id === 0 ? null : pickedEntity(app.world, id);
  const depth = new Float32Array(bytes)[2] ?? 0;
  // Reverse Z clears depth to 0, the far plane, where nothing was drawn.
  if (!picked || depth <= 0) return picked;
  return { ...picked, point: unproject(views[index] as CameraView, x, y, depth) };
}

type PickRectParams = {
  x: number;
  y: number;
  width: number;
  height: number;
  window?: Optional<string>;
};

export const pickRect: MethodOf<"render.pick_rect"> = defineMethod({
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

async function pickRectIn(
  app: App,
  state: RendererState,
  params: PickRectParams,
): Promise<Picked[]> {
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
      throw invalidParams(key, `must be in [${min}, ${max}]`);
    }
  }
  const rect = [x, y, width, height] as const;
  const { bytes } = await pickTexels(state, window, rect, "r32uint");
  /** Pixels by Pick ID, in the order first met. */
  const counts = new Map<number, number>();
  for (const id of new Uint32Array(bytes)) {
    if (id !== 0) counts.set(id, (counts.get(id) ?? 0) + 1);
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
}

/** The world-space point at a View's window pixel, `depth` deep in its clip space. */
function unproject(
  { viewport: [vx, vy, vw, vh], transform, projection }: CameraView,
  x: number,
  y: number,
  depth: number,
): [number, number, number] {
  const ndc = [((x - vx + 0.5) / vw) * 2 - 1, 1 - ((y - vy + 0.5) / vh) * 2, depth] as const;
  return project(multiply(fromAffine(transform), invert(projection)), ndc);
}
