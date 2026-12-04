import { definePluginGroup, type PluginGroup } from "@icicle-engine/core";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { GiPlugin } from "./gi-plugin.ts";
import { LightingPlugin } from "./lighting.ts";
import { LightmapPlugin } from "./lightmap-plugin.ts";
import { ParticlePlugin } from "./particles.ts";
import { Path2dPlugin } from "./path-2d-plugin.ts";
import { RenderPlugin } from "./render-plugin.ts";
import { VisibilityBufferPlugin } from "./visibility-buffer-plugin.ts";

/** The default render Plugins: forward+, visibility buffer, real-time GI, particles, and `icicle.2d`. */
export const RenderPlugins: PluginGroup = definePluginGroup("RenderPlugins", [
  RenderPlugin,
  ForwardPlusPlugin,
  VisibilityBufferPlugin,
  LightingPlugin,
  GiPlugin,
  LightmapPlugin,
  Path2dPlugin,
  ParticlePlugin,
]);
