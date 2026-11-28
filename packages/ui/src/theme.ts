import type { UiColor } from "./ui-tree.ts";

/**
 * Semantic design tokens for engine-rendered GPU UIs (modeled after Unity USS / Godot Theme).
 * Keeping colors, typography, and spacing in one theme record allows switching Dark/Light/High-Contrast
 * editor themes cleanly without mutating widget code.
 */
export interface UiTheme {
  readonly name: string;
  readonly bgCanvas: UiColor;
  readonly bgPanel: UiColor;
  readonly bgHeader: UiColor;
  readonly bgSurface: UiColor;
  readonly bgSurfaceAlt: UiColor;
  readonly bgInput: UiColor;
  readonly bgHover: UiColor;
  readonly bgActive: UiColor;
  readonly bgSelected: UiColor;
  readonly accent: UiColor;
  readonly accentHover: UiColor;
  readonly border: UiColor;
  readonly borderSubtle: UiColor;
  readonly borderFocus: UiColor;
  readonly splitter: UiColor;
  readonly splitterHover: UiColor;
  readonly textPrimary: UiColor;
  readonly textSecondary: UiColor;
  readonly textMuted: UiColor;
  readonly danger: UiColor;
  readonly warning: UiColor;
  readonly success: UiColor;
  readonly axisX: UiColor;
  readonly axisY: UiColor;
  readonly axisZ: UiColor;
  readonly fontSizeSm: number;
  readonly fontSizeMd: number;
  readonly fontSizeLg: number;
  readonly radiusSm: number;
  readonly radiusMd: number;
  readonly rowHeight: number;
  readonly headerHeight: number;
  readonly splitterSize: number;
}

export const darkEditorTheme: UiTheme = {
  name: "icicle-dark",
  bgCanvas: [0.06, 0.07, 0.09, 1],
  bgPanel: [0.1, 0.115, 0.145, 0.98],
  bgHeader: [0.08, 0.095, 0.12, 1],
  bgSurface: [0.14, 0.16, 0.2, 1],
  bgSurfaceAlt: [0.12, 0.135, 0.17, 1],
  bgInput: [0.07, 0.085, 0.11, 1],
  bgHover: [0.19, 0.22, 0.28, 1],
  bgActive: [0.15, 0.36, 0.68, 1],
  bgSelected: [0.17, 0.38, 0.72, 0.92],
  accent: [0.22, 0.54, 0.96, 1],
  accentHover: [0.32, 0.64, 1, 1],
  border: [0.22, 0.26, 0.34, 1],
  borderSubtle: [0.16, 0.19, 0.25, 1],
  borderFocus: [0.35, 0.68, 1, 1],
  splitter: [0.05, 0.06, 0.08, 1],
  splitterHover: [0.28, 0.58, 0.96, 1],
  textPrimary: [0.94, 0.96, 0.99, 1],
  textSecondary: [0.74, 0.79, 0.87, 1],
  textMuted: [0.5, 0.56, 0.66, 1],
  danger: [0.76, 0.18, 0.22, 0.98],
  warning: [0.86, 0.62, 0.16, 0.98],
  success: [0.16, 0.68, 0.44, 0.98],
  axisX: [0.85, 0.28, 0.28, 1],
  axisY: [0.32, 0.76, 0.36, 1],
  axisZ: [0.28, 0.56, 0.94, 1],
  fontSizeSm: 11,
  fontSizeMd: 13,
  fontSizeLg: 15,
  radiusSm: 3,
  radiusMd: 6,
  rowHeight: 24,
  headerHeight: 28,
  splitterSize: 5,
};

export const lightEditorTheme: UiTheme = {
  ...darkEditorTheme,
  name: "icicle-light",
  bgCanvas: [0.9, 0.91, 0.93, 1],
  bgPanel: [0.95, 0.96, 0.97, 0.98],
  bgHeader: [0.89, 0.91, 0.94, 1],
  bgSurface: [0.98, 0.99, 1, 1],
  bgSurfaceAlt: [0.93, 0.94, 0.96, 1],
  bgInput: [1, 1, 1, 1],
  bgHover: [0.85, 0.89, 0.95, 1],
  bgActive: [0.2, 0.5, 0.9, 1],
  bgSelected: [0.78, 0.87, 0.98, 1],
  border: [0.74, 0.78, 0.84, 1],
  borderSubtle: [0.82, 0.85, 0.9, 1],
  splitter: [0.8, 0.83, 0.88, 1],
  textPrimary: [0.1, 0.12, 0.16, 1],
  textSecondary: [0.28, 0.33, 0.4, 1],
  textMuted: [0.48, 0.53, 0.6, 1],
};
