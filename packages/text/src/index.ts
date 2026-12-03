/** The directory of the Bundled Fonts and their `fonts.json` manifest. */
export const fontsUrl: URL = new URL("../fonts/", import.meta.url);
export {
  bundledTextAssetUrls,
  type FaceReport,
  type FaceSource,
  type FontAxes,
  type FontFallback,
  type FontMetrics,
  type Hinting,
  loadTextEngine,
  type RasterizedGlyph,
  type ShapedGlyph,
  type ShapeStyle,
  type TextEngine,
  type TextEngineReport,
} from "./engine.ts";
export {
  layoutText,
  type PositionedGlyph,
  type Rect,
  type Shaper,
  type TextLayout,
  type TextLayoutOptions,
  type TextLine,
  type TextSpan,
  type TextStyle,
} from "./layout.ts";
export { sfntCovers, sfntFontCount } from "./sfnt.ts";
