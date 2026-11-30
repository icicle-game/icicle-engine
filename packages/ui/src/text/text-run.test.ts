import { loadTextEngine } from "@icicle-engine/text";
import { expect, test } from "vitest";
import { UiInstanceList, UiPrimitive } from "../paint.ts";
import { layoutUiText } from "../ui-text.ts";
import { type UiNode, UiTree } from "../ui-tree.ts";
import { GlyphAtlas } from "./glyph-atlas.ts";

const engine = await loadTextEngine();
const TEXT = { family: "ui", size: 12, lineHeight: 16 };
const width = (content: string) => layoutUiText(engine, { content, style: TEXT }, undefined).width;

/** The glyph quads `UiTree.paint` writes for one line of 12/16 text whose line box starts at y 10. */
function glyphQuads(text: string, s: number): (readonly [number, number, number, number])[] {
  const root: UiNode = {
    key: "root",
    style: { width: "100%", height: "100%" },
    children: [
      {
        key: "label",
        text: { content: text, style: TEXT },
        style: { position: "absolute", left: 3.3, top: 10, height: 16 },
      },
    ],
  };
  const list = new UiInstanceList();
  new UiTree(root).paint(list, {
    width: 400 * s,
    height: 100 * s,
    scale: s,
    atlas: new GlyphAtlas(engine),
  });
  const f32 = list.instances;
  const u32 = new Uint32Array(f32.buffer, f32.byteOffset, f32.length);
  const quads: (readonly [number, number, number, number])[] = [];
  for (let i = 0; i < list.count; i++) {
    if (((u32[i * 32 + 20] as number) & 0xff) !== UiPrimitive.glyph) continue;
    quads.push([...f32.subarray(i * 32, i * 32 + 4)] as unknown as [
      number,
      number,
      number,
      number,
    ]);
  }
  return quads;
}

test("text measures by shaped advances: kerning narrows AV and a hanzi is one em", () => {
  expect(width("AV")).toBeLessThan(width("A") + width("V"));
  expect(width("中文")).toBe(24);
});

test("the line's baseline is centred on the Inter ascender and descender and rounded per scale", () => {
  // H sits on the baseline, so its bitmap ends there.
  const baselines = [1, 1.25, 1.5, 2].map((s) => {
    const [h] = glyphQuads("H", s);
    return h ? h[1] + h[3] : Number.NaN;
  });
  expect(baselines).toEqual([22, 28, 34, 45]);
});

test("every glyph quad starts on a whole device pixel at fractional scales", () => {
  for (const s of [1.25, 1.5]) {
    const quads = glyphQuads("Hamburgefonstiv AV 0123 中文", s);
    expect(quads.length).toBeGreaterThan(20);
    for (const [x, y] of quads) expect([x, y].every(Number.isInteger)).toBe(true);
  }
});
