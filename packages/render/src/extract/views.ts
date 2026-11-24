import {
  type App,
  closest,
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
