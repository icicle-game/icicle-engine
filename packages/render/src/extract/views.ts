import {
  type App,
  definePlugin,
  Extract,
  IcicleError,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  type System,
  system,
  world,
} from "@icicle-engine/core";
import { CameraPlugin, type CameraView, extractViews, type ViewTargets } from "./camera.ts";
import type { ViewMode } from "./view-mode.ts";

/** The render side's Views: whoever owns the targets sets `targets`; Extract refills `views` each Step. */
export interface RenderViews {
  targets: ViewTargets;
  views: readonly CameraView[];
  /** Each View's View Mode by View id, lit ones left out; ViewModePlugin refills it after `views`. */
  modes?: ReadonlyMap<string, ViewMode>;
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
  if (views) views.views = extractViews(world, views.targets);
});

/** Lists every Camera's View into RenderViews during Extract. */
export const RenderViewsPlugin: Plugin = definePlugin({
  name: "icicle.renderViews",
  requires: [CameraPlugin],
  build(app) {
    app.add(ResourceKind, RenderViews).addSystems(Extract, [extract]);
  },
});
