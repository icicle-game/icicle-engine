import type { TextLayout } from "@icicle-engine/text";
import type { UiInstanceList } from "../paint.ts";
import type { UiColor } from "../ui-tree.ts";
import type { GlyphAtlas } from "./glyph-atlas.ts";

/**
 * Writes the glyph instances of `layout` placed at logical `x`, `y`. Baselines round to device
 * pixels; each quad starts on a whole pixel and the pen's fraction picks one of four subpixel bins.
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
): void {
  for (const g of layout.glyphs) {
    const at = (x + g.x) * s;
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
