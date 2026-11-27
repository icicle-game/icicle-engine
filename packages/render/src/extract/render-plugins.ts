import { definePluginGroup, type PluginGroup } from "@icicle-engine/core";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { Path2dPlugin } from "./path-2d-plugin.ts";
import { RenderPlugin } from "./render-plugin.ts";
import { VisibilityBufferPlugin } from "./visibility-buffer-plugin.ts";

/** The default render Plugins: forward+ and visibility buffer for 3D Cameras, and `icicle.2d` for 2D ones. */
export const RenderPlugins: PluginGroup = definePluginGroup("RenderPlugins", [
  RenderPlugin,
  ForwardPlusPlugin,
  VisibilityBufferPlugin,
  Path2dPlugin,
]);
