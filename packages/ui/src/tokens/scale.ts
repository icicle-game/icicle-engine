import type { IconSize } from "../icons/icon-names.generated.ts";
import type { UiFontFamily, UiFontWeight } from "../ui-tree.ts";
import type { ThemeMode } from "./theme.ts";

/** Control heights and padding preference, independent of the Theme. */
export type Density = "default" | "compact";

export interface SpaceTokens {
  readonly 0: number;
  readonly 1: number;
  readonly 2: number;
  readonly 3: number;
  readonly 4: number;
  readonly 5: number;
  readonly 6: number;
  readonly 8: number;
  readonly 10: number;
  readonly 12: number;
}

/** Spacing scale in logical pixels. */
export const space: SpaceTokens = {
  0: 0,
  1: 4,
  2: 8,
  3: 12,
  4: 16,
  5: 20,
  6: 24,
  8: 32,
  10: 40,
  12: 48,
};

/** Size ladder in logical pixels; the UI scale is applied by the renderer. */
export interface SizeTokens {
  readonly row: number;
  readonly fieldRow: number;
  readonly control: number;
  readonly controlSm: number;
  readonly tab: number;
  readonly toolbar: number;
  readonly header: number;
  readonly statusBar: number;
  readonly iconXs: IconSize;
  readonly iconSm: IconSize;
  readonly icon: IconSize;
  readonly iconToolbar: IconSize;
  readonly iconXl: IconSize;
  readonly checkbox: number;
  readonly scrollbar: number;
  readonly splitterHit: number;
  readonly indent: number;
  readonly pad: { readonly panel: number; readonly controlX: number };
  readonly gap: { readonly inline: number };
  readonly island: { readonly gap: number; readonly radius: number };
}

export function sizeTokens(density: Density): SizeTokens {
  const d = density === "default";
  return {
    row: d ? 24 : 20,
    fieldRow: d ? 28 : 24,
    control: d ? 24 : 20,
    controlSm: d ? 20 : 16,
    tab: d ? 32 : 28,
    toolbar: d ? 32 : 28,
    header: d ? 48 : 40,
    statusBar: d ? 24 : 20,
    iconXs: 12,
    iconSm: 14,
    icon: 16,
    iconToolbar: d ? 20 : 16,
    iconXl: 32,
    checkbox: 14,
    scrollbar: 8,
    splitterHit: 8,
    indent: 12,
    pad: { panel: d ? 12 : 8, controlX: 8 },
    gap: { inline: d ? 8 : 4 },
    island: { gap: 4, radius: 6 },
  };
}

/** A text style ready to spread into a `UiStyle`. */
export interface TypeToken {
  readonly fontFamily: UiFontFamily;
  readonly fontSize: number;
  readonly lineHeight: number;
  readonly fontWeight: UiFontWeight;
}

export interface TypeTokens {
  readonly caption: TypeToken;
  readonly body: TypeToken;
  readonly bodyStrong: TypeToken;
  readonly heading: TypeToken;
  readonly title: TypeToken;
  readonly mono: TypeToken;
}

const typeToken = (
  fontSize: number,
  lineHeight: number,
  weight: 400 | 500 | 600,
  fontFamily: UiFontFamily = "sans",
): TypeToken => ({
  fontFamily,
  fontSize,
  lineHeight,
  fontWeight: weight === 400 ? "normal" : weight === 500 ? "semibold" : "bold",
});

export const type: TypeTokens = {
  caption: typeToken(11, 16, 400),
  body: typeToken(12, 16, 400),
  bodyStrong: typeToken(12, 16, 500),
  heading: typeToken(13, 20, 600),
  title: typeToken(15, 20, 600),
  mono: typeToken(12, 16, 400, "mono"),
};

export interface RadiusTokens {
  readonly xs: number;
  readonly sm: number;
  readonly md: number;
  readonly lg: number;
  readonly full: number;
}

export const radius: RadiusTokens = { xs: 2, sm: 4, md: 6, lg: 8, full: 9999 };

export interface StrokeTokens {
  readonly hairline: number;
  readonly focus: number;
  readonly indicator: number;
  readonly playEdge: number;
  readonly viewportSelection: number;
}

export const stroke: StrokeTokens = {
  hairline: 1,
  focus: 2,
  indicator: 2,
  playEdge: 1,
  viewportSelection: 2,
};

export interface BlurTokens {
  /** Backdrop blur radius for floating viewport toolbars and HUDs only. */
  readonly viewportChrome: number;
}

export const blur: BlurTokens = { viewportChrome: 12 };

/** One shadow layer; its color is `shadow.color`. */
export interface ShadowLayer {
  readonly x: number;
  readonly y: number;
  readonly blur: number;
  readonly spread: number;
  readonly alpha: number;
}

export interface ElevationTokens {
  readonly none: readonly ShadowLayer[];
  readonly low: readonly ShadowLayer[];
  readonly mid: readonly ShadowLayer[];
  readonly high: readonly ShadowLayer[];
}

/** Shadow stacks for floating surfaces; light mode shadows are weaker. */
export function elevationTokens(mode: ThemeMode): ElevationTokens {
  const k = mode === "dark" ? 1 : 0.6;
  const layer = (y: number, blurPx: number, alpha: number): ShadowLayer => ({
    x: 0,
    y,
    blur: blurPx,
    spread: 0,
    alpha: Math.round(alpha * k * 1000) / 1000,
  });
  return {
    none: [],
    low: [layer(1, 2, 0.24), layer(2, 6, 0.16)],
    mid: [layer(1, 2, 0.2), layer(4, 12, 0.2)],
    high: [layer(2, 4, 0.2), layer(12, 32, 0.28)],
  };
}

export type CubicBezier = readonly [number, number, number, number];

/** Exponential damping that covers 95% of the distance in `t95Ms`; `lambda = 3 / t95` per second. */
export interface DampedMotion {
  readonly t95Ms: number;
  readonly lambda: number;
}

export interface MotionTokens {
  readonly hover: DampedMotion;
  readonly press: DampedMotion;
  readonly enter: { readonly durationMs: number; readonly ease: CubicBezier };
  readonly exit: { readonly durationMs: number; readonly ease: CubicBezier };
  /** Critically damped spring when `bounce` is 0. */
  readonly layout: { readonly durationMs: number; readonly bounce: number };
  readonly ease: { readonly out: CubicBezier; readonly in: CubicBezier };
  /**
   * Milliseconds. A tooltip opened within `tooltipWarmWindow` of the last one closing uses
   * `tooltipWarm`; `submenuGrace` is how long the pointer rests before a submenu's safe triangle
   * gives way; `keyBurst` is how long typed letters join one type-ahead prefix.
   */
  readonly delay: {
    readonly tooltip: number;
    readonly tooltipWarm: number;
    readonly tooltipWarmWindow: number;
    readonly submenu: number;
    readonly submenuGrace: number;
    readonly menuDragSelect: number;
    readonly dragSwitch: number;
    readonly dragExpand: number;
    readonly altTap: number;
    readonly keyBurst: number;
    readonly statusReceipt: number;
    readonly toastInfo: number;
    readonly toastWarning: number;
    readonly caretBlink: number;
    readonly caretIdle: number;
  };
  /** Logical pixels: how far a press moves before it drags, and the edge band drags auto-scroll in. */
  readonly drag: {
    readonly threshold: number;
    readonly scrubThreshold: number;
    readonly autoScrollEdge: number;
  };
}

/** Durations, damping and delays; `reduceMotion` zeroes durations and keeps delays. */
export function motionTokens(reduceMotion: boolean): MotionTokens {
  const ms = (v: number) => (reduceMotion ? 0 : v);
  const damped = (t95: number): DampedMotion => ({
    t95Ms: ms(t95),
    lambda: reduceMotion ? Number.POSITIVE_INFINITY : 3000 / t95,
  });
  const ease = { out: [0.2, 0, 0, 1], in: [0.4, 0, 1, 1] } as const;
  return {
    hover: damped(120),
    press: damped(60),
    enter: { durationMs: ms(160), ease: ease.out },
    exit: { durationMs: ms(100), ease: ease.in },
    layout: { durationMs: ms(250), bounce: 0 },
    ease,
    delay: {
      tooltip: 500,
      tooltipWarm: 150,
      tooltipWarmWindow: 1000,
      submenu: 200,
      submenuGrace: 300,
      menuDragSelect: 300,
      dragSwitch: 500,
      dragExpand: 600,
      altTap: 500,
      keyBurst: 500,
      statusReceipt: 4000,
      toastInfo: 4000,
      toastWarning: 8000,
      caretBlink: 530,
      caretIdle: 5000,
    },
    drag: { threshold: 4, scrubThreshold: 3, autoScrollEdge: 24 },
  };
}
