import {
  type App,
  closest,
  definePlugin,
  type Entity,
  type EntityRef,
  Extract,
  IcicleError,
  type ObjectResource,
  type Optional,
  objectResource,
  type Plugin,
  ResourceKind,
  resolveEntity,
  type Schema,
  type System,
  schema,
  system,
  type World,
  world,
} from "@icicle-engine/core";
import { Camera, CameraPlugin, type CameraView, extractViews, type ViewTargets } from "./camera.ts";
import type { GridSettings } from "./grid.ts";
import type { ViewMode } from "./view-mode.ts";

/** The render side's Views: whoever owns the targets sets `targets`; Extract refills `views` each Step. */
export interface RenderViews {
  targets: ViewTargets;
  views: readonly CameraView[];
  /** Whether Extract lists Views this Step; false when rendering is disabled or the device is lost. */
  enabled?: boolean;
  /** Each View's View Mode by View id, lit ones left out; ViewModePlugin refills it after `views`. */
  modes?: ReadonlyMap<string, ViewMode>;
  /** Each Window's Ground Grid, its defaults filled in, by Window id; `render.set_grid` sets it. */
  grids?: Map<string, GridSettings>;
  /** Every Window, enabled or not, by id in the order they were added; absent, those of `targets`. */
  windows?: ReadonlyMap<string, WindowState>;
}

/** A Window as the owner of the targets keeps it. */
export interface WindowState {
  readonly size: { readonly width: number; readonly height: number };
  readonly enabled: boolean;
  /** Where it presents; undefined when it renders to a texture of its own. */
  readonly presented: unknown;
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

export const RenderViews: ObjectResource<RenderViews> = objectResource<RenderViews>(
  "icicle.RenderViews",
  1,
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

const extract: System = system("icicle.views.extract", { world: world() }, ({ world }) => {
  const views = world.resource(RenderViews);
  if (views && views.enabled !== false) views.views = extractViews(world, views.targets);
});

/** Lists every Camera's View into RenderViews during Extract. */
export const RenderViewsPlugin: Plugin = definePlugin({
  name: "icicle.renderViews",
  requires: [CameraPlugin],
  build(app) {
    app.add(ResourceKind, RenderViews).addSystems(Extract, [extract]);
  },
});
