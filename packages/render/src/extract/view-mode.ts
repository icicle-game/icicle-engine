import {
  definePlugin,
  type Entity,
  type EntityRef,
  Extract,
  entityRef,
  IcicleError,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  resolveEntity,
  schema,
  system,
  world,
} from "@icicle-engine/core";
import { Camera } from "./camera.ts";
import { RenderViews, RenderViewsPlugin, viewsOf } from "./views.ts";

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
  views: { readonly modes?: ReadonlyMap<string, ViewMode> | undefined },
  id: string,
): ViewMode {
  return views.modes?.get(id) ?? "lit";
}

/** The View Modes set, by Camera; null for the default target, the lowest-order window View. Never lit. */
interface ViewModeState {
  modes: Map<Entity | null, ViewMode>;
}

const ViewModeState: ObjectResource<ViewModeState> = objectResource<ViewModeState>(
  "icicle.ViewMode",
  1,
  { state: false },
);

/** Each View's mode by View id, those left lit out: its Camera's own, else the default target's. */
function resolve({ modes }: ViewModeState, { views, targets }: RenderViews): Map<string, ViewMode> {
  const main = views.find((v) => v.target === targets.window);
  const out = new Map<string, ViewMode>();
  for (const v of views) {
    const mode = modes.get(v.camera) ?? (v === main ? modes.get(null) : undefined);
    if (mode) out.set(v.id, mode);
  }
  return out;
}

const apply = system("icicle.viewMode.apply", { world: world() }, ({ world }) => {
  const [views, state] = [world.resource(RenderViews), world.resource(ViewModeState)];
  if (views && state) views.modes = resolve(state, views);
});

type SetViewModeParams = { camera?: EntityRef | undefined; mode: ViewMode };

const setViewMode: InspectionMethod<SetViewModeParams, Record<never, never>> = inspectionMethod({
  id: "render.set_view_mode",
  summary:
    'Sets the View Mode of one View, the lowest-order window View unless `camera` names another: what it renders instead of its lit image, from the next frame on, a screenshot\'s included; "lit" clears it. A mode its Render Path cannot show leaves the View lit: the 2D path shows only "unlit" (its normal look) and "instances". "normals" shows interpolated vertex normals without normal maps; "lighting" shows toon Materials physically lit, without their shade boundary. The World is unchanged.',
  effect: "control",
  params: schema.object({ camera: schema.optional(entityRef), mode: schema.enum(...viewModes) }),
  result: schema.object({}),
  handle({ camera, mode }, app) {
    const views = viewsOf(app);
    const state = app.world.resource(ViewModeState) as ViewModeState;
    let entity: Entity | null = null;
    if (camera !== undefined) {
      entity = resolveEntity(app.world, camera, "camera");
      if (app.world.get(entity, Camera) === undefined) {
        throw new IcicleError("icicle.invalid_params", `Entity ${entity} has no Camera.`, {
          path: "camera",
        });
      }
    }
    if (mode === "lit") state.modes.delete(entity);
    else state.modes.set(entity, mode);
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
