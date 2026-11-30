import { describe, expect, test } from "vitest";
import type { UiColor } from "../ui-tree.ts";
import {
  colorText,
  composite,
  contrastRatio,
  oklch,
  oklchText,
  parseColor,
  toOklab,
  toOklch,
} from "./color.ts";

describe("color math", () => {
  test("oklch converts to sRGB hex", () => {
    expect(colorText(oklch(0.7, 0.14, 235))).toBe("#24abe8ff");
    expect(colorText(oklch(0, 0, 0))).toBe("#000000ff");
    expect(colorText(oklch(1, 0, 0))).toBe("#ffffffff");
    expect(colorText(oklch(0.5, 0, 0, 0.5))).toBe("#63636380");
  });

  test("out-of-gamut colors keep lightness and hue and lose chroma", () => {
    const mapped = oklch(0.9, 0.4, 25);
    for (const channel of mapped.slice(0, 3)) {
      expect(channel).toBeGreaterThanOrEqual(0);
      expect(channel).toBeLessThanOrEqual(1);
    }
    const [l, c, h] = toOklch(mapped);
    expect(l).toBeCloseTo(0.9, 3);
    expect(h).toBeCloseTo(25, 0);
    expect(c).toBeLessThan(0.4);
    expect(c).toBeGreaterThan(0.05);
  });

  test("toOklab matches Ottosson's reference values for the sRGB primaries and white", () => {
    const table: [UiColor, [number, number, number]][] = [
      [
        [1, 1, 1, 1],
        [1, 0, 0],
      ],
      [
        [1, 0, 0, 1],
        [0.627955, 0.224863, 0.125846],
      ],
      [
        [0, 1, 0, 1],
        [0.86644, -0.233888, 0.179498],
      ],
      [
        [0, 0, 1, 1],
        [0.452014, -0.032457, -0.311528],
      ],
    ];
    for (const [srgb, lab] of table) {
      const [L, a, b, alpha] = toOklab(srgb);
      expect(L).toBeCloseTo(lab[0], 4);
      expect(a).toBeCloseTo(lab[1], 4);
      expect(b).toBeCloseTo(lab[2], 4);
      expect(alpha).toBe(1);
    }
  });

  test("toOklch inverts oklch", () => {
    const [l, c, h, a] = toOklch(oklch(0.62, 0.11, 140, 0.25));
    expect(l).toBeCloseTo(0.62, 6);
    expect(c).toBeCloseTo(0.11, 6);
    expect(h).toBeCloseTo(140, 4);
    expect(a).toBe(0.25);
  });

  test("parseColor reads hex and oklch() forms", () => {
    expect(parseColor("#fff")).toEqual([1, 1, 1, 1]);
    expect(parseColor("#FF000080")).toEqual([1, 0, 0, 128 / 255]);
    expect(colorText(parseColor("#24ABE8") ?? [0, 0, 0, 0])).toBe("#24abe8ff");
    expect(colorText(parseColor("oklch(0.70 0.14 235)") ?? [0, 0, 0, 0])).toBe("#24abe8ff");
    expect(colorText(parseColor("oklch(70% 0.14 235 / 0.5)") ?? [0, 0, 0, 0])).toBe("#24abe880");
    expect(parseColor(" oklch( 1 0 0 ) ")).toEqual(oklch(1, 0, 0));
  });

  test("oklchText writes the fewest digits, two at least, that read back to the same color", () => {
    expect(oklchText(oklch(0.7, 0.14, 235))).toBe("oklch(0.70 0.14 235)");
    expect(oklchText(oklch(0.72, 0.17, 55, 0.5))).toBe("oklch(0.72 0.17 55 / 0.5)");
    expect(oklchText(oklch(0.6234, 0.0789, 201.5))).toBe("oklch(0.6234 0.0789 201.50)");
    // A color picked in hex keeps its bytes, unlike #rrggbbaa text of a picked OKLCH value.
    for (const hex of ["#3366cc", "#f3821d", "#000000", "#ffffff"]) {
      const color = parseColor(hex) as UiColor;
      const again = parseColor(oklchText(color)) as UiColor;
      for (let i = 0; i < 4; i++) expect(again[i]).toBeCloseTo(color[i] as number, 4);
    }
  });

  test("parseColor rejects malformed text", () => {
    for (const bad of [
      "",
      "#12",
      "#12345",
      "#ggg",
      "red",
      "oklch(0.5 0.1)",
      "oklch(a b c)",
      "rgb(0,0,0)",
    ]) {
      expect(parseColor(bad)).toBeUndefined();
    }
  });

  test("contrastRatio follows WCAG 2 relative luminance", () => {
    expect(contrastRatio([1, 1, 1, 1], [0, 0, 0, 1])).toBeCloseTo(21, 6);
    expect(contrastRatio([0, 0, 0, 1], [1, 1, 1, 1])).toBeCloseTo(21, 6);
    // #777777 on white is the classic 4.48:1.
    expect(contrastRatio(parseColor("#777777") ?? [0, 0, 0, 0], [1, 1, 1, 1])).toBeCloseTo(4.48, 2);
  });

  test("translucent foregrounds are composited over the background in sRGB space first", () => {
    expect(composite([1, 1, 1, 0.5], [0, 0, 0, 1])).toEqual([0.5, 0.5, 0.5, 1]);
    expect(contrastRatio([1, 1, 1, 0.5], [0, 0, 0, 1])).toBeCloseTo(
      contrastRatio([0.5, 0.5, 0.5, 1], [0, 0, 0, 1]),
      9,
    );
  });
});
