import {
  type App,
  applyProjectionJitter,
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
  haltonJitterPx,
  IcicleError,
  jitterPhaseCount,
  type MethodOf,
  type NativeUpscaler,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  queryDefaultUpscaleResolution,
  recommendedMipBias,
  resolveEntity,
  type Schema,
  schema,
  type Tuple,
  type UpscaleQuality,
  type UpscalerKind,
  type UpscalingOptions,
  type World,
  world,
} from "@icicle-engine/core";
import { fromAffine, invert } from "../forward-plus/view-math.ts";
import {
  type GridSettings,
  type ViewInfo,
  type ViewMode,
  type ViewOverride,
  type ViewUpscalerInfo,
  viewModes,
  type WindowInfo,
  type WindowUpscaling,
} from "../protocol.ts";
import {
  Camera,
  CameraPlugin,
  type CameraView,
  extractViews,
  projectionMatrix,
  type ResolvedUpscaling,
  type ViewTargets,
} from "./camera.ts";

export {
  type GridSettings,
  type ResolvedUpscaling,
  type ViewInfo,
  type ViewMode,
  type ViewOverride,
  type ViewUpscalerInfo,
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

/** Optional host-level capabilities used when resolving upscaling settings. */
export interface RenderViewsOptions {
  readonly upscaler?: Optional<NativeUpscaler>;
  readonly adapterInfo?: Optional<GPUAdapterInfo>;
}

/**
 * The render side's Views and per-Window / per-View render state: extracted Camera Views, View
 * Overrides, View Modes, Ground Grids, and per-View upscaling and temporal state. Every mutation
 * resolves `views`, `modes`, `upscaling`, and override status together through one path so they
 * never fall out of sync.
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
  /** Sets or clears a Window's default or a Camera's upscaling configuration. */
  setUpscaling(window: string, options: Nullable<UpscalingOptions>, camera?: Entity): void;
  /** Returns the stored Window-level upscaling configuration for `window`, if any. */
  upscalingSetting(window: string): Optional<UpscalingOptions>;
  /**
   * Sets or clears a normalized `[x, y, width, height]` render-side viewport sub-rectangle applied
   * to non-UI Views on `window` without mutating any Camera Component in the World.
   */
  setViewportRect(window: string, rect: Nullable<readonly [number, number, number, number]>): void;
  /** Whether `window` currently has a View Override set. */
  hasOverride(window: string): boolean;
  /** Drops a Window's View Override, View Mode, Ground Grid, upscaling, and Views, re-resolving state at once. */
  removeWindow(window: string): void;
  /** The resolved View Mode of View `id` ("lit" when unset). */
  modeOf(id: string): ViewMode;
  /** The resolved upscaling settings of View `id`, or undefined when upscaling is off. */
  upscalingOf(id: string): Optional<ResolvedUpscaling>;
  /** Whether View `id` was replaced or added by a View Override. */
  isOverridden(id: string): boolean;
  /**
   * Advances per-View temporal jitter phases and previous-frame matrices after a real Step render.
   * Non-advancing capture/pick redraws must never call this.
   */
  advanceTemporal(): void;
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

interface TemporalViewState {
  frameIndex: number;
  prevTransform?: Optional<readonly number[]>;
  prevProjection?: Optional<readonly number[]>;
  prevRenderSize?: Optional<readonly [number, number]>;
  prevDisplaySize?: Optional<readonly [number, number]>;
  prevBackend?: Optional<UpscalerKind>;
  prevCamera?: Optional<number>;
  prevOverridden?: Optional<boolean>;
  forceReset: boolean;
}

function availableUpscalersOf(
  nativeUpscaler: Optional<NativeUpscaler>,
  adapterInfo: Optional<GPUAdapterInfo>,
): UpscalerKind[] {
  const list: UpscalerKind[] = [];
  if (nativeUpscaler?.isSupported(adapterInfo)) list.push(nativeUpscaler.kind);
  list.push("wgsl-fsr", "wgsl-fsr1");
  return list;
}

function resolveRequestedBackend(
  requested: "auto" | UpscalerKind,
  nativeUpscaler: Optional<NativeUpscaler>,
  adapterInfo: Optional<GPUAdapterInfo>,
): Optional<UpscalerKind> {
  if (requested === "none") return undefined;
  if (requested === "wgsl-fsr" || requested === "wgsl-fsr1") return requested;
  const nativeReady = Boolean(nativeUpscaler?.isSupported(adapterInfo));
  if (requested === "auto") {
    return nativeReady && nativeUpscaler ? nativeUpscaler.kind : "wgsl-fsr";
  }
  return nativeReady && nativeUpscaler && nativeUpscaler.kind === requested
    ? nativeUpscaler.kind
    : undefined;
}

function assertUpscalerAvailable(
  requested: "auto" | UpscalerKind,
  nativeUpscaler: Optional<NativeUpscaler>,
  adapterInfo: Optional<GPUAdapterInfo>,
): void {
  if (requested === "none" || resolveRequestedBackend(requested, nativeUpscaler, adapterInfo)) {
    return;
  }
  const nativeReady = Boolean(nativeUpscaler?.isSupported(adapterInfo));
  const available = availableUpscalersOf(nativeUpscaler, adapterInfo);
  const reason = !nativeUpscaler
    ? "no native upscaler is loaded on this host"
    : nativeUpscaler.kind !== requested
      ? `loaded native backend is "${nativeUpscaler.kind}"${nativeReady ? "" : " (unsupported on current GPU/OS)"}`
      : "not supported on the current GPU/OS environment";
  throw new IcicleError(
    "icicle.bad_state",
    `Upscaler "${requested}" is unavailable (${reason}). Available backends: ${available.join(", ")}. Please choose another upscaler.`,
    {
      path: "backend",
      hint: `Choose one of: ${available.join(", ")}, or "auto".`,
    },
  );
}

function resolveUpscalingFor(
  options: Optional<UpscalingOptions>,
  width: number,
  height: number,
  nativeUpscaler: Optional<NativeUpscaler>,
  adapterInfo: Optional<GPUAdapterInfo>,
): Optional<{
  readonly renderSize: readonly [number, number];
  readonly upscaling: ResolvedUpscaling;
}> {
  if (!options?.enabled) return undefined;
  const requested = options.backend ?? "auto";
  const backend = resolveRequestedBackend(requested, nativeUpscaler, adapterInfo);
  if (!backend) return undefined;
  const nativeReady = Boolean(nativeUpscaler?.isSupported(adapterInfo));

  const quality: UpscaleQuality = options.quality ?? "quality";
  const sharpness = Math.max(0, Math.min(1, options.sharpness ?? 0));
  let renderWidth: number;
  let renderHeight: number;
  let mipBias: number;
  let phaseCount: number;

  if (options.renderScale !== undefined) {
    const scale = Math.max(0.1, Math.min(1, options.renderScale));
    renderWidth = Math.max(1, Math.min(width, Math.round(width * scale)));
    renderHeight = Math.max(1, Math.min(height, Math.round(height * scale)));
    mipBias = recommendedMipBias(renderWidth, width, backend);
    phaseCount = jitterPhaseCount(renderWidth, width);
  } else {
    const query = { outputWidth: width, outputHeight: height, quality };
    const result =
      nativeReady && nativeUpscaler && nativeUpscaler.kind === backend
        ? nativeUpscaler.queryOptimalResolution(query)
        : queryDefaultUpscaleResolution(query, backend);
    renderWidth = Math.max(1, Math.min(width, Math.round(result.renderWidth)));
    renderHeight = Math.max(1, Math.min(height, Math.round(result.renderHeight)));
    mipBias = result.recommendedMipBias;
    phaseCount = result.jitterPhaseCount;
  }

  const renderScale = renderWidth / Math.max(1, width);
  const temporal =
    backend === "wgsl-fsr1"
      ? false
      : nativeUpscaler && backend === nativeUpscaler.kind
        ? nativeUpscaler.capabilities.temporal
        : true;

  return {
    renderSize: [renderWidth, renderHeight],
    upscaling: {
      backend,
      ...(requested !== backend ? { requestedBackend: requested } : {}),
      quality,
      renderScale,
      sharpness,
      mipBias,
      jitterPhaseCount: phaseCount,
      temporal,
    },
  };
}

/** Creates a RenderViews holding extracted Views, View Overrides, View Modes, Ground Grids, and upscaling state. */
export function createRenderViews(
  initialTargets: ViewTargets,
  windows?: ReadonlyMap<string, WindowState>,
  options?: RenderViewsOptions,
): RenderViews {
  let targets = initialTargets;
  let extracted: readonly CameraView[] = [];
  const overrides = new Map<string, ResolvedViewOverride>();
  /** Non-lit View Modes by `camera:<e>` or `window:<id>`. */
  const modeSettings = new Map<string, ViewMode>();
  /** Upscaling options by `camera:<e>` or `window:<id>`. */
  const upscalingSettings = new Map<string, UpscalingOptions>();
  /** Render-side normalized viewport sub-rect `[x, y, w, h]` for non-UI Views, by Window id. */
  const viewportRects = new Map<string, readonly [number, number, number, number]>();
  const grids = new Map<string, GridSettings>();
  const temporalByView = new Map<string, TemporalViewState>();
  let views: readonly CameraView[] = [];
  let overridden = new Set<string>();
  let modes = new Map<string, ViewMode>();
  let resolvedUpscaling = new Map<string, ResolvedUpscaling>();

  function applyViewportRect(v: CameraView): CameraView {
    if (v.window === undefined || v.path.id === "icicle.ui") return v;
    const rect = viewportRects.get(v.window);
    if (!rect) return v;
    const tw = Math.max(1, v.target.width);
    const th = Math.max(1, v.target.height);
    const subX = Math.max(0, Math.min(tw - 1, Math.round(rect[0] * tw)));
    const subY = Math.max(0, Math.min(th - 1, Math.round(rect[1] * th)));
    const subW = Math.max(1, Math.min(tw - subX, Math.round(rect[2] * tw)));
    const subH = Math.max(1, Math.min(th - subY, Math.round(rect[3] * th)));
    const [oldX, oldY, oldW, oldH] = v.viewport;
    const rx = Math.max(0, Math.min(tw - 1, subX + Math.round((oldX / tw) * subW)));
    const ry = Math.max(0, Math.min(th - 1, subY + Math.round((oldY / th) * subH)));
    const rw = Math.max(1, Math.min(tw - rx, Math.round((oldW / tw) * subW)));
    const rh = Math.max(1, Math.min(th - ry, Math.round((oldH / th) * subH)));
    let projection = v.projection;
    if (oldW > 0 && oldH > 0 && projection.length >= 16 && (oldW !== rw || oldH !== rh)) {
      const nextProj = [...projection];
      const scaleAspect = oldW / oldH / (rw / rh);
      nextProj[0] = (nextProj[0] ?? 1) * scaleAspect;
      projection = nextProj;
    }
    return { ...v, viewport: [rx, ry, rw, rh], projection };
  }

  /** Recomputes `views`, `overridden`, `modes`, and temporal/upscaling metadata from stored inputs. */
  function resolve(): void {
    const nextViews = extracted.map(applyViewportRect);
    const nextOverridden = new Set<string>();
    const added: CameraView[] = [];
    for (const [window, override] of overrides) {
      const { camera } = override;
      const i = nextViews.findIndex((v) =>
        camera === undefined
          ? v.window === window && v.path.id !== "icicle.ui"
          : v.camera === camera,
      );
      const view = nextViews[i];
      if (view) {
        nextViews[i] = withOverride(view, override);
        nextOverridden.add(view.id);
      } else if (camera === undefined) {
        const target = targets.windows.get(window);
        const made = target && cameraless(window, target, targets);
        if (made) {
          const applied = withOverride(applyViewportRect(made), override);
          added.push(applied);
          nextOverridden.add(applied.id);
        }
      }
    }
    const order = [...targets.windows.keys()];
    const rank = (v: CameraView) => order.indexOf(v.window as string);
    const ordered = [...nextViews];
    for (const a of added.sort((x, y) => rank(x) - rank(y))) {
      const aRank = rank(a);
      const insertAt = ordered.findIndex((o) => {
        if (o.window === a.window) return o.order > a.order;
        return o.window !== undefined && rank(o) > aRank;
      });
      if (insertAt === -1) ordered.push(a);
      else ordered.splice(insertAt, 0, a);
    }

    const nextModes = new Map<string, ViewMode>();
    const nextUpscaling = new Map<string, ResolvedUpscaling>();
    const enriched = ordered.map((v): CameraView => {
      const lowest =
        v.window !== undefined &&
        v.path.id !== "icicle.ui" &&
        ordered.find((o) => o.window === v.window && o.path.id !== "icicle.ui") === v;
      const mode =
        modeSettings.get(`camera:${v.camera}`) ??
        (lowest ? modeSettings.get(`window:${v.window}`) : undefined);
      if (mode) nextModes.set(v.id, mode);

      const is3dPerspective =
        v.path.id !== "icicle.2d" && v.path.id !== "icicle.ui" && v.projection[11] === -1;
      const lowest3d =
        is3dPerspective &&
        v.window !== undefined &&
        ordered.find(
          (o) =>
            o.window === v.window &&
            o.path.id !== "icicle.2d" &&
            o.path.id !== "icicle.ui" &&
            o.projection[11] === -1,
        ) === v;
      const requested = is3dPerspective
        ? (upscalingSettings.get(`camera:${v.camera}`) ??
          (lowest3d ? upscalingSettings.get(`window:${v.window}`) : undefined))
        : undefined;
      const [, , displayW, displayH] = v.viewport;
      const resolved = resolveUpscalingFor(
        requested,
        displayW,
        displayH,
        options?.upscaler,
        options?.adapterInfo,
      );
      if (resolved) nextUpscaling.set(v.id, resolved.upscaling);

      let temporal = temporalByView.get(v.id);
      if (!temporal) {
        temporal = { frameIndex: 0, forceReset: true };
        temporalByView.set(v.id, temporal);
      }
      const effRenderSize: readonly [number, number] = resolved?.renderSize ?? [displayW, displayH];
      const isOver = nextOverridden.has(v.id);
      const resetHistory =
        temporal.forceReset ||
        temporal.prevTransform === undefined ||
        temporal.prevProjection === undefined ||
        temporal.prevRenderSize?.[0] !== effRenderSize[0] ||
        temporal.prevRenderSize?.[1] !== effRenderSize[1] ||
        temporal.prevDisplaySize?.[0] !== displayW ||
        temporal.prevDisplaySize?.[1] !== displayH ||
        temporal.prevBackend !== resolved?.upscaling.backend ||
        temporal.prevCamera !== v.camera ||
        temporal.prevOverridden !== isOver;

      let jitterPx: Optional<readonly [number, number]>;
      let jitteredProjection: Optional<readonly number[]>;
      if (resolved?.upscaling.temporal) {
        jitterPx = haltonJitterPx(temporal.frameIndex, resolved.upscaling.jitterPhaseCount);
        jitteredProjection = Array.from(
          applyProjectionJitter(new Float32Array(v.projection), jitterPx, resolved.renderSize),
        );
      }

      return {
        ...v,
        ...(resolved ? { renderSize: resolved.renderSize, upscaling: resolved.upscaling } : {}),
        ...(jitterPx ? { jitterPx, jitteredProjection } : {}),
        ...(temporal.prevTransform ? { prevTransform: temporal.prevTransform } : {}),
        ...(temporal.prevProjection ? { prevProjection: temporal.prevProjection } : {}),
        resetHistory,
      };
    });

    views = enriched;
    overridden = nextOverridden;
    modes = nextModes;
    resolvedUpscaling = nextUpscaling;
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
      // A Camera's mode and upscaling go with it, so an Entity given a Camera again starts fresh.
      for (const map of [modeSettings, upscalingSettings]) {
        for (const key of map.keys()) {
          const entity = key.startsWith("camera:") ? Number(key.slice(7)) : undefined;
          if (entity !== undefined && !(world.alive(entity) && world.get(entity, Camera))) {
            map.delete(key);
          }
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
    setUpscaling(window, next, camera) {
      const key = camera === undefined ? `window:${window}` : `camera:${camera}`;
      if (!next?.enabled || next.backend === "none") {
        upscalingSettings.delete(key);
      } else {
        assertUpscalerAvailable(next.backend ?? "auto", options?.upscaler, options?.adapterInfo);
        upscalingSettings.set(key, next);
      }
      resolve();
    },
    upscalingSetting(window) {
      return upscalingSettings.get(`window:${window}`);
    },
    setViewportRect(window, rect) {
      if (rect) viewportRects.set(window, rect);
      else viewportRects.delete(window);
      resolve();
    },
    hasOverride(window) {
      return overrides.has(window);
    },
    removeWindow(window) {
      overrides.delete(window);
      viewportRects.delete(window);
      modeSettings.delete(`window:${window}`);
      upscalingSettings.delete(`window:${window}`);
      for (const v of extracted) {
        if (v.window === window) {
          modeSettings.delete(`camera:${v.camera}`);
          upscalingSettings.delete(`camera:${v.camera}`);
          temporalByView.delete(v.id);
        }
      }
      for (const v of views) {
        if (v.window === window) temporalByView.delete(v.id);
      }
      grids.delete(window);
      extracted = extracted.filter((v) => v.window !== window);
      resolve();
    },
    modeOf(id) {
      return modes.get(id) ?? "lit";
    },
    upscalingOf(id) {
      return resolvedUpscaling.get(id);
    },
    isOverridden(id) {
      return overridden.has(id);
    },
    advanceTemporal() {
      for (const v of views) {
        let temporal = temporalByView.get(v.id);
        if (!temporal) {
          temporal = { frameIndex: 0, forceReset: false };
          temporalByView.set(v.id, temporal);
        }
        const [, , displayW, displayH] = v.viewport;
        temporal.prevTransform = [...v.transform];
        temporal.prevProjection = [...v.projection];
        temporal.prevRenderSize = v.renderSize ? [...v.renderSize] : [displayW, displayH];
        temporal.prevDisplaySize = [displayW, displayH];
        temporal.prevBackend = v.upscaling?.backend;
        temporal.prevCamera = v.camera;
        temporal.prevOverridden = overridden.has(v.id);
        temporal.forceReset = false;
        if (v.upscaling?.temporal) temporal.frameIndex += 1;
      }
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

const upscaleBackends = [
  "auto",
  "none",
  "wgsl-fsr1",
  "wgsl-fsr",
  "dlss",
  "fsr3",
  "fsr4",
  "xess",
  "directsr",
  "metalfx",
] as const;

const upscaleQualities = [
  "nativeAA",
  "ultraQuality",
  "quality",
  "balanced",
  "performance",
  "ultraPerformance",
] as const;

/** A Window's requested upscaling, its defaults filled in; off when none was requested. */
function requestedUpscaling(options: Optional<UpscalingOptions>): WindowUpscaling {
  return {
    enabled: options?.enabled ?? false,
    backend: options?.backend ?? "auto",
    quality: options?.quality ?? "quality",
    ...(options?.renderScale !== undefined ? { renderScale: options.renderScale } : {}),
    sharpness: options?.sharpness ?? 0,
  };
}

const viewInfo = defineMethod({
  id: "render.view_info",
  summary:
    "Every View of the last frame, of a Step or a Redraw, in the order they ran: its Camera, target, Window and the target's size, Render Path, pixel viewport, view and projection matrices, View Mode, and optional upscaling metadata (a Window disabled with render.set_enabled has none, as when the Editor hides its panel); and every Window, enabled or not, with its size, whether it presents to a canvas, and its ground grid.",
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
        renderSize: schema.optional(numbers),
        upscaler: schema.optional(
          schema.object({
            backend: schema.enum(
              "none",
              "wgsl-fsr1",
              "wgsl-fsr",
              "dlss",
              "fsr3",
              "fsr4",
              "xess",
              "directsr",
              "metalfx",
            ),
            requestedBackend: schema.optional(schema.enum(...upscaleBackends)),
            quality: schema.enum(...upscaleQualities),
            renderScale: schema.number(),
            sharpness: schema.number(),
          }),
        ),
      }),
    ),
    windows: schema.array(
      schema.object({
        id: schema.string(),
        size: numbers,
        enabled: schema.boolean(),
        presented: schema.boolean(),
        grid: gridSchema,
        upscaling: schema.object({
          enabled: schema.boolean(),
          backend: schema.enum(...upscaleBackends),
          quality: schema.enum(...upscaleQualities),
          renderScale: schema.optional(schema.number()),
          sharpness: schema.number(),
        }),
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
        ...(v.renderSize ? { renderSize: [...v.renderSize] } : {}),
        ...(v.upscaling
          ? {
              upscaler: {
                backend: v.upscaling.backend,
                ...(v.upscaling.requestedBackend !== undefined
                  ? { requestedBackend: v.upscaling.requestedBackend }
                  : {}),
                quality: v.upscaling.quality,
                renderScale: v.upscaling.renderScale,
                sharpness: v.upscaling.sharpness,
              },
            }
          : {}),
      })),
      windows: [...windowsOf(rendered)].map(([id, { size, enabled, presented }]) => ({
        id,
        size: [size.width, size.height],
        enabled,
        presented: presented !== undefined,
        grid: rendered.grids.get(id) ?? null,
        upscaling: requestedUpscaling(rendered.upscalingSetting(id)),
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

const setUpscaling: MethodOf<"render.set_upscaling"> = defineMethod({
  id: "render.set_upscaling",
  summary:
    "Configures or disables temporal/spatial upscaling on a Window's lowest-order 3D View (or a named Camera on the main Window). Changes take effect from the next frame without modifying the World.",
  effect: "control",
  params: schema.object({
    ...windowParam,
    camera: schema.optional(entityRef),
    enabled: schema.boolean(),
    backend: schema.optional(schema.enum(...upscaleBackends)),
    quality: schema.optional(schema.enum(...upscaleQualities)),
    renderScale: schema.optional(schema.number()),
    sharpness: schema.optional(schema.number()),
  }),
  result: schema.empty(),
  handle({ window, camera, enabled, backend, quality, renderScale, sharpness }, app) {
    const views = viewsOf(app);
    const id = knownWindow(views, window ?? "main");
    const entity = camera === undefined ? undefined : windowCamera(app.world, id, camera, "camera");
    if (
      renderScale !== undefined &&
      !(Number.isFinite(renderScale) && renderScale > 0 && renderScale <= 1)
    ) {
      throw new IcicleError("icicle.invalid_params", "renderScale must be in (0, 1].", {
        path: "renderScale",
      });
    }
    if (
      sharpness !== undefined &&
      !(Number.isFinite(sharpness) && sharpness >= 0 && sharpness <= 1)
    ) {
      throw new IcicleError("icicle.invalid_params", "sharpness must be in [0, 1].", {
        path: "sharpness",
      });
    }
    views.setUpscaling(
      id,
      enabled
        ? {
            enabled: true,
            ...(backend !== undefined ? { backend } : {}),
            ...(quality !== undefined ? { quality } : {}),
            ...(renderScale !== undefined ? { renderScale } : {}),
            ...(sharpness !== undefined ? { sharpness } : {}),
          }
        : null,
      entity,
    );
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

/** Lists every Camera's View and resolves View Overrides, View Modes, Ground Grids, and upscaling state. */
export const RenderViewsPlugin: Plugin = definePlugin({
  name: "icicle.renderViews",
  requires: [CameraPlugin],
  register: [RenderViews, extract, viewInfo, setViewOverride, setViewMode, setGrid, setUpscaling],
});
