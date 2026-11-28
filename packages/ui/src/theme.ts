import type { UiColor } from "./ui-tree.ts";

/**
 * Semantic design tokens for the Floating Frosted-Glass Studio GPU UI, combining visionOS /
 * Spline 3D spatial glass depth, Blender 4 tactile density, Unreal 5 minimalist charcoal, and
 * Godot 4 semantic entity color coding.
 */
export interface UiTheme {
  readonly name: string;
  readonly bgCanvas: UiColor;
  readonly bgPanel: UiColor;
  readonly bgHeader: UiColor;
  readonly bgSurface: UiColor;
  readonly bgSurfaceAlt: UiColor;
  readonly bgElevated: UiColor;
  /** Translucent frosted-glass surface tint (composited over live GPU backdrop blur). */
  readonly glassBg: UiColor;
  /** Specular hairline rim color for floating glass cards & pills. */
  readonly glassBorder: UiColor;
  /** Subtle frosted inner card well inside a glass island. */
  readonly glassCard: UiColor;
  readonly bgInput: UiColor;
  readonly bgHover: UiColor;
  readonly bgActive: UiColor;
  readonly bgSelected: UiColor;
  readonly accent: UiColor;
  readonly accentHover: UiColor;
  readonly accentMuted: UiColor;
  readonly border: UiColor;
  readonly borderSubtle: UiColor;
  readonly borderFocus: UiColor;
  readonly splitter: UiColor;
  readonly splitterHover: UiColor;
  readonly shadowColor: UiColor;
  readonly textPrimary: UiColor;
  readonly textSecondary: UiColor;
  readonly textMuted: UiColor;
  readonly danger: UiColor;
  readonly warning: UiColor;
  readonly success: UiColor;
  readonly axisX: UiColor;
  readonly axisY: UiColor;
  readonly axisZ: UiColor;
  readonly entityCam: UiColor;
  readonly entityMesh: UiColor;
  readonly entityNode: UiColor;
  readonly fontSizeXs: number;
  readonly fontSizeSm: number;
  readonly fontSizeMd: number;
  readonly fontSizeLg: number;
  readonly radiusSm: number;
  readonly radiusMd: number;
  readonly radiusLg: number;
  readonly rowHeight: number;
  readonly headerHeight: number;
  readonly splitterSize: number;
}

/** Obsidian Glass — deep translucent charcoal glass over full-bleed 3D viewport. */
export const darkEditorTheme: UiTheme = {
  name: "icicle-dark",
  bgCanvas: [0.055, 0.062, 0.076, 1],
  bgPanel: [0.086, 0.096, 0.118, 0.96],
  bgHeader: [0.105, 0.118, 0.145, 0.92],
  bgSurface: [0.145, 0.162, 0.198, 0.88],
  bgSurfaceAlt: [1.0, 1.0, 1.0, 0.025],
  bgElevated: [0.09, 0.102, 0.128, 0.82],
  glassBg: [0.078, 0.088, 0.112, 0.72],
  glassBorder: [1.0, 1.0, 1.0, 0.11],
  glassCard: [0.125, 0.14, 0.175, 0.56],
  bgInput: [0.048, 0.055, 0.07, 0.78],
  bgHover: [1.0, 1.0, 1.0, 0.08],
  bgActive: [0.2, 0.48, 0.94, 0.92],
  bgSelected: [0.24, 0.54, 0.98, 0.24],
  accent: [0.25, 0.56, 1.0, 1],
  accentHover: [0.4, 0.68, 1.0, 1],
  accentMuted: [0.25, 0.56, 1.0, 0.16],
  border: [1.0, 1.0, 1.0, 0.12],
  borderSubtle: [1.0, 1.0, 1.0, 0.07],
  borderFocus: [0.38, 0.68, 1.0, 0.9],
  splitter: [0.05, 0.058, 0.072, 1],
  splitterHover: [0.25, 0.56, 1.0, 0.9],
  shadowColor: [0.0, 0.0, 0.0, 0.52],
  textPrimary: [0.94, 0.955, 0.98, 1],
  textSecondary: [0.71, 0.755, 0.83, 1],
  textMuted: [0.49, 0.54, 0.63, 1],
  danger: [0.92, 0.3, 0.34, 1],
  warning: [0.96, 0.71, 0.22, 1],
  success: [0.18, 0.78, 0.49, 1],
  axisX: [0.92, 0.36, 0.38, 1],
  axisY: [0.31, 0.8, 0.47, 1],
  axisZ: [0.33, 0.6, 0.98, 1],
  entityCam: [0.42, 0.72, 1.0, 1],
  entityMesh: [0.28, 0.85, 0.8, 1],
  entityNode: [0.66, 0.71, 0.8, 1],
  fontSizeXs: 10,
  fontSizeSm: 12,
  fontSizeMd: 13,
  fontSizeLg: 15,
  radiusSm: 5,
  radiusMd: 8,
  radiusLg: 12,
  rowHeight: 28,
  headerHeight: 30,
  splitterSize: 4,
};

/** Alabaster Frosted — bright translucent frosted-glass daylight studio theme. */
export const lightEditorTheme: UiTheme = {
  ...darkEditorTheme,
  name: "icicle-light",
  bgCanvas: [0.87, 0.89, 0.92, 1],
  bgPanel: [0.96, 0.97, 0.985, 0.96],
  bgHeader: [0.92, 0.935, 0.96, 0.92],
  bgSurface: [0.985, 0.99, 1.0, 0.92],
  bgSurfaceAlt: [0.08, 0.12, 0.2, 0.028],
  bgElevated: [0.97, 0.98, 0.995, 0.86],
  glassBg: [0.955, 0.965, 0.985, 0.78],
  glassBorder: [0.12, 0.16, 0.24, 0.14],
  glassCard: [1.0, 1.0, 1.0, 0.68],
  bgInput: [0.92, 0.938, 0.965, 0.82],
  bgHover: [0.12, 0.18, 0.3, 0.07],
  bgActive: [0.16, 0.46, 0.92, 0.95],
  bgSelected: [0.18, 0.48, 0.94, 0.16],
  accent: [0.16, 0.47, 0.94, 1],
  accentHover: [0.25, 0.56, 1.0, 1],
  accentMuted: [0.16, 0.47, 0.94, 0.12],
  border: [0.12, 0.16, 0.25, 0.14],
  borderSubtle: [0.12, 0.16, 0.25, 0.08],
  splitter: [0.82, 0.845, 0.885, 1],
  shadowColor: [0.06, 0.1, 0.18, 0.22],
  textPrimary: [0.1, 0.125, 0.175, 1],
  textSecondary: [0.3, 0.35, 0.43, 1],
  textMuted: [0.47, 0.52, 0.6, 1],
  entityCam: [0.14, 0.46, 0.88, 1],
  entityMesh: [0.07, 0.58, 0.55, 1],
  entityNode: [0.42, 0.47, 0.55, 1],
};
