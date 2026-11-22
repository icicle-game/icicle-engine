import { type PluginGroup, pluginGroup } from "@icicle-engine/core";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { Path2dPlugin } from "./path-2d-plugin.ts";
import { RenderPlugin } from "./render-plugin.ts";

/** The default render Plugins: forward+ for 3D Cameras and `icicle.2d` for 2D ones. */
export const RenderPlugins: PluginGroup = pluginGroup("RenderPlugins", [
  RenderPlugin,
  ForwardPlusPlugin,
  Path2dPlugin,
]);
