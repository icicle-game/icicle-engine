import type { TextEngine, TextLayout } from "@icicle-engine/text";
import type { UiInstanceList } from "../paint.ts";
import { layoutUiText, type UiText } from "../ui-text.ts";
import type { TextMeasurer, UiColor, UiFontFamily, UiFontWeight } from "../ui-tree.ts";
import type { GlyphAtlas } from "./glyph-atlas.ts";

const weights: Readonly<Record<UiFontWeight, number>> = { normal: 400, semibold: 500, bold: 600 };

/** A node's string text and font fields as a `UiText`: `sans` is the `ui` family. */
export function stringUiText(
  content: string,
  fontSize: number,
  family: UiFontFamily = "sans",
  weight: UiFontWeight = "normal",
  lineHeight?: number,
): UiText {
  return {
    content,
    style: {
      family: family === "mono" ? "mono" : "ui",
      size: fontSize,
      weight: weights[weight],
      lineHeight: lineHeight ?? Math.ceil(fontSize * 1.35),
    },
  };
}

/** Measures unwrapped text by its layout, which does not depend on the UI scale. */
export function textMeasurer(engine: TextEngine): TextMeasurer {
  return (text, fontSize, family, weight, lineHeight) => {
    const text1 = stringUiText(text, fontSize, family, weight, lineHeight);
    const laid = layoutUiText(engine, text1, undefined);
    return [laid.width, laid.height];
  };
}

/**
 * Writes the glyph instances of `layout` placed at logical `x`, `y`, with line `l` moved right by
 * `indent(l)`. Baselines round to device pixels; each quad starts on a whole pixel and the pen's
 * fraction picks one of four subpixel bins.
 */
export function paintTextLayout(
  list: UiInstanceList,
  atlas: GlyphAtlas,
  layout: TextLayout,
  s: number,
  x: number,
  y: number,
  color: UiColor,
  clip: number,
  indent: (line: number) => number = () => 0,
): void {
  for (const g of layout.glyphs) {
    const at = (x + indent(g.line) + g.x) * s;
    let whole = Math.floor(at);
    let bin = Math.round((at - whole) * 4);
    if (bin === 4) {
      whole += 1;
      bin = 0;
    }
    const entry = atlas.glyph(g.instance, g.glyph, Math.round(g.size * s * 64), bin);
    if (!entry || entry.width === 0) continue;
    list.glyph(
      [whole + entry.left, Math.round((y + g.y) * s) - entry.top, entry.width, entry.height],
      [entry.x, entry.y, entry.x + entry.width, entry.y + entry.height],
      color,
      clip,
      entry.page,
    );
  }
}
