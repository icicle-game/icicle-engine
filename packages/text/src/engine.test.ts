import { createHash } from "node:crypto";
import { readFileSync, statSync } from "node:fs";
import { expect, test } from "vitest";
import { type FontMetrics, loadTextEngine, type ShapeStyle } from "./index.ts";

const engine = await loadTextEngine();

test("the engine is built from FreeType 2.15.0 and HarfBuzz 15.1.0 and stays under 1.5 MB", () => {
  expect(engine.version).toBe("freetype 2.15.0; harfbuzz 15.1.0");
  expect(statSync(new URL("../wasm/icicle-text.wasm", import.meta.url)).size).toBeLessThan(
    1.5 * 1024 * 1024,
  );
});

test("the checked-in wasm is the one scripts/build-wasm.sh builds", () => {
  const wasm = readFileSync(new URL("../wasm/icicle-text.wasm", import.meta.url));
  expect(createHash("sha256").update(wasm).digest("hex")).toBe(
    "0d07166a9b0438a02866bcd03061323adc9b2db3081b11d76e4040c15bc077bb",
  );
});

test("the FreeType and HarfBuzz licenses and the FreeType credit ship with the wasm", () => {
  const read = (path: string) => readFileSync(new URL(path, import.meta.url), "utf8");
  expect(read("../LICENSES/FTL.txt")).toContain("The FreeType Project LICENSE");
  expect(read("../LICENSES/HarfBuzz-MIT.txt")).toContain("HarfBuzz is licensed");
  expect(read("../NOTICE")).toContain(
    "Portions of this software are copyright © 2026 The FreeType",
  );
});

test("each realm loads the engine once", async () => {
  expect(await loadTextEngine()).toBe(engine);
});

const ui = { family: "ui", size: 13 };
const advance = (text: string, style: ShapeStyle = ui): number =>
  engine.shape(text, style).reduce((sum, g) => sum + g.xAdvance, 0);

test("ui kerns AV tighter than A and V apart", () => {
  expect(advance("AV")).toBeLessThan(advance("A") + advance("V"));
});

test("ui digits are tabular unless the style turns tnum off", () => {
  const widths = (style: ShapeStyle) => new Set([..."0123456789"].map((d) => advance(d, style)));
  expect(widths(ui).size).toBe(1);
  expect(widths({ ...ui, features: ["-tnum"] }).size).toBeGreaterThan(1);
});

test("ui's default tnum covers digit runs only, separators between digits included", () => {
  expect(advance("back-wall")).toBe(advance("back-wall", { ...ui, features: ["-tnum"] }));
  expect(advance("back-wall")).not.toBe(advance("back-wall", { ...ui, features: ["tnum"] }));
  expect(advance("-1.25:30")).toBe(
    advance("-", { ...ui, features: ["-tnum"] }) +
      advance("1.25:30", { ...ui, features: ["tnum"] }),
  );
});

/** The instance drawing each code point of the text, in order (one glyph per code point here). */
const instances = (text: string, style: ShapeStyle = ui): number[] =>
  engine.shape(text, style).map((g) => g.instance);
const inter = instances("A")[0];
const noto = instances("中")[0];

test("ui falls back to Noto Sans SC for hanzi", () => {
  expect(noto).not.toBe(inter);
  expect(engine.shape("中", ui)[0]?.glyph).not.toBe(0);
});

test("punctuation takes the Face of the script run around it", () => {
  expect(instances("“中文”")).toEqual([noto, noto, noto, noto]);
  const hello = instances("Hello “world”");
  expect(new Set(hello)).toEqual(new Set([inter]));
});

test("in Chinese text quotes take the CJK Face even next to Latin letters", () => {
  const zh = instances("无法保存“main.scene.toml”", { ...ui, lang: "zh-CN" });
  expect([zh[4], zh.at(-1)]).toEqual([noto, noto]);
  expect(zh[5]).toBe(inter);
  const en = instances("无法保存“main.scene.toml”", { ...ui, lang: "en" });
  expect([en[4], en.at(-1)]).toEqual([noto, inter]);
});

test("a code point no Face covers draws the primary Face's .notdef and is recorded", () => {
  const hieroglyph = 0x13000;
  const [glyph] = engine.shape(String.fromCodePoint(hieroglyph), ui);
  expect(glyph).toMatchObject({ instance: inter, glyph: 0, cluster: 0 });
  expect(engine.missing.at(-1)).toBe(hieroglyph);
  engine.shape(String.fromCodePoint(hieroglyph), ui);
  expect(engine.missing.filter((cp) => cp === hieroglyph)).toHaveLength(1);
});

test("clusters index the UTF-16 text across fallback runs", () => {
  expect(engine.shape("a中b", ui).map((g) => g.cluster)).toEqual([0, 1, 2]);
});

test("the primary Faces' vertical metrics are their hhea values", () => {
  const pick = ({ upem, ascender, descender }: FontMetrics) => ({ upem, ascender, descender });
  expect(pick(engine.metrics(inter as number))).toEqual({
    upem: 2048,
    ascender: 1984,
    descender: 494,
  });
  const mono = engine.shape("a", { family: "mono", size: 12 })[0]?.instance as number;
  expect(pick(engine.metrics(mono))).toEqual({ upem: 1000, ascender: 1020, descender: 300 });
});

const body = { family: "ui", size: 13, lineHeight: 20 };

test("layout centers the primary Face's ascender and descender in the line", () => {
  const l = engine.layout("中文 AV", body);
  // (20 - (1984 + 494) / 2048 * 13) / 2 + 1984 / 2048 * 13
  expect(l.lines[0]?.baseline).toBeCloseTo(14.72900390625, 9);
  expect(new Set(l.glyphs.map((g) => g.y))).toEqual(new Set([l.lines[0]?.baseline]));
  expect(engine.primary(body)).toBe(inter);
});

test("layout measures kerned advances in logical pixels", () => {
  const px = (text: string) => engine.layout(text, body).width;
  expect(px("AV")).toBeLessThan(px("A") + px("V"));
  expect(px("A")).toBeCloseTo((advance("A") * 13) / 2048, 9);
});

test("layout is cached by content, style and options", () => {
  expect(engine.layout("Cached", body, { maxWidth: 40 })).toBe(
    engine.layout("Cached", { ...body }, { maxWidth: 40 }),
  );
  expect(engine.layout("Cached", body, { maxWidth: 40 })).not.toBe(
    engine.layout("Cached", body, { maxWidth: 41 }),
  );
});

test("the ellipsis is shaped in the style of the text it cuts", () => {
  const zh = engine.layout("中文排版测试", { ...body, lang: "zh-CN" }, { maxWidth: 40 });
  expect(zh.truncated).toBe(true);
  expect(zh.glyphs.at(-1)?.instance).toBe(noto);
  const en = engine.layout("Hamburgefonstiv", body, { maxWidth: 40 });
  expect(en.glyphs.at(-1)?.instance).toBe(inter);
});

test("caretRect and hitTest round-trip every grapheme boundary of shaped text", () => {
  const text = "Hello 中文排版，「测试」 AV To 0123 é office";
  const l = engine.layout(text, body, { maxWidth: 90, wrap: "word" });
  expect(l.lineCount).toBeGreaterThan(2);
  const boundaries = [...new Intl.Segmenter().segment(text)].map((s) => s.index);
  for (const i of [...boundaries, text.length]) {
    const r = l.caretRect(i);
    expect(l.hitTest(r.x, r.y + r.height / 2)).toBe(i);
  }
});

/** The summed coverage of 一 at 16 px. */
const ink = (weight?: number): number => {
  const [g] = engine.shape("一", { ...ui, ...(weight === undefined ? {} : { weight }) });
  const { coverage } = engine.rasterize(g?.instance as number, g?.glyph as number, 16 * 64, 0);
  return coverage.reduce((sum, c) => sum + c, 0);
};

test("Noto Sans SC draws at 400 unless asked otherwise and never thinner", () => {
  expect(ink()).toBe(ink(400));
  expect(ink(100)).toBe(ink(400));
  expect(ink(600)).toBeGreaterThan(ink(400) * 1.2);
});

const firstIcon = 0xf0000;

test("the icon family maps the icon font's code points straight to glyphs, its em box as metrics", () => {
  const icon = engine.primary({ family: "icon", size: 16 });
  expect(engine.glyphFor(icon, firstIcon)).not.toBe(0);
  expect(engine.glyphFor(icon, 0x41)).toBe(0);
  expect(engine.glyphFor(inter as number, firstIcon)).toBe(0);
  const { upem, ascender, descender } = engine.metrics(icon);
  expect({ upem, ascender, descender }).toEqual({ upem: 1920, ascender: 1920, descender: 0 });
});

test("icons rasterize unhinted", () => {
  const font = readFileSync(new URL("../fonts/icicle-icons.ttf", import.meta.url));
  engine.registerFace(font, { family: "icon-hinted", hinting: "light" });
  const raster = (family: string, cp: number) => {
    const inst = engine.primary({ family, size: 12 });
    return engine.rasterize(inst, engine.glyphFor(inst, cp), 12 * 64, 0).coverage.join();
  };
  // The auto-hinter moves the edges of most icons at 12 px; the first ten are enough to see it.
  const cps = Array.from({ length: 10 }, (_, i) => firstIcon + i);
  expect(cps.some((cp) => raster("icon", cp) !== raster("icon-hinted", cp))).toBe(true);
});
