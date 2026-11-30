import type { UiColor, UiStyle } from "../ui-tree.ts";
import { composite } from "./color.ts";
import { type ColorTokens, deriveColorTokens } from "./derive.ts";
import {
  type BlurTokens,
  blur,
  type Density,
  type ElevationTokens,
  elevationTokens,
  type MotionTokens,
  motionTokens,
  type RadiusTokens,
  radius,
  type SizeTokens,
  type SpaceTokens,
  type StrokeTokens,
  sizeTokens,
  space,
  stroke,
  type TypeTokens,
  type,
} from "./scale.ts";
import type { ThemeDefinition } from "./theme.ts";

const CLEAR: UiColor = [0, 0, 0, 0];

interface FillRecipe {
  readonly fill: UiColor;
  readonly hover: UiColor;
  readonly press: UiColor;
  readonly text: UiColor;
}

/** Widget recipes composed from semantic tokens; internal to widgets, never overridden by theme files. */
export interface ComponentTokens {
  readonly button: FillRecipe & {
    readonly height: number;
    readonly radius: number;
    readonly padX: number;
  };
  readonly buttonPrimary: FillRecipe;
  readonly buttonGhost: FillRecipe;
  readonly input: {
    readonly fill: UiColor;
    readonly border: UiColor;
    readonly borderHover: UiColor;
    readonly text: UiColor;
    readonly placeholder: UiColor;
    readonly height: number;
    readonly radius: number;
  };
  readonly tab: {
    readonly text: UiColor;
    readonly textActive: UiColor;
    readonly indicator: UiColor;
    readonly height: number;
  };
  readonly row: {
    readonly hover: UiColor;
    readonly selected: UiColor;
    readonly height: number;
    readonly radius: number;
    readonly inset: number;
  };
  readonly overlay: { readonly fill: UiColor; readonly border: UiColor; readonly radius: number };
  /** The Command Palette's input row and list rows. */
  readonly palette: { readonly input: number; readonly row: number };
  /**
   * The header's controls: their height, and the fill of those with one, which sits on the app
   * surface where the control surface would vanish in a light Theme.
   */
  readonly header: { readonly control: number; readonly controlBg: UiColor };
}

function componentTokens(
  color: ColorTokens,
  size: SizeTokens,
  mode: "dark" | "light",
): ComponentTokens {
  const fill = (base: UiColor, text: UiColor): FillRecipe => ({
    fill: base,
    hover: composite(color.state.hover, base),
    press: composite(color.state.press, base),
    text,
  });
  return {
    button: {
      ...fill(color.surface.control, color.text.primary),
      height: size.control,
      radius: radius.sm,
      padX: size.pad.controlX,
    },
    buttonPrimary: fill(color.accent.solid, color.text.onAccent),
    buttonGhost: {
      fill: CLEAR,
      hover: color.state.hover,
      press: color.state.press,
      text: color.text.secondary,
    },
    input: {
      fill: color.surface.input,
      border: color.border.default,
      borderHover: color.border.strong,
      text: color.text.primary,
      placeholder: color.text.tertiary,
      height: size.control,
      radius: radius.sm,
    },
    tab: {
      text: color.text.secondary,
      textActive: color.text.primary,
      indicator: color.accent.base,
      height: size.tab,
    },
    row: {
      hover: color.state.hover,
      selected: color.selection.focused,
      height: size.row,
      radius: radius.sm,
      inset: space[1],
    },
    overlay: { fill: color.surface.overlay, border: color.border.default, radius: radius.md },
    palette: { input: 40, row: size.fieldRow },
    header: {
      control: size.control + 4,
      controlBg: mode === "dark" ? color.surface.control : color.surface.panel,
    },
  };
}

export interface DesignTokens {
  readonly theme: ThemeDefinition;
  readonly density: Density;
  readonly reduceMotion: boolean;
  readonly color: ColorTokens;
  readonly size: SizeTokens;
  readonly space: SpaceTokens;
  readonly type: TypeTokens;
  readonly radius: RadiusTokens;
  readonly stroke: StrokeTokens;
  readonly blur: BlurTokens;
  readonly elevation: ElevationTokens;
  readonly motion: MotionTokens;
  readonly component: ComponentTokens;
}

function deepFreeze<T>(value: T): T {
  if (value !== null && typeof value === "object" && !Object.isFrozen(value)) {
    Object.freeze(value);
    for (const child of Object.values(value)) deepFreeze(child);
  }
  return value;
}

/**
 * The complete token set for one Theme, Density and motion preference. A preference change resolves a
 * new set; the Editor swaps it in and rebuilds the whole tree.
 */
export function resolveDesignTokens(options: {
  readonly theme: ThemeDefinition;
  readonly density: Density;
  readonly reduceMotion: boolean;
}): DesignTokens {
  const { color } = deriveColorTokens(options.theme.seeds, options.theme.overrides);
  const size = sizeTokens(options.density);
  return deepFreeze({
    theme: options.theme,
    density: options.density,
    reduceMotion: options.reduceMotion,
    color,
    size,
    space,
    type,
    radius,
    stroke,
    blur,
    elevation: elevationTokens(options.theme.seeds.mode),
    motion: motionTokens(options.reduceMotion),
    component: componentTokens(color, size, options.theme.seeds.mode),
  });
}

/** Opaque color of the hover or press veil laid over `fill` (a transparent fill shows the veil itself). */
export function stateColor(fill: UiColor, state: "hover" | "press", t: DesignTokens): UiColor {
  return composite(t.color.state[state], fill);
}

/** Shadow style for a floating surface: every layer of the elevation, in the theme's shadow color. */
export function elevationStyle(t: DesignTokens, level: "low" | "mid" | "high"): UiStyle {
  const [r, g, b] = t.color.shadow.color;
  return {
    shadows: t.elevation[level].map(({ x, y, blur, spread, alpha }) => ({
      x,
      y,
      blur,
      spread,
      color: [r, g, b, alpha],
    })),
  };
}
