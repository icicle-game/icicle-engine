import { expect, test } from "vitest";
import type { FontMetrics, ShapedGlyph, ShapeStyle } from "./engine.ts";
import { layoutText, type Shaper, type TextLayout, type TextLayoutOptions } from "./layout.ts";

const wide = (cp: number): boolean => cp >= 0x2e80;
const mark = (cp: number): boolean => cp >= 0x300 && cp <= 0x36f;

/**
 * One glyph per code point whose id is the code point: CJK and fullwidth forms advance 1 em,
 * combining marks 0, everything else half an em; upem 1000. CJK draws with instance 2.
 */
const stub: Shaper = {
  shape(text: string, _style: ShapeStyle): readonly ShapedGlyph[] {
    const glyphs: ShapedGlyph[] = [];
    for (let at = 0; at < text.length; ) {
      const cp = text.codePointAt(at) as number;
      glyphs.push({
        instance: wide(cp) ? 2 : 1,
        glyph: cp,
        cluster: at,
        xAdvance: wide(cp) ? 1000 : mark(cp) ? 0 : 500,
        xOffset: 0,
        yOffset: mark(cp) ? 100 : 0,
      });
      at += cp > 0xffff ? 2 : 1;
    }
    return glyphs;
  },
  metrics: (): FontMetrics => ({
    upem: 1000,
    ascender: 800,
    descender: 200,
    lineGap: 0,
    xHeight: 500,
    capHeight: 700,
  }),
  primary: () => 1,
};

const style = { family: "ui", size: 10, lineHeight: 16 };
const layout = (text: string, options?: TextLayoutOptions): TextLayout =>
  layoutText(stub, text, style, options);
/** The text each line draws, read back from its glyph ids. */
const drawn = (l: TextLayout): string[] =>
  Array.from({ length: l.lineCount }, (_, line) =>
    l.glyphs
      .filter((g) => g.line === line)
      .map((g) => String.fromCodePoint(g.glyph))
      .join(""),
  );
const word = (maxWidth: number, more?: TextLayoutOptions): TextLayoutOptions => ({
  maxWidth,
  wrap: "word",
  ...more,
});

test("unwrapped text is one line as wide as its advances", () => {
  const l = layout("Hello 中文");
  expect(drawn(l)).toEqual(["Hello 中文"]);
  expect(l).toMatchObject({ width: 50, height: 16, lineCount: 1, truncated: false });
  expect(l.lines).toEqual([{ baseline: 11, width: 50, start: 0, end: 8 }]);
  expect(l.glyphs.slice(0, 2)).toEqual([
    { instance: 1, glyph: 0x48, x: 0, y: 11, size: 10, line: 0, span: 0 },
    { instance: 1, glyph: 0x65, x: 5, y: 11, size: 10, line: 0, span: 0 },
  ]);
});

test("word wrap breaks after spaces and hangs them past the line end", () => {
  const l = layout("Hello world foo", word(30));
  expect(drawn(l)).toEqual(["Hello", "world", "foo"]);
  expect(l.lines.map((line) => [line.start, line.end, line.width, line.baseline])).toEqual([
    [0, 6, 25, 11],
    [6, 12, 25, 27],
    [12, 15, 15, 43],
  ]);
  expect(l).toMatchObject({ width: 25, height: 48 });
});

test("a word wider than the line breaks between graphemes", () => {
  expect(drawn(layout("a verylongword b", word(30)))).toEqual(["a", "verylo", "ngword", "b"]);
});

test("Chinese wraps between characters but never starts a line with closing punctuation", () => {
  expect(drawn(layout("中文排版，测试。", word(30)))).toEqual(["中文排", "版，测", "试。"]);
  expect(drawn(layout("中文排版，测试。", word(20)))).toEqual(["中文", "排", "版，", "测", "试。"]);
});

test("mixed text wraps between Chinese and Latin words", () => {
  expect(drawn(layout("打开Scene面板", word(40)))).toEqual(["打开", "Scene面", "板"]);
});

test("anywhere wraps at any grapheme", () => {
  expect(drawn(layout("ab cdef", { maxWidth: 20, wrap: "anywhere" }))).toEqual(["ab c", "def"]);
});

test("line breaks end lines in every wrap mode", () => {
  expect(drawn(layout("ab\ncd\r\n"))).toEqual(["ab", "cd", ""]);
  expect(layout("ab\ncd\r\n").lines.map((line) => [line.start, line.end])).toEqual([
    [0, 2],
    [3, 5],
    [7, 7],
  ]);
  expect(layout("").lines).toEqual([{ baseline: 11, width: 0, start: 0, end: 0 }]);
  expect(layoutText(stub, [], style).lines).toEqual(layout("").lines);
});

test("ellipsis cuts graphemes off the end until the line and an ellipsis fit", () => {
  const l = layout("Hello world", { maxWidth: 30 });
  expect(drawn(l)).toEqual(["Hello…"]);
  expect(l).toMatchObject({ width: 30, truncated: true });
  expect(drawn(layout("Hello world", { maxWidth: 52 }))).toEqual(["Hello wor…"]);
  expect(drawn(layout("Hello world", { maxWidth: 37 }))).toEqual(["Hello…"]);
  expect(drawn(layout("中文排版测试", { maxWidth: 32 }))).toEqual(["中文…"]);
  expect(drawn(layout("Hello", { maxWidth: 25 }))).toEqual(["Hello"]);
  expect(layout("Hello", { maxWidth: 25 }).truncated).toBe(false);
});

test("ellipsis-middle keeps the head and the tail", () => {
  const l = layout("assets/textures/wood.png", { maxWidth: 60, overflow: "ellipsis-middle" });
  expect(drawn(l)).toEqual(["asset…od.png"]);
  expect(l.width).toBe(60);
});

test("maxLines ends the last line with an ellipsis when text is left", () => {
  const l = layout("one two three four", word(40, { maxLines: 2 }));
  expect(drawn(l)).toEqual(["one two", "three…"]);
  expect(l).toMatchObject({ lineCount: 2, height: 32, truncated: true });
  expect(drawn(layout("one two three four", word(30, { maxLines: 2 })))).toEqual(["one", "two…"]);
  expect(drawn(layout("one two three", word(40, { maxLines: 2 })))).toEqual(["one two", "three"]);
  expect(layout("one two three", word(40, { maxLines: 2 })).truncated).toBe(false);
});

test("clip drops lines and overflowing glyphs without an ellipsis", () => {
  const lines = layout("one two three four", word(40, { maxLines: 2, overflow: "clip" }));
  expect(drawn(lines)).toEqual(["one two", "three"]);
  expect(lines.truncated).toBe(true);
  const wide = layout("Hello world", { maxWidth: 30, overflow: "clip" });
  expect(drawn(wide)).toEqual(["Hello world"]);
  expect(wide).toMatchObject({ width: 55, truncated: true });
});

test("min-content is the widest unbreakable piece and max-content the unwrapped width", () => {
  const text = "Hello wonderful world\nok";
  expect(layout(text, { wrap: "word" })).toMatchObject({
    minContentWidth: 45,
    maxContentWidth: 105,
  });
  expect(layout(text, { wrap: "anywhere" }).minContentWidth).toBe(5);
  expect(layout(text).minContentWidth).toBe(105);
  expect(layout("中文排版，", { wrap: "word" }).minContentWidth).toBe(20);
});

test("caretRect sits before the grapheme at the index, at the start of the next line after a wrap", () => {
  const l = layout("Hello world", word(30));
  expect(l.caretRect(0)).toEqual({ x: 0, y: 0, width: 1, height: 16 });
  expect(l.caretRect(3)).toEqual({ x: 15, y: 0, width: 1, height: 16 });
  expect(l.caretRect(6)).toEqual({ x: 0, y: 16, width: 1, height: 16 });
  expect(l.caretRect(11)).toEqual({ x: 25, y: 16, width: 1, height: 16 });
  expect(l.caretRect(99)).toEqual(l.caretRect(11));
});

test("hitTest returns the nearest grapheme boundary of the line under the point", () => {
  const l = layout("Hello world", word(30));
  expect(l.hitTest(12, 4)).toBe(2);
  expect(l.hitTest(13, 4)).toBe(3);
  expect(l.hitTest(-5, -5)).toBe(0);
  expect(l.hitTest(100, 4)).toBe(5);
  expect(l.hitTest(1, 20)).toBe(6);
  expect(l.hitTest(100, 100)).toBe(11);
});

test("caret, hit test and selection snap to grapheme boundaries", () => {
  const l = layout("éx👍🏽y");
  expect(l.caretRect(1)).toEqual(l.caretRect(0));
  expect(l.hitTest(5, 0)).toBe(2);
  expect(l.caretRect(4).x).toBe(10);
  expect(l.caretRect(5).x).toBe(10);
  expect(l.hitTest(15, 0)).toBe(3);
  expect(l.hitTest(21, 0)).toBe(7);
  expect(l.glyphs[1]).toMatchObject({ glyph: 0x301, x: 5, y: 10 });
});

test("selectionRects covers the range on each line", () => {
  const l = layout("Hello world", word(30));
  expect(l.selectionRects(3, 8)).toEqual([
    { x: 15, y: 0, width: 15, height: 16 },
    { x: 0, y: 16, width: 10, height: 16 },
  ]);
  expect(l.selectionRects(8, 3)).toEqual(l.selectionRects(3, 8));
  expect(l.selectionRects(4, 4)).toEqual([]);
});

test("a caret in text cut by an ellipsis stays on the visible glyphs", () => {
  const l = layout("assets/textures/wood.png", { maxWidth: 60, overflow: "ellipsis-middle" });
  expect(l.caretRect(5).x).toBe(25);
  expect(l.caretRect(10).x).toBe(30);
  expect(l.caretRect(18).x).toBe(30);
  expect(l.caretRect(24).x).toBe(60);
  expect(l.hitTest(27, 0)).toBe(5);
  expect(l.hitTest(31, 0)).toBe(18);
});

test("spans shape with their own style and the tallest sets the line", () => {
  const l = layoutText(
    stub,
    [{ text: "ab" }, { text: "cde", style: { size: 20, lineHeight: 24 } }],
    style,
    { maxWidth: 30 },
  );
  expect(l.glyphs.map((g) => [String.fromCodePoint(g.glyph), g.x, g.size, g.span])).toEqual([
    ["a", 0, 10, 0],
    ["b", 5, 10, 0],
    ["c", 10, 20, 1],
    ["…", 20, 20, 1],
  ]);
  expect(l.lines[0]?.baseline).toBe(18);
  expect(l.height).toBe(24);
});

test("align places each line in maxWidth, or in the widest line", () => {
  expect(layout("abc", { maxWidth: 100, align: "center" }).glyphs[0]?.x).toBe(42.5);
  expect(layout("abc", { maxWidth: 100, align: "end" }).glyphs[0]?.x).toBe(85);
  expect(layout("a\nabc", { align: "end" }).glyphs[0]?.x).toBe(10);
});
