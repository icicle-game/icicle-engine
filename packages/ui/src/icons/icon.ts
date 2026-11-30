import type { DesignTokens } from "../tokens/tokens.ts";
import type { UiColor, UiNode } from "../ui-tree.ts";
import {
  ICON_CODEPOINT_BASE,
  ICON_NAMES,
  ICON_SIZE_STRIDE,
  ICON_SIZES,
  type IconName,
  type IconSize,
} from "./icon-names.generated.ts";

/** A node's icon: a glyph of the Text Engine's `icon` family, drawn in the inherited `color`. */
export interface UiIcon {
  readonly name: IconName;
  readonly size: IconSize;
}

/** What an icon's color means; a control picks the tone from its own state. */
export type IconTone =
  | "default"
  | "strong"
  | "muted"
  | "disabled"
  | "accent"
  | "onAccent"
  | "success"
  | "warning"
  | "danger"
  | "info"
  | "playRunning"
  | "playPaused";

/** The icon font's code point for the icon at a size tier; it changes with each font build. */
export function iconCodePoint(name: IconName, size: IconSize): number {
  return (
    ICON_CODEPOINT_BASE + ICON_SIZES.indexOf(size) * ICON_SIZE_STRIDE + ICON_NAMES.indexOf(name)
  );
}

/** A node that shows the icon at `size` x `size` in the color it inherits. */
export function icon(name: IconName, size: IconSize = 16): UiNode {
  return { icon: { name, size } };
}

export function iconToneColor(t: DesignTokens, tone: IconTone): UiColor {
  const c = t.color;
  switch (tone) {
    case "default":
      return c.text.secondary;
    case "strong":
      return c.text.primary;
    case "muted":
      return c.text.tertiary;
    case "disabled":
      return c.text.disabled;
    case "accent":
      return c.accent.base;
    case "onAccent":
      return c.text.onAccent;
    case "playRunning":
      return c.play.running;
    case "playPaused":
      return c.play.paused;
    default:
      return c.status[tone];
  }
}
