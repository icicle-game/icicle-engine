import {
  layoutText,
  type ShapedGlyph,
  type Shaper,
  type TextEngine,
  type TextStyle,
} from "@icicle-engine/text";
import { expect, test } from "vitest";
import { computeLayout } from "./layout.ts";
import { type UiText, uiTextMeasure } from "./ui-text.ts";

/** Monospace: CJK advances 10 px at size 10, everything else 5 px. */
const stub: Shaper = {
  shape: (text) =>
    [...text].map(
      (c, i): ShapedGlyph => ({
        instance: 1,
        glyph: c.codePointAt(0) as number,
        cluster: i,
        xAdvance: (c.codePointAt(0) as number) >= 0x2e80 ? 1000 : 500,
        xOffset: 0,
        yOffset: 0,
      }),
    ),
  metrics: () => ({
    upem: 1000,
    ascender: 800,
    descender: 200,
    lineGap: 0,
    xHeight: 500,
    capHeight: 700,
  }),
  primary: () => 1,
};
const engine: Pick<TextEngine, "layout"> = {
  layout: (content, style, options) => layoutText(stub, content, style, options),
};
const style: TextStyle = { family: "ui", size: 10, lineHeight: 16 };
const paragraph: UiText = { content: "Hello wonderful world", style, wrap: "word" };

test("at-most wraps to the available width and reports the widest line", () => {
  expect(uiTextMeasure(engine, paragraph)(60, "at-most")).toEqual([45, 48]);
  expect(uiTextMeasure(engine, paragraph)(undefined, "at-most")).toEqual([105, 16]);
});

test("exact takes the available width", () => {
  expect(uiTextMeasure(engine, paragraph)(60, "exact")).toEqual([60, 48]);
});

test("min-content and max-content are the text's intrinsic widths", () => {
  expect(uiTextMeasure(engine, paragraph)(200, "min-content")).toEqual([45, 48]);
  expect(uiTextMeasure(engine, paragraph)(20, "max-content")).toEqual([105, 16]);
});

test("a truncated label never measures wider than the space it has", () => {
  const label: UiText = { content: "Hello wonderful world", style };
  expect(uiTextMeasure(engine, label)(40, "at-most")).toEqual([40, 16]);
  expect(uiTextMeasure(engine, { ...label, overflow: "clip" })(40, "at-most")).toEqual([40, 16]);
});

test("text without a lang breaks by the locale", () => {
  const text: UiText = { content: "保存“main”失败", style, wrap: "word" };
  expect(uiTextMeasure(engine, text, "zh-CN")(undefined, "min-content")[0]).toBe(30);
  expect(uiTextMeasure(engine, text, "en-US")(undefined, "min-content")[0]).toBe(50);
  const english = { ...text, style: { ...style, lang: "en" } };
  expect(uiTextMeasure(engine, english, "zh-CN")(undefined, "min-content")[0]).toBe(50);
});

test("the layout's measure hook wraps text to its container", () => {
  const out = computeLayout(
    {
      style: { width: 60, flexDirection: "column", alignItems: "start" },
      children: [{ measure: uiTextMeasure(engine, paragraph) }],
    },
    200,
    200,
  );
  expect(out.children[0]).toMatchObject({ width: 45, height: 48 });
});
