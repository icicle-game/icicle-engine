import {
  type App,
  closest,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  type EntityRef,
  Extract,
  entityRef,
  globalMatrix,
  IcicleError,
  type MethodOf,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  resolveEntity,
  type Schema,
  schema,
  type Tuple,
  type World,
  world,
} from "@icicle-engine/core";
import { fromAffine, invert } from "../forward-plus/view-math.ts";
import {
  type GridSettings,
  type ViewInfo,
  type ViewMode,
  type ViewOverride,
  viewModes,
  type WindowInfo,
} from "../protocol.ts";
import {
  Camera,
  CameraPlugin,
  type CameraView,
  extractViews,
  projectionMatrix,
  type ViewTargets,
} from "./camera.ts";

export {
  type GridSettings,
  type ViewInfo,
  type ViewMode,
  type ViewOverride,
  viewModes,
  type WindowInfo,
};

/** A View Override with its optional Camera already resolved to an Entity. */
export type ResolvedViewOverride = Omit<ViewOverride, "camera"> & {
  readonly camera?: Optional<Entity>;
};

/** A Window as the owner of the targets keeps it. */
export interface WindowState {
  readonly size: { readonly width: number; readonly height: number };
  readonly enabled: boolean;
  /** Where it presents; undefined when it renders to a texture of its own. */
  readonly presented: unknown;
}

/**
 * The render side's Views and per-Window / per-View render state: extracted Camera Views, View
 * Overrides, View Modes, and Ground Grids. Every mutation resolves `views`, `modes`, and override
 * status together through one path so they never fall out of sync.
 */
export interface RenderViews {
  targets: ViewTargets;
  readonly views: readonly CameraView[];
  /** Whether Extract refreshes Views this Step; false when rendering is disabled or the device is lost. */
  enabled: boolean;
  /** Each View's non-lit View Mode by View id. */
  readonly modes: ReadonlyMap<string, ViewMode>;
  /** Each Window's Ground Grid, its defaults filled in, by Window id. */
  readonly grids: ReadonlyMap<string, GridSettings>;
  /** Every Window, enabled or not, by id in the order they were added; absent, those of `targets`. */
  readonly windows: Optional<ReadonlyMap<string, WindowState>>;
  /** Extracts Camera Views from `world`, prunes removed Cameras' modes, and re-resolves Views and modes. */
  extract(world: World): void;
  /** Sets or clears a Window's View Override, re-resolving Views and modes at once. */
  setOverride(window: string, override: Nullable<ResolvedViewOverride>): void;
  /** Sets or clears ("lit") a Window's default or a Camera's View Mode, re-resolving modes at once. */
  setMode(window: string, mode: ViewMode, camera?: Entity): void;
  /** Sets or clears a Window's Ground Grid, filling in default spacing. */
  setGrid(window: string, grid: Nullable<GridSettings>): void;
  /** Whether `window` currently has a View Override set. */
  hasOverride(window: string): boolean;
  /** Drops a Window's View Override, View Mode, Ground Grid, and Views, re-resolving state at once. */
  removeWindow(window: string): void;
  /** The resolved View Mode of View `id` ("lit" when unset). */
  modeOf(id: string): ViewMode;
  /** Whether View `id` was replaced or added by a View Override. */
  isOverridden(id: string): boolean;
}

/** The `camera` of the View a View Override adds when no Camera renders to the window. */
const noCamera = -1;

/**
 * The View a View Override adds to Window `window` when no Camera renders there, or undefined
 * without the default 3D Render Path.
 */
function cameraless(
  window: string,
  target: GPUTexture,
  { paths }: ViewTargets,
): Optional<CameraView> {
  const path = paths.find((p) => p.id === "icicle.forwardPlus");
  return (
    path && {
      id: window === "main" ? "view-override" : `view-override:${window}`,
      camera: noCamera,
      window,
      path,
      target,
      order: 0,
      viewport: [0, 0, target.width, target.height],
      clearColor: [0, 0, 0, 1],
      layers: 1,
      projection: [],
      transform: [],
    }
  );
}

/** `view` with the matrices of `override`. */
function withOverride(
  view: CameraView,
  { transform, projection: p }: ResolvedViewOverride,
): CameraView {
  const [, , width, height] = view.viewport;
  const projection = projectionMatrix(
    {
      kind: p.kind,
      fovY: p.fovY ?? Math.PI / 4,
      height: p.height ?? 10,
      near: p.near,
      far: p.far,
      scaling: "fixedHeight",
      pixelsPerUnit: 100,
      matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
    },
    width,
    height,
  );
  const worldMatrix = globalMatrix({
    translation: transform.translation as Tuple<number, 3>,
    rotation: transform.rotation as Tuple<number, 4>,
    scale: [1, 1, 1],
  });
  return { ...view, transform: worldMatrix, projection };
}

/** Creates a RenderViews holding extracted Views, View Overrides, View Modes, and Ground Grids. */
export function createRenderViews(
  initialTargets: ViewTargets,
  windows?: ReadonlyMap<string, WindowState>,
): RenderViews {
  let targets = initialTargets;
  let extracted: readonly CameraView[] = [];
  const overrides = new Map<string, ResolvedViewOverride>();
  /** Non-lit View Modes by `camera:<e>` or `window:<id>`. */
  const modeSettings = new Map<string, ViewMode>();
  const grids = new Map<string, GridSettings>();
  let views: readonly CameraView[] = [];
  let overridden = new Set<string>();
  let modes = new Map<string, ViewMode>();

  /** Recomputes `views`, `overridden`, and `modes` together from the stored inputs. */
  function resolve(): void {
    const nextViews = [...extracted];
    const nextOverridden = new Set<string>();
    const added: CameraView[] = [];
    for (const [window, override] of overrides) {
      const { camera } = override;
      const i = nextViews.findIndex((v) =>
        camera === undefined ? v.window === window : v.camera === camera,
      );
      const view = nextViews[i];
      if (view) {
        nextViews[i] = withOverride(view, override);
        nextOverridden.add(view.id);
      } else if (camera === undefined) {
        const target = targets.windows.get(window);
        const made = target && cameraless(window, target, targets);
        if (made) {
          const applied = withOverride(made, override);
          added.push(applied);
          nextOverridden.add(applied.id);
        }
      }
    }
    const order = [...targets.windows.keys()];
    const rank = (v: CameraView) => order.indexOf(v.window as string);
    views = [...nextViews, ...added.sort((a, b) => rank(a) - rank(b))];
    overridden = nextOverridden;

    const nextModes = new Map<string, ViewMode>();
    for (const v of views) {
      const lowest = v.window !== undefined && views.find((o) => o.window === v.window) === v;
      const mode =
        modeSettings.get(`camera:${v.camera}`) ??
        (lowest ? modeSettings.get(`window:${v.window}`) : undefined);
      if (mode) nextModes.set(v.id, mode);
    }
    modes = nextModes;
  }

  return {
    get targets() {
      return targets;
    },
    set targets(next: ViewTargets) {
      targets = next;
    },
    get views() {
      return views;
    },
    enabled: true,
    get modes() {
      return modes;
    },
    get grids() {
      return grids;
    },
    windows,
    extract(world) {
      extracted = extractViews(world, targets);
      // A Camera's mode goes with it, so an Entity given a Camera again starts lit.
      for (const key of modeSettings.keys()) {
        const entity = key.startsWith("camera:") ? Number(key.slice(7)) : undefined;
        if (entity !== undefined && !(world.alive(entity) && world.get(entity, Camera))) {
          modeSettings.delete(key);
        }
      }
      resolve();
    },
    setOverride(window, override) {
      if (override) overrides.set(window, override);
      else overrides.delete(window);
      resolve();
    },
    setMode(window, mode, camera) {
      const key = camera === undefined ? `window:${window}` : `camera:${camera}`;
      if (mode === "lit") modeSettings.delete(key);
      else modeSettings.set(key, mode);
      resolve();
    },
    setGrid(window, grid) {
      if (grid) grids.set(window, { cell: 1, subdivisions: 10, ...grid });
      else grids.delete(window);
    },
    hasOverride(window) {
      return overrides.has(window);
    },
    removeWindow(window) {
      overrides.delete(window);
      modeSettings.delete(`window:${window}`);
      for (const v of extracted) {
        if (v.window === window) modeSettings.delete(`camera:${v.camera}`);
      }
      grids.delete(window);
      extracted = extracted.filter((v) => v.window !== window);
      resolve();
    },
    modeOf(id) {
      return modes.get(id) ?? "lit";
    },
    isOverridden(id) {
      return overridden.has(id);
    },
  };
}

/** Every Window of `views`, enabled or not, by id in the order they were added. */
export function windowsOf(views: RenderViews): ReadonlyMap<string, WindowState> {
  return (
    views.windows ??
    new Map(
      [...views.targets.windows].map(([id, { width, height }]) => [
        id,
        { size: { width, height }, enabled: true, presented: undefined },
      ]),
    )
  );
}

/** `window`, failing with icicle.unknown_name at `path` unless `views` has that Window. */
export function knownWindow(views: RenderViews, window: string, path = "window"): string {
  const ids = [...windowsOf(views).keys()];
  if (ids.includes(window)) return window;
  throw new IcicleError("icicle.unknown_name", `The App has no Window "${window}".`, {
    path,
    candidates: closest(window, ids),
    hint: "render.view_info lists the Windows.",
  });
}

/** The optional `window` param of the methods that act on one Window. */
export const windowParam: {
  readonly window: Schema<Optional<string>> & { readonly optional: true };
} = {
  /** The id of a Window `render.view_info` lists; `main` by default. */
  window: schema.optional(schema.string()),
};

/**
 * The Camera `camera` names, for a View of Window `window`, failing at `path` when the Window is
 * not `main`, which alone has Cameras, or the Entity has no Camera.
 */
export function windowCamera(
  world: World,
  window: string,
  camera: EntityRef,
  path: string,
): Entity {
  if (window !== "main") {
    throw new IcicleError(
      "icicle.invalid_params",
      `Window "${window}" has no Cameras; only the main Window does.`,
      { path },
    );
  }
  const entity = resolveEntity(world, camera, path);
  if (world.get(entity, Camera) === undefined) {
    throw new IcicleError("icicle.invalid_params", `Entity ${entity} has no Camera.`, { path });
  }
  return entity;
}

export const RenderViews: ObjectResource<RenderViews> = defineObjectResource<RenderViews>(
  "icicle.RenderViews",
  { state: false },
);

/** The App's RenderViews; throws when its Host has no GPU. */
export function viewsOf(app: App): RenderViews {
  const views = app.world.resource(RenderViews);
  if (!views) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  return views;
}

const numbers = schema.array(schema.number());

const vector = (length: number): Schema<number[]> =>
  schema.raw(
    { type: "array", items: { type: "number" }, minItems: length, maxItems: length },
    (v, path) =>
      Array.isArray(v) && v.length === length && v.every((x) => typeof x === "number")
        ? undefined
        : { path, message: `must be an array of ${length} numbers` },
  );

const gridObject = schema.object({
  plane: schema.enum("xz", "xy", "yz"),
  cell: schema.optional(
    schema.raw<number>({ type: "number", exclusiveMinimum: 0 }, (v, path) =>
      typeof v === "number" && Number.isFinite(v) && v > 0
        ? undefined
        : { path, message: "must be a number above 0" },
    ),
  ),
  subdivisions: schema.optional(
    schema.raw<number>({ type: "integer", minimum: 2 }, (v, path) =>
      Number.isSafeInteger(v) && (v as number) >= 2
        ? undefined
        : { path, message: "must be an integer of at least 2" },
    ),
  ),
});

/** A Ground Grid or null, checked as the object so that a bad field's path reaches the error. */
const gridSchema: Schema<Nullable<GridSettings>> = schema.raw(
  { anyOf: [gridObject.json, { type: "null" }] },
  (v, path) => (v === null ? undefined : gridObject.check(v, path)),
);

const viewInfo = defineMethod({
  id: "render.view_info",
  summary:
    "Every View of the last frame, of a Step or a Redraw, in the order they ran: its Camera, target, Window and the target's size, Render Path, pixel viewport, view and projection matrices, and View Mode (a Window disabled with render.set_enabled has none, as when the Editor hides its panel); and every Window, enabled or not, with its size, whether it presents to a canvas, and its ground grid.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    views: schema.array(
      schema.object({
        id: schema.string(),
        camera: schema.union(schema.integer(), schema.literal(null)),
        target: schema.enum("window", "image"),
        window: schema.union(schema.string(), schema.literal(null)),
        path: schema.string(),
        size: numbers,
        viewport: numbers,
        override: schema.boolean(),
        view: numbers,
        projection: numbers,
        mode: schema.enum(...viewModes),
      }),
    ),
    windows: schema.array(
      schema.object({
        id: schema.string(),
        size: numbers,
        enabled: schema.boolean(),
        presented: schema.boolean(),
        grid: gridSchema,
      }),
    ),
  }),
  handle(_, app) {
    const rendered = viewsOf(app);
    return {
      views: rendered.views.map((v) => ({
        id: v.id,
        camera: v.camera === noCamera ? null : v.camera,
        target: v.window === undefined ? "image" : "window",
        window: v.window ?? null,
        path: v.path.id,
        size: [v.target.width, v.target.height],
        viewport: [...v.viewport],
        override: rendered.isOverridden(v.id),
        view: invert(fromAffine(v.transform)),
        projection: [...v.projection],
        mode: rendered.modeOf(v.id),
      })),
      windows: [...windowsOf(rendered)].map(([id, { size, enabled, presented }]) => ({
        id,
        size: [size.width, size.height],
        enabled,
        presented: presented !== undefined,
        grid: rendered.grids.get(id) ?? null,
      })),
    };
  },
});

const setViewOverride = defineMethod({
  id: "render.set_view_override",
  summary:
    "Sets or, with null, clears a Window's View Override, the `main` Window's by default: one View's pose and projection, the Window's lowest-order View's unless `camera` names a Camera, which only the `main` Window has. A Window without Cameras gets a View of its own for it. It applies to the last frame at once and to every later one, and changes neither the World nor any Camera.",
  effect: "control",
  params: schema.object({
    ...windowParam,
    override: schema.union(
      schema.object({
        camera: schema.optional(entityRef),
        transform: schema.object({ translation: vector(3), rotation: vector(4) }),
        projection: schema.object({
          kind: schema.enum("perspective", "orthographic"),
          fovY: schema.optional(schema.number()),
          height: schema.optional(schema.number()),
          near: schema.number(),
          far: schema.number(),
        }),
      }),
      schema.literal(null),
    ),
  }),
  result: schema.empty(),
  handle(params, app) {
    const { override } = params;
    const views = viewsOf(app);
    const window = knownWindow(views, params.window ?? "main");
    const camera =
      override?.camera === undefined
        ? undefined
        : windowCamera(app.world, window, override.camera, "override.camera");
    if (override && !(override.projection.far > override.projection.near)) {
      throw new IcicleError("icicle.invalid_params", "Invalid params: far must exceed near.", {
        path: "override.projection.far",
      });
    }
    views.setOverride(window, override ? { ...override, camera } : null);
    return {};
  },
});

const setViewMode = defineMethod({
  id: "render.set_view_mode",
  summary:
    'Sets the View Mode of one View, the lowest-order View of a Window, the `main` Window by default, unless `camera` names a Camera, which only the `main` Window has: what it renders instead of its lit image, from the next frame on, a screenshot\'s included; "lit" clears it. A mode its Render Path cannot show leaves the View lit: the 2D path shows only "unlit" (its normal look) and "instances". "normals" shows interpolated vertex normals without normal maps; "lighting" shows toon Materials physically lit, without their shade boundary. The World is unchanged.',
  effect: "control",
  params: schema.object({
    ...windowParam,
    camera: schema.optional(entityRef),
    mode: schema.enum(...viewModes),
  }),
  result: schema.empty(),
  handle({ camera, mode, ...params }, app) {
    const views = viewsOf(app);
    const window = knownWindow(views, params.window ?? "main");
    const entity =
      camera === undefined ? undefined : windowCamera(app.world, window, camera, "camera");
    views.setMode(window, mode, entity);
    return {};
  },
});

const setGrid: MethodOf<"render.set_grid"> = defineMethod({
  id: "render.set_grid",
  summary:
    "Sets or clears a Window's ground grid, the `main` Window by default: lines on a world plane through the origin every `cell` meters and every `cell·subdivisions^k`, fading by distance and pixel spacing, the axes through the origin in their axis colors, hidden behind the scene. Every View on that Window whose Render Path runs icicle.grid draws it from the next frame on; it changes neither the World nor any Camera; screenshots show it. null clears it.",
  effect: "control",
  params: schema.object({ ...windowParam, grid: gridSchema }),
  result: schema.empty(),
  handle({ window, grid }, app) {
    const views = viewsOf(app);
    const id = knownWindow(views, window ?? "main");
    views.setGrid(id, grid);
    return {};
  },
});

const extract = defineSystem({
  id: "icicle.views.extract",
  on: Extract,
  params: { world: world() },
  run({ world }) {
    const views = world.resource(RenderViews);
    if (views?.enabled) views.extract(world);
  },
});

/** Lists every Camera's View and resolves View Overrides, View Modes, and Ground Grids. */
export const RenderViewsPlugin: Plugin = definePlugin({
  name: "icicle.renderViews",
  requires: [CameraPlugin],
  register: [RenderViews, extract, viewInfo, setViewOverride, setViewMode, setGrid],
});
