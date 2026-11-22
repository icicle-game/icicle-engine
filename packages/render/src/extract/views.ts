import {
  definePlugin,
  Extract,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  type System,
  system,
  world,
} from "@icicle-engine/core";
import { CameraPlugin, type CameraView, extractViews, type ViewTargets } from "./camera.ts";

/** The render side's Views: whoever owns the targets sets `targets`; Extract refills `views` each Step. */
export interface RenderViews {
  targets: ViewTargets;
  views: readonly CameraView[];
}

export const RenderViews: ObjectResource<RenderViews> = objectResource<RenderViews>(
  "icicle.RenderViews",
  1,
  { state: false },
);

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
