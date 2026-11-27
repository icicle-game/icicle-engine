import {
  definePlugin,
  type EntityRef,
  Extract,
  entityRef,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type ObjectResource,
  type Optional,
  objectResource,
  type Plugin,
  ResourceKind,
  schema,
  system,
  type World,
  world,
} from "@icicle-engine/core";
import { Camera } from "./camera.ts";
import {
  knownWindow,
  RenderViews,
  RenderViewsPlugin,
  viewsOf,
  windowCamera,
  windowParam,
} from "./views.ts";

/** Every View Mode, in menu order; a mode's index is its number in the View uniform's `counts.z`. */
export const viewModes = [
  "lit",
  "unlit",
  "lighting",
  "wireframe",
  "litWireframe",
  "normals",
  "depth",
  "instances",
] as const;

/** What a View renders instead of its lit image; `lit` is the normal image. */
export type ViewMode = (typeof viewModes)[number];

/** The View Mode of View `id`. */
export function viewModeOf(
  views: { readonly modes?: Optional<ReadonlyMap<string, ViewMode>> },
  id: string,
): ViewMode {
  return views.modes?.get(id) ?? "lit";
}

/**
 * The View Modes set, by `camera:<e>` for a Camera's View or `window:<id>` for the default target,
 * the Window's lowest-order View. Never lit.
 */
interface ViewModeState {
  modes: Map<string, ViewMode>;
}

const ViewModeState: ObjectResource<ViewModeState> = objectResource<ViewModeState>(
  "icicle.ViewMode",
  1,
  { state: false },
);

/** Drops the View Mode set for Window `window`'s default target. */
export function forgetWindowMode(world: World, window: string): void {
  world.resource(ViewModeState)?.modes.delete(`window:${window}`);
}

/** Each View's mode by View id, those left lit out: its Camera's own, else its Window's default. */
function resolve({ modes }: ViewModeState, { views }: RenderViews): Map<string, ViewMode> {
  const out = new Map<string, ViewMode>();
  for (const v of views) {
    const lowest = v.window !== undefined && views.find((o) => o.window === v.window) === v;
    const mode =
      modes.get(`camera:${v.camera}`) ?? (lowest ? modes.get(`window:${v.window}`) : undefined);
    if (mode) out.set(v.id, mode);
  }
  return out;
}

const apply = system("icicle.viewMode.apply", { world: world() }, ({ world }) => {
  const [views, state] = [world.resource(RenderViews), world.resource(ViewModeState)];
  if (!(views && state)) return;
  // A Camera's mode goes with it, so an Entity given a Camera again starts lit.
  for (const key of state.modes.keys()) {
    const entity = key.startsWith("camera:") ? Number(key.slice(7)) : undefined;
    if (entity !== undefined && !(world.alive(entity) && world.get(entity, Camera))) {
      state.modes.delete(key);
    }
  }
  views.modes = resolve(state, views);
});

type SetViewModeParams = {
  window?: Optional<string>;
  camera?: Optional<EntityRef>;
  mode: ViewMode;
};

const setViewMode: InspectionMethod<SetViewModeParams, Record<never, never>> = inspectionMethod({
  id: "render.set_view_mode",
  summary:
    'Sets the View Mode of one View, the lowest-order View of a Window, the `main` Window by default, unless `camera` names a Camera, which only the `main` Window has: what it renders instead of its lit image, from the next frame on, a screenshot\'s included; "lit" clears it. A mode its Render Path cannot show leaves the View lit: the 2D path shows only "unlit" (its normal look) and "instances". "normals" shows interpolated vertex normals without normal maps; "lighting" shows toon Materials physically lit, without their shade boundary. The World is unchanged.',
  effect: "control",
  params: schema.object({
    ...windowParam,
    camera: schema.optional(entityRef),
    mode: schema.enum(...viewModes),
  }),
  result: schema.object({}),
  handle({ camera, mode, ...params }, app) {
    const views = viewsOf(app);
    const window = knownWindow(views, params.window ?? "main");
    const state = app.world.resource(ViewModeState) as ViewModeState;
    const key =
      camera === undefined
        ? `window:${window}`
        : `camera:${windowCamera(app.world, window, camera, "camera")}`;
    if (mode === "lit") state.modes.delete(key);
    else state.modes.set(key, mode);
    views.modes = resolve(state, views);
    return {};
  },
});

/** View Mode: per-View debug images, set with `render.set_view_mode` and read in `render.view_info`. */
export const ViewModePlugin: Plugin = definePlugin({
  name: "icicle.viewMode",
  requires: [RenderViewsPlugin],
  build(app) {
    app
      .add(ResourceKind, ViewModeState)
      .add(InspectionMethodKind, setViewMode)
      // After a View Override, which may add the window View this resolves the default mode for.
      .addSystems(Extract, [apply], {
        after: ["icicle.views.extract", "icicle.viewOverride.apply"],
      });
  },
  start({ world }) {
    world.insertResource(ViewModeState, { modes: new Map() });
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.set_view_mode": { params: SetViewModeParams; result: Record<never, never> };
  }
}
