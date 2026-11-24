import {
  ComponentKind,
  definePlugin,
  type Entity,
  type EntityRef,
  Extract,
  entityRef,
  GlobalTransform,
  globalMatrix,
  IcicleError,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  resolveEntity,
  type Schema,
  schema,
  system,
  type Tuple,
  type World,
  world,
} from "@icicle-engine/core";
import { fromAffine, invert } from "../forward-plus/view-math.ts";
import { Camera, type CameraView, projectionMatrix, type ViewTargets } from "./camera.ts";
import { MeshExtract, MeshRenderer } from "./mesh-renderer.ts";
import { Sprite, SpritePool, spriteSize } from "./sprites.ts";
import { type ViewMode, viewModeOf, viewModes } from "./view-mode.ts";
import { knownWindow, RenderViews, RenderViewsPlugin, viewsOf, windowsOf } from "./views.ts";

/** A View Override: where the overridden View looks from and how it projects. */
export interface ViewOverride {
  /** The Camera whose View it replaces; the Window's lowest-order View's by default. */
  readonly camera?: EntityRef | undefined;
  /** World from view; scale is 1. */
  readonly transform: { readonly translation: number[]; readonly rotation: number[] };
  readonly projection: {
    readonly kind: "perspective" | "orthographic";
    /** Perspective: vertical field of view in radians; π/4 by default. */
    readonly fovY?: number | undefined;
    /** Orthographic: meters visible vertically; 10 by default. */
    readonly height?: number | undefined;
    readonly near: number;
    readonly far: number;
  };
}

type Override = Omit<ViewOverride, "camera"> & { readonly camera: Entity | undefined };

/** The View Overrides in effect by Window id, and the Views as Extract last listed them before them. */
interface ViewOverrideState {
  overrides: Map<string, Override>;
  extracted: readonly CameraView[];
}

const ViewOverrideState: ObjectResource<ViewOverrideState> = objectResource<ViewOverrideState>(
  "icicle.ViewOverride",
  1,
  { state: false },
);

/** The View Overrides in effect by Window id, which the owner of the Windows reads and prunes. */
export function viewOverrides(world: World): Map<string, unknown> {
  return world.resource(ViewOverrideState)?.overrides ?? new Map();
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
): CameraView | undefined {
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

/** The Views with each overridden one's matrices replaced. */
function overridden(
  { overrides, extracted }: ViewOverrideState,
  targets: ViewTargets,
): readonly CameraView[] {
  const views = [...extracted];
  const added: CameraView[] = [];
  for (const [window, override] of overrides) {
    const { camera } = override;
    const i = views.findIndex((v) =>
      camera === undefined ? v.window === window : v.camera === camera,
    );
    const view = views[i];
    if (view) views[i] = withOverride(view, override);
    const target = targets.windows.get(window);
    const made = !view && camera === undefined && target && cameraless(window, target, targets);
    if (made) added.push(withOverride(made, override));
  }
  const order = [...targets.windows.keys()];
  const rank = (v: CameraView) => order.indexOf(v.window as string);
  return [...views, ...added.sort((a, b) => rank(a) - rank(b))];
}

/** `view` with the matrices of `override`. */
function withOverride(view: CameraView, { transform, projection: p }: Override): CameraView {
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
  const world = globalMatrix({
    translation: transform.translation as Tuple<number, 3>,
    rotation: transform.rotation as Tuple<number, 4>,
    scale: [1, 1, 1],
  });
  return { ...view, transform: world, projection };
}

const applyOverride = system("icicle.viewOverride.apply", { world: world() }, ({ world }) => {
  const [views, state] = [world.resource(RenderViews), world.resource(ViewOverrideState)];
  if (!(views && state)) return;
  state.extracted = views.views;
  views.views = overridden(state, views.targets);
});

/** One View of the last completed Step's frame, for a client that projects and unprojects points. */
export interface ViewInfo {
  readonly id: string;
  /** Null for the View a View Override adds when no Camera renders to its Window. */
  readonly camera: Entity | null;
  readonly target: "window" | "image";
  /** The Window it renders to; null for a View onto an image. */
  readonly window: string | null;
  /** The Render Path it runs. */
  readonly path: string;
  /** The target's width and height in pixels. */
  readonly size: readonly number[];
  /** x, y, width and height in pixels, from the target's top-left corner. */
  readonly viewport: readonly number[];
  /** Whether a View Override set its matrices. */
  readonly override: boolean;
  /** View from world, column-major like a WGSL `mat4x4f`. */
  readonly view: readonly number[];
  /** Clip from view, column-major. */
  readonly projection: readonly number[];
  /** The View Mode it renders in. */
  readonly mode: ViewMode;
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

/** One Window of the App, as `render.view_info` lists it. */
export interface WindowInfo {
  readonly id: string;
  /** Width and height in pixels. */
  readonly size: readonly number[];
  /** As `render.set_enabled {window}` last left it; a disabled Window has no View. */
  readonly enabled: boolean;
  /** Whether it presents to a canvas rather than a texture of its own. */
  readonly presented: boolean;
}

type ViewInfoResult = { views: ViewInfo[]; windows: WindowInfo[] };

const viewInfo: InspectionMethod<Record<never, never>, ViewInfoResult> = inspectionMethod({
  id: "render.view_info",
  summary:
    "Every View of the last completed Step's frame in the order they ran: its Camera, target, Window and the target's size, Render Path, pixel viewport, view and projection matrices, and View Mode; and every Window, enabled or not, with its size and whether it presents to a canvas.",
  effect: "read",
  params: schema.object({}),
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
      }),
    ),
  }),
  handle(_, app) {
    const rendered = viewsOf(app);
    const { views } = rendered;
    const extracted = app.world.resource(ViewOverrideState)?.extracted ?? [];
    return {
      views: views.map((v) => ({
        id: v.id,
        camera: v.camera === noCamera ? null : v.camera,
        target: v.window === undefined ? "image" : "window",
        window: v.window ?? null,
        path: v.path.id,
        size: [v.target.width, v.target.height],
        viewport: [...v.viewport],
        override: !extracted.includes(v),
        view: invert(fromAffine(v.transform)),
        projection: [...v.projection],
        mode: viewModeOf(rendered, v.id),
      })),
      windows: [...windowsOf(rendered)].map(([id, { size, enabled, presented }]) => ({
        id,
        size: [size.width, size.height],
        enabled,
        presented: presented !== undefined,
      })),
    };
  },
});

type SetViewOverrideParams = { window?: string | undefined; override: ViewOverride | null };

const setViewOverride: InspectionMethod<
  SetViewOverrideParams,
  Record<never, never>
> = inspectionMethod({
  id: "render.set_view_override",
  summary:
    "Sets or, with null, clears a Window's View Override, the `main` Window's by default: one View's pose and projection, the Window's lowest-order View's unless `camera` names a Camera, which only the `main` Window has. A Window without Cameras gets a View of its own for it. It applies to the last frame at once and to every later one, and changes neither the World nor any Camera.",
  effect: "control",
  params: schema.object({
    /** The id of a Window `render.view_info` lists; `main` by default. */
    window: schema.optional(schema.string()),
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
  result: schema.object({}),
  handle(params, app) {
    const { override } = params;
    const views = viewsOf(app);
    const window = knownWindow(views, params.window ?? "main");
    const state = app.world.resource(ViewOverrideState) as ViewOverrideState;
    let camera: Entity | undefined;
    if (override?.camera !== undefined && window !== "main") {
      throw new IcicleError(
        "icicle.invalid_params",
        `Window "${window}" has no Cameras; only the main Window does.`,
        { path: "override.camera" },
      );
    }
    if (override?.camera !== undefined) {
      camera = resolveEntity(app.world, override.camera, "override.camera");
      if (app.world.get(camera, Camera) === undefined) {
        throw new IcicleError("icicle.invalid_params", `Entity ${camera} has no Camera.`, {
          path: "override.camera",
        });
      }
    }
    if (override && !(override.projection.far > override.projection.near)) {
      throw new IcicleError("icicle.invalid_params", "Invalid params: far must exceed near.", {
        path: "override.projection.far",
      });
    }
    if (override) state.overrides.set(window, { ...override, camera });
    else state.overrides.delete(window);
    views.views = overridden(state, views.targets);
    return {};
  },
});

/** A world-space axis-aligned box. */
export interface Bounds {
  readonly min: number[];
  readonly max: number[];
}

const bounds: InspectionMethod<{ entities: EntityRef[] }, Bounds | null> = inspectionMethod({
  id: "render.bounds",
  summary:
    "The world-space axis-aligned box around the resident Meshes and the Sprites the given Entities draw, as of their GlobalTransforms now; null when none draws one.",
  effect: "read",
  params: schema.object({ entities: schema.array(entityRef) }),
  result: schema.union(schema.object({ min: numbers, max: numbers }), schema.literal(null)),
  handle({ entities }, app) {
    const { world, registry } = app;
    const has = (c: unknown) => registry.entries(ComponentKind).some((e) => e.value === c);
    const meshes = has(MeshRenderer) ? world.resource(MeshExtract) : undefined;
    const sprites = has(Sprite) ? world.resource(SpritePool) : undefined;
    /** The local box an Entity draws, min then max corner: its Mesh's, or its Sprite's quad. */
    const localBox = (entity: Entity): readonly number[] | undefined => {
      const renderer = meshes && world.get(entity, MeshRenderer);
      if (renderer) return meshes?.resolve(renderer.mesh, renderer.material)?.mesh.aabb;
      const sprite = sprites && world.get(entity, Sprite);
      if (!(sprites && sprite)) return undefined;
      const [w, h] = spriteSize(sprite, sprites.textureSize);
      const [ax, ay] = sprite.anchor;
      return [-ax * w, -ay * h, 0, (1 - ax) * w, (1 - ay) * h, 0];
    };
    let box: Bounds | null = null;
    entities.forEach((ref, i) => {
      const entity = resolveEntity(world, ref, `entities[${i}]`);
      const global = world.get(entity, GlobalTransform);
      const aabb = localBox(entity);
      if (!(aabb && global)) return;
      const m = global.matrix;
      const at = (k: number) => m[k] as number;
      const half = [0, 1, 2].map((k) => ((aabb[k + 3] as number) - (aabb[k] as number)) / 2);
      const center = [0, 1, 2].map((k) => (aabb[k] as number) + (half[k] as number));
      for (let r = 0; r < 3; r++) {
        const row = [at(4 * r), at(4 * r + 1), at(4 * r + 2)];
        const c = row.reduce((sum, v, k) => sum + v * (center[k] as number), at(4 * r + 3));
        // The transformed box's half extent along world axis r: |row| dotted with the local one.
        const e = row.reduce((sum, v, k) => sum + Math.abs(v) * (half[k] as number), 0);
        box ??= { min: [Infinity, Infinity, Infinity], max: [-Infinity, -Infinity, -Infinity] };
        box.min[r] = Math.min(box.min[r] as number, c - e);
        box.max[r] = Math.max(box.max[r] as number, c + e);
      }
    });
    return box;
  },
});

/** View Override and the `render.*` methods a viewport camera needs. */
export const ViewOverridePlugin: Plugin = definePlugin({
  name: "icicle.viewOverride",
  requires: [RenderViewsPlugin],
  build(app) {
    app
      .add(ResourceKind, ViewOverrideState)
      .add(InspectionMethodKind, viewInfo)
      .add(InspectionMethodKind, setViewOverride)
      .add(InspectionMethodKind, bounds)
      .addSystems(Extract, [applyOverride], { after: ["icicle.views.extract"] });
  },
  start({ world }) {
    world.insertResource(ViewOverrideState, { overrides: new Map(), extracted: [] });
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.view_info": { params: Record<never, never>; result: ViewInfoResult };
    "render.set_view_override": { params: SetViewOverrideParams; result: Record<never, never> };
    "render.bounds": { params: { entities: EntityRef[] }; result: Bounds | null };
  }
}
