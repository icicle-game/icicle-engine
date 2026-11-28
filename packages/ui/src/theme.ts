import type { UiColor } from "./ui-tree.ts";

/**
 * Semantic design tokens calibrated to Unity 6 Pro Dark and Unity Personal Light palettes:
 * disciplined neutral charcoal/silver surfaces, crisp 1px structural dividers, solid high-contrast
 * typography, and signature Unity Blue selection highlights.
 */
export interface UiTheme {
  readonly name: string;
  readonly bgCanvas: UiColor;
  readonly bgPanel: UiColor;
  readonly bgHeader: UiColor;
  readonly bgSurface: UiColor;
  readonly bgSurfaceAlt: UiColor;
  readonly bgElevated: UiColor;
  /** Elevated popover/menu surface fill. */
  readonly glassBg: UiColor;
  /** Crisp outer border for popovers and floating dialogs. */
  readonly glassBorder: UiColor;
  /** Subtle grouped section well inside panels. */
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

/** Unity 6 Pro Dark — iconic neutral charcoal graphite with Unity Blue `#2C5D87` selection. */
export const darkEditorTheme: UiTheme = {
  name: "icicle-dark",
  bgCanvas: [0.098, 0.098, 0.098, 1], // #191919 outer gutters & splitters
  bgPanel: [0.22, 0.22, 0.22, 1], // #383838 main docked panel body
  bgHeader: [0.157, 0.157, 0.157, 1], // #282828 tab bars & main toolbar
  bgSurface: [0.243, 0.243, 0.243, 1], // #3E3E3E component foldout headers & buttons
  bgSurfaceAlt: [0.204, 0.204, 0.204, 1], // #343434 subtle zebra tree row
  bgElevated: [0.184, 0.184, 0.184, 1], // #2F2F2F popovers, menus & node cards
  glassBg: [0.184, 0.184, 0.184, 0.98],
  glassBorder: [0.09, 0.09, 0.09, 1],
  glassCard: [0.196, 0.196, 0.196, 1], // #323232 flat grouped sub-area
  bgInput: [0.165, 0.165, 0.165, 1], // #2A2A2A crisp sunken numeric & search field
  bgHover: [0.278, 0.278, 0.278, 1], // #474747 clean hover state
  bgActive: [0.173, 0.365, 0.529, 1], // #2C5D87 Unity pressed/active blue
  bgSelected: [0.173, 0.365, 0.529, 1], // #2C5D87 Unity solid row selection blue
  accent: [0.227, 0.475, 0.733, 1], // #3A79BB Unity 6 accent blue
  accentHover: [0.31, 0.576, 0.855, 1], // #4F93DA bright focus blue
  accentMuted: [0.227, 0.475, 0.733, 0.22],
  border: [0.125, 0.125, 0.125, 1], // #202020 crisp 1px outline
  borderSubtle: [0.157, 0.157, 0.157, 1], // #282828 flat hairline divider
  borderFocus: [0.29, 0.56, 0.85, 1],
  splitter: [0.105, 0.105, 0.105, 1], // #1B1B1B tight dark gutter
  splitterHover: [0.227, 0.475, 0.733, 1],
  shadowColor: [0.0, 0.0, 0.0, 0.55],
  textPrimary: [0.863, 0.863, 0.863, 1], // #DCDCDC glare-free studio white
  textSecondary: [0.71, 0.71, 0.71, 1], // #B5B5B5
  textMuted: [0.53, 0.53, 0.53, 1], // #878787
  danger: [0.88, 0.31, 0.31, 1],
  warning: [0.92, 0.69, 0.22, 1],
  success: [0.28, 0.74, 0.48, 1],
  axisX: [0.89, 0.34, 0.34, 1],
  axisY: [0.36, 0.78, 0.41, 1],
  axisZ: [0.29, 0.58, 0.94, 1],
  entityCam: [0.52, 0.74, 0.95, 1],
  entityMesh: [0.46, 0.78, 0.84, 1],
  entityNode: [0.72, 0.72, 0.72, 1],
  fontSizeXs: 10,
  fontSizeSm: 12,
  fontSizeMd: 13,
  fontSizeLg: 15,
  radiusSm: 3,
  radiusMd: 4,
  radiusLg: 5,
  rowHeight: 22,
  headerHeight: 26,
  splitterSize: 2,
};

/** Unity 6 Personal Light — crisp neutral daylight silver grey with Unity Blue `#3A72B0`. */
export const lightEditorTheme: UiTheme = {
  ...darkEditorTheme,
  name: "icicle-light",
  bgCanvas: [0.64, 0.64, 0.64, 1], // #A3A3A3 outer gutters
  bgPanel: [0.8, 0.8, 0.8, 1], // #CCCCCC classic Unity light panel
  bgHeader: [0.745, 0.745, 0.745, 1], // #BEBEBE tab bar & toolbar
  bgSurface: [0.845, 0.845, 0.845, 1], // #D7D7D7 foldout headers & buttons
  bgSurfaceAlt: [0.775, 0.775, 0.775, 1], // #C6C6C6 subtle zebra row
  bgElevated: [0.87, 0.87, 0.87, 1],
  glassBg: [0.87, 0.87, 0.87, 0.98],
  glassBorder: [0.52, 0.52, 0.52, 1],
  glassCard: [0.835, 0.835, 0.835, 1],
  bgInput: [0.94, 0.94, 0.94, 1], // #F0F0F0 crisp white-tinted input
  bgHover: [0.73, 0.73, 0.73, 1],
  bgActive: [0.227, 0.447, 0.69, 1],
  bgSelected: [0.227, 0.447, 0.69, 1], // #3A72B0 Unity Light selection blue
  accent: [0.227, 0.447, 0.69, 1],
  accentHover: [0.16, 0.39, 0.65, 1],
  accentMuted: [0.227, 0.447, 0.69, 0.16],
  border: [0.58, 0.58, 0.58, 1],
  borderSubtle: [0.68, 0.68, 0.68, 1],
  borderFocus: [0.227, 0.447, 0.69, 1],
  splitter: [0.56, 0.56, 0.56, 1],
  shadowColor: [0.0, 0.0, 0.0, 0.24],
  textPrimary: [0.08, 0.08, 0.08, 1], // #141414
  textSecondary: [0.24, 0.24, 0.24, 1],
  textMuted: [0.4, 0.4, 0.4, 1],
  entityCam: [0.16, 0.44, 0.78, 1],
  entityMesh: [0.12, 0.5, 0.58, 1],
  entityNode: [0.32, 0.32, 0.32, 1],
};
