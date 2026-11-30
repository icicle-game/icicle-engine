import type { Optional } from "@icicle-engine/core";
import type { UiColor } from "../ui-tree.ts";
import { oklch } from "./color.ts";
import type { ColorTokenName } from "./derive.ts";

export type ThemeMode = "dark" | "light";

/** The five inputs every color token of a Theme is derived from. */
export interface ThemeSeeds {
  readonly mode: ThemeMode;
  /** Hue `[0, 360)` and chroma `[0, 0.04]` shared by every neutral. */
  readonly base: { readonly hue: number; readonly chroma: number };
  /** The single interface accent. */
  readonly accent: UiColor;
  /** Viewport selection color, distinct from the interface accent. */
  readonly highlight: UiColor;
  /** `[0, 1]`: step between surface levels and strength of text alpha, borders and state overlays. */
  readonly contrast: number;
}

export interface ThemeDefinition {
  readonly id: string;
  readonly name: string;
  readonly source: "builtin" | "user";
  readonly seeds: ThemeSeeds;
  readonly overrides: Partial<Record<ColorTokenName, UiColor>>;
}

export const DEFAULT_THEME_ID = "glacier";

const glacierSeeds: ThemeSeeds = {
  mode: "dark",
  base: { hue: 250, chroma: 0.01 },
  accent: oklch(0.7, 0.14, 235),
  highlight: oklch(0.72, 0.17, 55),
  contrast: 0.5,
};

const builtin = (id: string, name: string, seeds: ThemeSeeds): ThemeDefinition => ({
  id,
  name,
  source: "builtin",
  seeds,
  overrides: {},
});

export const BUILTIN_THEMES: readonly ThemeDefinition[] = [
  builtin("glacier", "Glacier", glacierSeeds),
  builtin("glacier-light", "Glacier Light", { ...glacierSeeds, mode: "light" }),
  builtin("basalt", "Basalt", {
    ...glacierSeeds,
    base: { hue: 70, chroma: 0.01 },
    accent: oklch(0.74, 0.11, 165),
  }),
  builtin("glacier-contrast", "Glacier High Contrast", {
    mode: "dark",
    base: { hue: 250, chroma: 0 },
    accent: oklch(0.78, 0.15, 235),
    highlight: oklch(0.78, 0.17, 55),
    contrast: 1,
  }),
];

/** The built-in theme with this id. */
export function builtinTheme(id: string): Optional<ThemeDefinition> {
  return BUILTIN_THEMES.find((t) => t.id === id);
}
