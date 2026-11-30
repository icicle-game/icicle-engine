import type { Optional } from "@icicle-engine/core";
import { loadTextEngine, type RasterizedGlyph } from "@icicle-engine/text";
import { expect, test } from "vitest";
import { testTokens } from "../tokens/test-tokens.ts";
import { icon, iconCodePoint, iconToneColor } from "./icon.ts";
import { ICON_NAMES, ICON_SIZES } from "./icon-names.generated.ts";

const engine = await loadTextEngine();

test("an icon's code point is in plane 15, a block per size tier, a slot per name in order", () => {
  expect(iconCodePoint("add", 12)).toBe(0xf0000);
  expect(iconCodePoint("add-keyframe", 14)).toBe(0xf1001);
  expect(iconCodePoint("window-restore", 32)).toBe(0xf4085);
});

test("the Text Engine has a glyph of its own for every Icon Name at every size tier", () => {
  const ids = ICON_SIZES.flatMap((size) => {
    const inst = engine.primary({ family: "icon", size });
    return ICON_NAMES.map((name) => engine.glyphFor(inst, iconCodePoint(name, size)));
  });
  expect(ids.filter((id) => id === 0)).toEqual([]);
  expect(new Set(ids).size).toBe(ICON_NAMES.length * ICON_SIZES.length);
});

/** The covered pixels' bounds in em-box pixels from the top left, or undefined when none is. */
function inkBounds(r: RasterizedGlyph, p: number): Optional<[number, number, number, number]> {
  let ink: Optional<[number, number, number, number]>;
  for (let y = 0; y < r.height; y++) {
    for (let x = 0; x < r.width; x++) {
      if ((r.coverage[y * r.width + x] ?? 0) === 0) continue;
      const [px, py] = [r.left + x, p - r.top + y];
      ink = ink
        ? [Math.min(ink[0], px), Math.min(ink[1], py), Math.max(ink[2], px), Math.max(ink[3], py)]
        : [px, py, px, py];
    }
  }
  return ink;
}

test("every icon at every size tier and UI scale rasterizes inside its P x P box", () => {
  const problems: string[] = [];
  for (const size of ICON_SIZES) {
    const inst = engine.primary({ family: "icon", size });
    for (const s of [1, 1.25, 1.5, 2]) {
      const p = Math.round(size * s);
      for (const name of ICON_NAMES) {
        const glyph = engine.glyphFor(inst, iconCodePoint(name, size));
        const ink = inkBounds(engine.rasterize(inst, glyph, p * 64, 0), p);
        const at = `${name}.${size}@${s}x`;
        if (!ink) problems.push(`${at} is empty`);
        else if (Math.min(...ink) < 0 || Math.max(...ink) >= p)
          problems.push(`${at} leaves its box`);
      }
    }
  }
  expect(problems).toEqual([]);
});

test("icon() is a node showing the named icon, 16 px unless sized", () => {
  expect(icon("search")).toEqual({ icon: { name: "search", size: 16 } });
  expect(icon("close", 12)).toEqual({ icon: { name: "close", size: 12 } });
});

test("each Icon Tone is its token's color", () => {
  const t = testTokens();
  const c = t.color;
  expect(
    (
      [
        "default",
        "strong",
        "muted",
        "disabled",
        "accent",
        "onAccent",
        "success",
        "warning",
        "danger",
        "info",
        "playRunning",
        "playPaused",
      ] as const
    ).map((tone) => iconToneColor(t, tone)),
  ).toEqual([
    c.text.secondary,
    c.text.primary,
    c.text.tertiary,
    c.text.disabled,
    c.accent.base,
    c.text.onAccent,
    c.status.success,
    c.status.warning,
    c.status.danger,
    c.status.info,
    c.play.running,
    c.play.paused,
  ]);
});
