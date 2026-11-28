import type { UiColor } from "./ui-tree.ts";

/**
 * Semantic design tokens for engine-rendered GPU UIs, synthesizing Unreal Engine 5's minimalist
 * charcoal hierarchy, Blender 4's neutral density, Godot 4's semantic entity coding, and modern
 * GPU-native precision tooling.
 */
export interface UiTheme {
  readonly name: string;
  /** Level 0: deep window gutter / splitter backing. */
  readonly bgCanvas: UiColor;
  /** Level 1: primary dock panel body. */
  readonly bgPanel: UiColor;
  /** Level 2: panel headers, tab bars, top bar. */
  readonly bgHeader: UiColor;
  /** Level 3: buttons, cards, segmented controls. */
  readonly bgSurface: UiColor;
  /** Subtle alternating row tint. */
  readonly bgSurfaceAlt: UiColor;
  /** Elevated floating overlays (viewport toolbars, dropdown menus, toasts). */
  readonly bgElevated: UiColor;
  /** Recessed input wells & numeric scrubbers. */
  readonly bgInput: UiColor;
  readonly bgHover: UiColor;
  readonly bgActive: UiColor;
  /** Soft translucent selection tint (paired with crisp `accent` indicator bar). */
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
  readonly rowHeight: number;
  readonly headerHeight: number;
  readonly splitterSize: number;
}

/** Obsidian Slate — calibrated 5-level neutral dark charcoal studio theme. */
export const darkEditorTheme: UiTheme = {
  name: "icicle-dark",
  bgCanvas: [0.055, 0.062, 0.076, 1],
  bgPanel: [0.086, 0.096, 0.116, 0.99],
  bgHeader: [0.106, 0.118, 0.143, 1],
  bgSurface: [0.138, 0.154, 0.186, 1],
  bgSurfaceAlt: [0.102, 0.114, 0.138, 0.55],
  bgElevated: [0.115, 0.129, 0.157, 0.94],
  bgInput: [0.062, 0.07, 0.086, 1],
  bgHover: [0.175, 0.196, 0.238, 1],
  bgActive: [0.17, 0.38, 0.74, 1],
  bgSelected: [0.22, 0.48, 0.92, 0.24],
  accent: [0.24, 0.54, 0.98, 1],
  accentHover: [0.37, 0.65, 1.0, 1],
  accentMuted: [0.24, 0.54, 0.98, 0.14],
  border: [0.22, 0.25, 0.31, 0.85],
  borderSubtle: [0.16, 0.185, 0.23, 0.72],
  borderFocus: [0.35, 0.65, 1.0, 1],
  splitter: [0.048, 0.055, 0.068, 1],
  splitterHover: [0.24, 0.54, 0.98, 0.9],
  shadowColor: [0.0, 0.0, 0.0, 0.48],
  textPrimary: [0.925, 0.941, 0.968, 1],
  textSecondary: [0.68, 0.725, 0.8, 1],
  textMuted: [0.46, 0.51, 0.6, 1],
  danger: [0.85, 0.26, 0.3, 1],
  warning: [0.92, 0.68, 0.2, 1],
  success: [0.18, 0.74, 0.46, 1],
  axisX: [0.88, 0.33, 0.33, 1],
  axisY: [0.31, 0.77, 0.43, 1],
  axisZ: [0.31, 0.57, 0.95, 1],
  entityCam: [0.38, 0.68, 1.0, 1],
  entityMesh: [0.28, 0.82, 0.78, 1],
  entityNode: [0.64, 0.69, 0.78, 1],
  fontSizeXs: 10,
  fontSizeSm: 12,
  fontSizeMd: 13,
  fontSizeLg: 15,
  radiusSm: 4,
  radiusMd: 7,
  rowHeight: 26,
  headerHeight: 30,
  splitterSize: 4,
};

/** Alabaster Studio — crisp daytime neutral light theme with WCAG AA+ contrast. */
export const lightEditorTheme: UiTheme = {
  ...darkEditorTheme,
  name: "icicle-light",
  bgCanvas: [0.86, 0.88, 0.91, 1],
  bgPanel: [0.95, 0.96, 0.975, 0.99],
  bgHeader: [0.905, 0.92, 0.945, 1],
  bgSurface: [0.985, 0.99, 1.0, 1],
  bgSurfaceAlt: [0.92, 0.935, 0.955, 0.65],
  bgElevated: [0.99, 0.995, 1.0, 0.96],
  bgInput: [1.0, 1.0, 1.0, 1],
  bgHover: [0.87, 0.9, 0.95, 1],
  bgActive: [0.18, 0.48, 0.9, 1],
  bgSelected: [0.2, 0.5, 0.94, 0.16],
  accent: [0.16, 0.46, 0.92, 1],
  accentHover: [0.24, 0.54, 0.98, 1],
  accentMuted: [0.16, 0.46, 0.92, 0.12],
  border: [0.76, 0.795, 0.85, 0.9],
  borderSubtle: [0.83, 0.86, 0.9, 0.85],
  splitter: [0.82, 0.845, 0.885, 1],
  shadowColor: [0.08, 0.11, 0.18, 0.18],
  textPrimary: [0.1, 0.125, 0.17, 1],
  textSecondary: [0.3, 0.35, 0.43, 1],
  textMuted: [0.48, 0.53, 0.61, 1],
  entityCam: [0.14, 0.46, 0.88, 1],
  entityMesh: [0.08, 0.56, 0.54, 1],
  entityNode: [0.42, 0.47, 0.55, 1],
};
