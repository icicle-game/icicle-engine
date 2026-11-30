import type { UiColor } from "../ui-tree.ts";
import { composite, contrastRatio, oklch, toOklch, withAlpha } from "./color.ts";
import type { ThemeSeeds } from "./theme.ts";

type Group<K extends string> = { readonly [P in K]: UiColor };

/** Semantic color tokens; widgets read `t.color.surface.panel` and never a color literal. */
export interface ColorTokens {
  readonly surface: Group<"app" | "input" | "panel" | "raised" | "overlay" | "control">;
  readonly text: Group<"primary" | "secondary" | "tertiary" | "disabled" | "onAccent">;
  readonly state: Group<"hover" | "press">;
  readonly border: Group<"subtle" | "default" | "strong">;
  readonly accent: Group<"base" | "text" | "solid" | "muted">;
  readonly focus: Group<"ring">;
  readonly selection: Group<"focused" | "unfocused">;
  readonly play: Group<"running" | "paused">;
  readonly status: Group<
    | "success"
    | "warning"
    | "danger"
    | "info"
    | "successMuted"
    | "warningMuted"
    | "dangerMuted"
    | "infoMuted"
  >;
  readonly viewport: Group<"selection" | "active" | "hover" | "chrome">;
  readonly gizmo: Group<"x" | "y" | "z" | "hover">;
  readonly axis: Group<"x" | "y" | "z">;
  readonly assetType: Group<
    "scene" | "mesh" | "material" | "texture" | "animation" | "audio" | "vfx" | "script" | "other"
  >;
  readonly shadow: Group<"color">;
  readonly scrim: UiColor;
}

/** Dot-path name of a color token (`"surface.panel"`), as theme files, the CLI and the protocol spell it. */
export type ColorTokenName = {
  [G in keyof ColorTokens]: ColorTokens[G] extends UiColor
    ? G
    : `${G}.${keyof ColorTokens[G] & string}`;
}[keyof ColorTokens];

/** One contrast floor measured on derived (and overridden) tokens. */
export interface ContrastCheck {
  readonly fg: ColorTokenName;
  readonly bg: ColorTokenName;
  readonly ratio: number;
  readonly floor: number;
  readonly pass: boolean;
}

/** The token named by a dot path. */
export function colorToken(color: ColorTokens, name: ColorTokenName): UiColor {
  const [group, key] = name.split(".") as [keyof ColorTokens, string?];
  const value = color[group];
  return key === undefined
    ? (value as UiColor)
    : ((value as Record<string, UiColor>)[key] as UiColor);
}

type Floor = readonly [bg: UiColor, floor: number];

const passes = (fg: UiColor, floors: readonly Floor[]) =>
  floors.every(([bg, floor]) => contrastRatio(fg, bg) >= floor);

const round2 = (v: number) => Math.round(v * 100) / 100;

/**
 * Raises alpha in 0.01 steps until every floor holds; at full alpha moves the ink lightness away from
 * the surfaces (`dir` +1 in dark mode, -1 in light mode) in 0.005 steps.
 */
function liftText(
  ink: readonly [number, number, number],
  alpha: number,
  dir: number,
  floors: readonly Floor[],
): UiColor {
  let [l] = ink;
  const [, c, h] = ink;
  let a = round2(alpha);
  let color = oklch(l, c, h, a);
  while (!passes(color, floors) && a < 1) {
    a = round2(a + 0.01);
    color = oklch(l, c, h, a);
  }
  while (!passes(color, floors) && l > 0 && l < 1) {
    l = Math.min(1, Math.max(0, l + dir * 0.005));
    color = oklch(l, c, h, a);
  }
  return color;
}

/** Moves lightness in 0.005 steps (`dir` toward the ink) until every floor holds. */
function moveLightness(
  l: number,
  c: number,
  h: number,
  dir: number,
  floors: readonly Floor[],
): UiColor {
  let lightness = l;
  let color = oklch(lightness, c, h);
  while (!passes(color, floors) && lightness > 0 && lightness < 1) {
    lightness = Math.min(1, Math.max(0, lightness + dir * 0.005));
    color = oklch(lightness, c, h);
  }
  return color;
}

/** Lowers alpha in 0.01 steps until `fg` over `fill` composited on `bg` meets `floor`. */
function lowerFillAlpha(fill: UiColor, bg: UiColor, fg: UiColor, floor: number): UiColor {
  let a = fill[3];
  let color = fill;
  while (contrastRatio(fg, composite(color, bg)) < floor && a > 0) {
    a = Math.max(0, round2(a - 0.01));
    color = withAlpha(fill, a);
  }
  return color;
}

/** Derives every color token from the seeds, applies explicit overrides, and measures the contrast floors. */
export function deriveColorTokens(
  seeds: ThemeSeeds,
  overrides: Partial<Record<ColorTokenName, UiColor>>,
): { color: ColorTokens; contrast: readonly ContrastCheck[] } {
  const dark = seeds.mode === "dark";
  const c = Math.min(1, Math.max(0, seeds.contrast));
  const { hue, chroma } = seeds.base;
  const N = (l: number, a = 1) => oklch(l, chroma, hue, a);
  const pick = (d: number, l: number) => (dark ? d : l);
  const dir = dark ? 1 : -1;

  const step = 0.028 + 0.024 * c;
  const L0 = 0.185 - 0.04 * c;
  const P = 0.995 - 0.01 * c;
  const surface = {
    app: N(dark ? L0 : P - 1.75 * step),
    input: N(dark ? L0 + 0.75 * step : P - 0.5 * step),
    panel: N(dark ? L0 + 1.5 * step : P),
    raised: N(dark ? L0 + 2.5 * step : P - 0.75 * step),
    overlay: N(dark ? L0 + 2.5 * step : Math.min(1, P + 0.01)),
    control: N(dark ? L0 + 3.5 * step : P - 1.5 * step),
  };
  const allSurfaces = Object.values(surface);

  const ink = [pick(0.985, 0.2), chroma, hue] as const;
  const textPrimary = liftText(ink, pick(0.88, 0.9) + 0.1 * c, dir, [
    [surface.panel, 7],
    ...allSurfaces.map((s): Floor => [s, 4.5]),
  ]);
  const text = {
    primary: textPrimary,
    secondary: liftText(ink, pick(0.58, 0.62) + 0.12 * c, dir, [
      [surface.panel, 4.5],
      [surface.control, 3],
    ]),
    tertiary: liftText(ink, pick(0.4, 0.46) + 0.12 * c, dir, [[surface.panel, 3]]),
    disabled: oklch(ink[0], chroma, hue, round2(pick(0.26, 0.28) + 0.08 * c)),
    onAccent: [1, 1, 1, 1] as UiColor,
  };

  const veil = (a: number): UiColor => (dark ? [1, 1, 1, a] : [0, 0, 0, a]);
  const state = {
    hover: veil(pick(0.05, 0.04) + 0.02 * c),
    press: veil(pick(0.09, 0.08) + 0.04 * c),
  };
  const border = {
    subtle: veil(pick(0.05, 0.06) + 0.04 * c),
    default: veil(pick(0.09, 0.1) + 0.06 * c),
    strong: veil(pick(0.16, 0.2) + 0.1 * c),
  };

  const [aL, aC, aH] = toOklch(seeds.accent);
  const accentBase = moveLightness(aL, aC, aH, dir, [
    [surface.app, 3],
    [surface.panel, 3],
    [surface.control, 3],
  ]);
  const accent = {
    base: accentBase,
    text: moveLightness(aL, aC, aH, dir, [
      [surface.panel, 4.5],
      [surface.raised, 4.5],
    ]),
    solid: solidUnderWhite(Math.min(aL, pick(0.58, 0.55)), aC, aH),
    muted: withAlpha(accentBase, pick(0.16, 0.12)),
  };

  const selection = {
    focused: lowerFillAlpha(
      withAlpha(accentBase, pick(0.28, 0.18)),
      surface.panel,
      textPrimary,
      4.5,
    ),
    unfocused: lowerFillAlpha(veil(pick(0.1, 0.07)), surface.panel, textPrimary, 4.5),
  };

  const statusColor = (h: number, ch: number) =>
    moveLightness(pick(0.76, 0.52), ch, h, dir, [
      [surface.panel, 4.5],
      [surface.raised, 4.5],
    ]);
  const success = statusColor(150, 0.14);
  const warning = statusColor(75, 0.15);
  const danger = statusColor(25, 0.17);
  const info = statusColor(245, 0.11);
  const muted = pick(0.14, 0.12);

  const [hL, hC, hH] = toOklch(seeds.highlight);
  const highlight = oklch(hL, hC, hH);
  const active = oklch(Math.min(hL + 0.12, 0.92), 0.85 * hC, hH + 15);

  const axisColor = (h: number, ch: number) =>
    moveLightness(pick(0.7, 0.55), ch, h, dir, [
      [surface.panel, 3],
      [surface.control, 3],
    ]);
  // Lightness is staggered so the hues a protan or deutan eye confuses stay apart.
  const asset = (h: number, d: number, l: number) => oklch(pick(d, l), 0.1, h);

  const derived: ColorTokens = {
    surface,
    text,
    state,
    border,
    accent,
    focus: { ring: accentBase },
    selection,
    play: { running: accentBase, paused: warning },
    status: {
      success,
      warning,
      danger,
      info,
      successMuted: withAlpha(success, muted),
      warningMuted: withAlpha(warning, muted),
      dangerMuted: withAlpha(danger, muted),
      infoMuted: withAlpha(info, muted),
    },
    viewport: {
      selection: highlight,
      active,
      hover: withAlpha(highlight, 0.5),
      chrome: withAlpha(surface.panel, pick(0.72, 0.8)),
    },
    gizmo: {
      x: oklch(0.66, 0.21, 27),
      y: oklch(0.78, 0.2, 140),
      z: oklch(0.64, 0.19, 255),
      hover: active,
    },
    axis: { x: axisColor(25, 0.19), y: axisColor(140, 0.18), z: axisColor(255, 0.17) },
    assetType: {
      scene: asset(285, 0.66, 0.48),
      mesh: asset(200, 0.72, 0.48),
      material: asset(150, 0.84, 0.6),
      texture: asset(330, 0.6, 0.42),
      animation: asset(75, 0.78, 0.42),
      audio: asset(30, 0.72, 0.48),
      vfx: asset(110, 0.6, 0.54),
      script: asset(245, 0.84, 0.6),
      other: text.tertiary,
    },
    shadow: { color: dark ? [0, 0, 0, 1] : oklch(0.25, 2 * chroma, hue) },
    scrim: dark ? [0, 0, 0, 0.5] : N(0.2, 0.28),
  };

  const color = applyOverrides(derived, overrides);
  return { color, contrast: measureFloors(color) };
}

/** Lowers lightness in 0.005 steps until white text on the fill reaches 4.5:1. */
function solidUnderWhite(l: number, c: number, h: number): UiColor {
  const white: UiColor = [1, 1, 1, 1];
  let lightness = l;
  let color = oklch(lightness, c, h);
  while (contrastRatio(white, color) < 4.5 && lightness > 0) {
    lightness = Math.max(0, lightness - 0.005);
    color = oklch(lightness, c, h);
  }
  return color;
}

function applyOverrides(
  derived: ColorTokens,
  overrides: Partial<Record<ColorTokenName, UiColor>>,
): ColorTokens {
  const out = Object.fromEntries(
    Object.entries(derived).map(([group, value]) => [
      group,
      Array.isArray(value) ? value : { ...value },
    ]),
  ) as Record<string, UiColor | Record<string, UiColor>>;
  for (const [name, value] of Object.entries(overrides) as [ColorTokenName, UiColor][]) {
    const [group, key] = name.split(".") as [string, string?];
    if (key === undefined) out[group] = value;
    else (out[group] as Record<string, UiColor>)[key] = value;
  }
  return out as unknown as ColorTokens;
}

const FLOORS: readonly (readonly [ColorTokenName, ColorTokenName, number])[] = [
  ["text.primary", "surface.panel", 7],
  ...(["app", "input", "raised", "overlay", "control"] as const).map(
    (s) => ["text.primary", `surface.${s}`, 4.5] as const,
  ),
  ["text.secondary", "surface.panel", 4.5],
  ["text.secondary", "surface.control", 3],
  ["text.tertiary", "surface.panel", 3],
  ["text.onAccent", "accent.solid", 4.5],
  ...(["app", "panel", "control"] as const).flatMap((s) => [
    ["accent.base", `surface.${s}`, 3] as const,
    ["focus.ring", `surface.${s}`, 3] as const,
  ]),
  ["accent.text", "surface.panel", 4.5],
  ["accent.text", "surface.raised", 4.5],
  ["text.primary", "selection.focused", 4.5],
  ["text.primary", "selection.unfocused", 4.5],
  ...(["success", "warning", "danger", "info"] as const).flatMap((s) => [
    [`status.${s}`, "surface.panel", 4.5] as const,
    [`status.${s}`, "surface.raised", 4.5] as const,
  ]),
  ...(["x", "y", "z"] as const).flatMap((a) => [
    [`axis.${a}`, "surface.panel", 3] as const,
    [`axis.${a}`, "surface.control", 3] as const,
  ]),
];

/** Translucent backgrounds (selection fills) are measured composited over `surface.panel`. */
function measureFloors(color: ColorTokens): readonly ContrastCheck[] {
  return FLOORS.map(([fg, bg, floor]) => {
    const back = colorToken(color, bg);
    const ratio = contrastRatio(
      colorToken(color, fg),
      back[3] < 1 ? composite(back, color.surface.panel) : back,
    );
    return { fg, bg, ratio, floor, pass: ratio >= floor };
  });
}
