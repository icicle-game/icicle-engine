import { describe, expect, test } from "vitest";
import { GlyphAtlas, type GlyphRasterizer } from "./glyph-atlas.ts";

const cp = (ch: string): number => ch.codePointAt(0) ?? 0;

describe("dynamic glyph atlas", () => {
  test("rasterizes printable ASCII characters deterministically without browser Canvas", () => {
    const atlas = new GlyphAtlas({ width: 256, height: 256 });
    const glyphA = atlas.getGlyph(cp("A"), 16);
    const glyphB = atlas.getGlyph(cp("B"), 16);
    const glyphSpace = atlas.getGlyph(cp(" "), 16);

    expect(glyphA.width).toBeGreaterThan(0);
    expect(glyphA.height).toBeGreaterThan(0);
    expect(glyphA.advance).toBeGreaterThan(0);
    expect(glyphSpace.advance).toBeGreaterThan(0);
    expect(glyphA.u1).toBeGreaterThan(glyphA.u0);
    expect(glyphB.u0).not.toBe(glyphA.u0);

    // Atlas pixels contain non-zero coverage for 'A' and 'B'.
    let nonZero = 0;
    for (let i = 0; i < atlas.pixels.length; i++) {
      if ((atlas.pixels[i] as number) > 0) nonZero++;
    }
    expect(nonZero).toBeGreaterThan(10);

    // Repeating lookup returns the exact cached entry.
    expect(atlas.getGlyph(cp("A"), 16)).toBe(glyphA);
  });

  test("supports CJK fallback rasterization and custom rasterizer injection", () => {
    const fallbackAtlas = new GlyphAtlas({ width: 256, height: 256 });
    const g1 = fallbackAtlas.getGlyph(cp("你"), 16);
    const g2 = fallbackAtlas.getGlyph(cp("好"), 16);
    expect(g1.width).toBeGreaterThan(0);
    expect(g1.height).toBeGreaterThan(0);
    expect(g2.u0).not.toBe(g1.u0);

    const customRasterizer: GlyphRasterizer = (_codePoint, fontSize) => {
      const w = Math.max(4, Math.round(fontSize * 0.8));
      const h = Math.max(4, Math.round(fontSize));
      const alpha = new Uint8Array(w * h).fill(255);
      return { width: w, height: h, advance: w + 2, bearingX: 0, bearingY: h, alpha };
    };
    const customAtlas = new GlyphAtlas({ width: 128, height: 128, rasterizer: customRasterizer });
    const gCustom = customAtlas.getGlyph(cp("中"), 20);
    expect(gCustom.width).toBe(16);
    expect(gCustom.height).toBe(20);
    expect(gCustom.advance).toBe(18);
  });

  test("measures multi-line text using actual glyph advances", () => {
    const atlas = new GlyphAtlas({ width: 256, height: 256 });
    const [w1, h1] = atlas.measureText("Hello", 16);
    const [w2, h2] = atlas.measureText("Hello\nWorld!", 16);
    expect(w2).toBeGreaterThan(w1);
    expect(h2).toBeGreaterThan(h1);
  });
});
