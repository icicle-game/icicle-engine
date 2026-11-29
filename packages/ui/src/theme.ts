import type { UiColor } from "./ui-tree.ts";

/**
 * High-density precision studio design tokens calibrated to Unreal Engine 5.4 / Blender 4.2 /
 * Linear aesthetics: deep obsidian-graphite elevation layers, translucent 1px specular hairlines,
 * compact micro-typography, and refined studio cobalt accents.
 */
export interface UiTheme {
  readonly name: string;
  readonly bgCanvas: UiColor;
  readonly bgPanel: UiColor;
  readonly bgHeader: UiColor;
  readonly bgSurface: UiColor;
  readonly bgSurfaceAlt: UiColor;
  readonly bgSubtle: UiColor;
  readonly bgElevated: UiColor;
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

/** Precision Obsidian-Slate Studio Dark — deep cool graphite with translucent hairlines & cobalt highlights. */
export const darkEditorTheme: UiTheme = {
  name: "icicle-dark",
  bgCanvas: [0.063, 0.067, 0.075, 1], // #101113 deep obsidian gutters & status bar
  bgPanel: [0.118, 0.124, 0.139, 1], // #1E2023 refined matte graphite panel body
  bgHeader: [0.086, 0.09, 0.102, 1], // #16171A recessed studio header & tab bars
  bgSurface: [0.151, 0.159, 0.18, 1], // #26282E tactile foldout headers & buttons
  bgSurfaceAlt: [0.129, 0.136, 0.153, 1], // #212327 whisper-subtle zebra row
  bgSubtle: [0.102, 0.108, 0.122, 1], // #1A1B1F grouped sub-areas & sidebars
  bgElevated: [0.133, 0.141, 0.161, 1], // #222429 floating popovers, menus & modals
  bgInput: [0.078, 0.084, 0.096, 1], // #141518 crisp sunken numeric & search wells
  bgHover: [0.188, 0.198, 0.224, 1], // #303239 clean tactile hover
  bgActive: [0.18, 0.42, 0.78, 1], // pressed cobalt
  bgSelected: [0.155, 0.345, 0.625, 0.92], // refined studio cobalt selection
  accent: [0.24, 0.53, 0.96, 1], // #3D87F5 crisp studio cobalt blue
  accentHover: [0.42, 0.68, 1.0, 1], // luminous hover blue
  accentMuted: [0.24, 0.53, 0.96, 0.18],
  border: [1, 1, 1, 0.085], // delicate translucent edge hairline
  borderSubtle: [1, 1, 1, 0.045], // ultra-fine structural divider
  borderFocus: [0.34, 0.62, 1.0, 0.85],
  splitter: [0.055, 0.059, 0.067, 1], // tight dark architectural seam
  splitterHover: [0.24, 0.53, 0.96, 0.9],
  shadowColor: [0.0, 0.0, 0.0, 0.62],
  textPrimary: [0.885, 0.895, 0.915, 1], // #E2E4E9 crisp glare-free alabaster
  textSecondary: [0.64, 0.66, 0.7, 1], // #A3A8B3
  textMuted: [0.44, 0.46, 0.51, 1], // #707582
  danger: [0.9, 0.32, 0.34, 1],
  warning: [0.94, 0.72, 0.24, 1],
  success: [0.28, 0.78, 0.5, 1],
  axisX: [0.92, 0.34, 0.36, 1],
  axisY: [0.34, 0.8, 0.44, 1],
  axisZ: [0.3, 0.58, 0.96, 1],
  entityCam: [0.48, 0.74, 0.98, 1],
  entityMesh: [0.42, 0.8, 0.84, 1],
  entityNode: [0.68, 0.71, 0.76, 1],
  fontSizeXs: 10,
  fontSizeSm: 11,
  fontSizeMd: 12,
  fontSizeLg: 14,
  radiusSm: 3,
  radiusMd: 4,
  radiusLg: 6,
  rowHeight: 19,
  headerHeight: 23,
  splitterSize: 2,
};

/** Porcelain-Slate Studio Light — clean architectural daylight surfaces with crisp dark hairlines. */
export const lightEditorTheme: UiTheme = {
  ...darkEditorTheme,
  name: "icicle-light",
  bgCanvas: [0.82, 0.835, 0.86, 1],
  bgPanel: [0.945, 0.952, 0.965, 1],
  bgHeader: [0.875, 0.886, 0.905, 1],
  bgSurface: [0.985, 0.988, 0.995, 1],
  bgSurfaceAlt: [0.922, 0.931, 0.947, 1],
  bgSubtle: [0.912, 0.922, 0.938, 1],
  bgElevated: [0.985, 0.988, 0.995, 1],
  bgInput: [1, 1, 1, 1],
  bgHover: [0.86, 0.875, 0.9, 1],
  bgActive: [0.18, 0.43, 0.82, 1],
  bgSelected: [0.2, 0.46, 0.85, 0.94],
  accent: [0.18, 0.45, 0.86, 1],
  accentHover: [0.13, 0.37, 0.76, 1],
  accentMuted: [0.18, 0.45, 0.86, 0.14],
  border: [0.06, 0.08, 0.12, 0.13],
  borderSubtle: [0.06, 0.08, 0.12, 0.065],
  borderFocus: [0.18, 0.45, 0.86, 0.85],
  splitter: [0.78, 0.798, 0.825, 1],
  shadowColor: [0.04, 0.06, 0.1, 0.22],
  textPrimary: [0.1, 0.11, 0.14, 1],
  textSecondary: [0.3, 0.32, 0.37, 1],
  textMuted: [0.48, 0.5, 0.56, 1],
  entityCam: [0.16, 0.44, 0.82, 1],
  entityMesh: [0.1, 0.52, 0.6, 1],
  entityNode: [0.34, 0.37, 0.43, 1],
};
