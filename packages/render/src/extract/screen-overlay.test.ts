import type { Host, World } from "@icicle-engine/core";
import { loadTextEngine } from "@icicle-engine/text";
import { expect, test, vi } from "vitest";
import { composeScreen, createScreenText } from "./screen-overlay.ts";

const engine = await loadTextEngine();
const white = [1, 1, 1] as const;
const line = (text: string, color: readonly [number, number, number] = white) => ({ text, color });
const compose = (
  messages: readonly { text: string; color: readonly [number, number, number] }[],
  window = { width: 400, height: 300 },
  layout: Parameters<typeof composeScreen>[3] = {},
) => composeScreen(engine, messages, window, layout);

type Picture = NonNullable<ReturnType<typeof compose>>;
const pixels = (p: Picture) =>
  Array.from({ length: p.width * p.height }, (_, i) => [...p.data.subarray(i * 4, i * 4 + 4)]);
/** The rows with a chip, as runs of their first and last one. */
const chips = (p: Picture) => {
  const out: [number, number][] = [];
  for (let y = 0; y < p.height; y++) {
    if (p.data[y * p.width * 4 + 3] === 0) continue;
    const last = out.at(-1);
    if (last && last[1] === y - 1) last[1] = y;
    else out.push([y, y]);
  }
  return out;
};

test("messages stack from 8 px inside the top left, each on a dark chip with a gap between", () => {
  const p = compose([line("60 fps"), line("Hello")]) as Picture;
  expect([p.x, p.y]).toEqual([8, 8]);
  expect(chips(p)).toEqual([
    [0, 19],
    [22, 41],
  ]);
  // Between two chips nothing is drawn; a chip's corner is translucent black.
  expect(pixels(p)[20 * p.width]).toEqual([0, 0, 0, 0]);
  expect(pixels(p)[0]).toEqual([0, 0, 0, 168]);
});

test("a message is drawn in its color, opaque where a glyph covers a pixel", () => {
  const p = compose([line("MMMM", [1, 0.5, 0])]) as Picture;
  expect(pixels(p)).toContainEqual([255, 128, 0, 255]);
  // Premultiplied over the chip, every pixel of the text is a mix of the two.
  expect(pixels(p).every(([r = 0, g = 0, b = 0]) => Math.abs(g - r / 2) <= 1 && b === 0)).toBe(
    true,
  );
});

test("Chinese text draws with the bundled CJK font", () => {
  const p = compose([line("得分")]) as Picture;
  expect(pixels(p).filter(([r = 0]) => r > 128).length).toBeGreaterThan(40);
});

test("the scale and the inset are the layout's", () => {
  const p = compose([line("60 fps")], undefined, { scale: 2, inset: { top: 48, left: 4 } });
  expect([p?.x, p?.y, p?.height]).toEqual([8, 96, 40]);
});

test("long text wraps inside the Window, at most 8 lines, and a word too long for a line stays inside", () => {
  const words = compose([line("word ".repeat(400))]) as Picture;
  expect(words.x + words.width).toBeLessThanOrEqual(400 - 8);
  expect(words.height).toBe(8 * 18 + 2);
  const token = compose([line("x".repeat(400))]) as Picture;
  expect(token.x + token.width).toBeLessThanOrEqual(400 - 8);
});

test("messages past the bottom inset are left out, and a Window with no room shows none", () => {
  const many = Array.from({ length: 10 }, (_, i) => line(`line ${i}`));
  const p = compose(many, { width: 400, height: 100 }, { inset: { bottom: 40 } }) as Picture;
  expect(chips(p)).toHaveLength(2);
  expect(compose(many, { width: 400, height: 20 })).toBeUndefined();
  expect(compose(many, { width: 20, height: 400 })).toBeUndefined();
  expect(compose([])).toBeUndefined();
});

test("text that changes rasterizes no glyph it drew before again", async () => {
  const text = createScreenText(
    { resource: () => undefined } as unknown as World,
    {} as Host,
    () => {},
  );
  await text.load();
  const spy = vi.spyOn(engine, "rasterize");
  const draw = (s: string) =>
    composeScreen({ layout: engine.layout, rasterize: text.rasterize }, [line(s)], {
      width: 400,
      height: 300,
    });
  const first = draw("12 12");
  const calls = spy.mock.calls.length;
  expect(calls).toBeGreaterThan(0);
  expect(draw("12 12")).toEqual(first);
  expect(spy.mock.calls.length).toBe(calls);
  spy.mockRestore();
  text.dispose();
});
