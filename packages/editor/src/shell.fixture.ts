import {
  builtinTheme,
  type DesignTokens,
  resolveDesignTokens,
  type ThemeDefinition,
} from "@icicle-engine/ui";
import { groupOf, presetLayout } from "./dock/model.ts";

/** The default-density Design Tokens' sizes, so a test's coordinates follow the shell's. */
export const size: DesignTokens["size"] = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
}).size;

/** How tall the Dock of a 900 px window is. */
export const DOCK_HEIGHT: number = 900 - size.header - size.statusBar - size.island.gap;

/** Where the bottom group of a preset Layout starts in a 1600 x 900 window. */
export const bottomTop = (preset: "default" | "animate" | "vfx"): number =>
  size.header +
  DOCK_HEIGHT -
  (groupOf(presetLayout(preset, 1600, DOCK_HEIGHT), "assets")?.size ?? Number.NaN);

/** Where the Viewport's picture starts and ends in a 1600 x 900 window in the Default Layout. */
export const PICTURE_TOP: number = size.header + size.tab;
export const PICTURE_BOTTOM: number = bottomTop("default") - size.island.gap;
