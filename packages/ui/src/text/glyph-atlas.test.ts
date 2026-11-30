import { loadTextEngine } from "@icicle-engine/text";
import { expect, test, vi } from "vitest";
import { GlyphAtlas } from "./glyph-atlas.ts";

const engine = await loadTextEngine();

/** The glyphs of `text`, each a hanzi big enough at 20 px to fill a 32-texel page alone. */
const hanzi = (text: string) => engine.shape(text, { family: "ui", size: 20 });
const size = 20 * 64;

test("glyphs that differ only in subpixel bin are packed as separate entries", () => {
  const atlas = new GlyphAtlas(engine);
  const [l] = engine.shape("l", { family: "ui", size: 12 });
  const { instance, glyph } = l as { instance: number; glyph: number };
  const bin0 = atlas.glyph(instance, glyph, 12 * 64, 0);
  const bin1 = atlas.glyph(instance, glyph, 12 * 64, 1);
  expect(bin0).toBeDefined();
  expect(bin1).toBeDefined();
  expect([bin1?.x, bin1?.y]).not.toEqual([bin0?.x, bin0?.y]);
  expect(atlas.glyph(instance, glyph, 12 * 64, 1)).toEqual(bin1);
  expect(atlas.glyphs).toBe(2);
});

test("a full atlas clears its least recently used page, never one used this frame", () => {
  const atlas = new GlyphAtlas(engine, { pageSize: 32, maxPages: 8 });
  const glyphs = hanzi("中文排版测试字体图");
  const put = (i: number) => {
    const g = glyphs[i] as { instance: number; glyph: number };
    return atlas.glyph(g.instance, g.glyph, size, 0);
  };
  const first: number[] = [];
  for (let i = 0; i < 8; i++) {
    atlas.nextFrame();
    first.push(put(i)?.page as number);
  }
  expect(new Set(first).size).toBe(8);
  expect(atlas.pages).toBe(8);

  atlas.nextFrame();
  const kept = put(0);
  const ninth = put(8);
  expect(atlas.evictions).toBe(1);
  expect(atlas.generation).toBe(1);
  expect(ninth?.page).toBe(first[1]);
  expect(put(0)).toEqual(kept);
  expect(atlas.glyphs).toBe(8);
});

test("when every page holds glyphs of this frame a new glyph is skipped until the next frame", () => {
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  const atlas = new GlyphAtlas(engine, { pageSize: 32, maxPages: 8 });
  const glyphs = hanzi("中文排版测试字体图集");
  const put = (i: number) => {
    const g = glyphs[i] as { instance: number; glyph: number };
    return atlas.glyph(g.instance, g.glyph, size, 0);
  };
  for (let i = 0; i < 8; i++) put(i);
  expect(put(8)).toBeUndefined();
  expect(put(9)).toBeUndefined();
  expect(warn).toHaveBeenCalledTimes(1);
  atlas.nextFrame();
  expect(put(8)).toBeDefined();
  warn.mockRestore();
});

test("an empty glyph such as a space takes no atlas space", () => {
  const atlas = new GlyphAtlas(engine);
  const [space] = engine.shape(" ", { family: "ui", size: 12 });
  const entry = atlas.glyph(space?.instance as number, space?.glyph as number, 12 * 64, 0);
  expect(entry?.width).toBe(0);
  expect(atlas.pages).toBe(0);
});
