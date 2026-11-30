import { describe, expect, test } from "vitest";
import type { UiColor } from "../ui-tree.ts";
import { colorText, composite, contrastRatio, oklch, toOklab } from "./color.ts";
import { type ColorTokens, colorToken, deriveColorTokens } from "./derive.ts";
import { BUILTIN_THEMES, type ThemeSeeds } from "./theme.ts";

const seedsOf = (id: string): ThemeSeeds => {
  const theme = BUILTIN_THEMES.find((t) => t.id === id);
  if (!theme) throw new Error(`no builtin theme ${id}`);
  return theme.seeds;
};
const hex = (c: UiColor) => colorText(c).slice(0, 7).toUpperCase();

const toLinear = (v: number) => (v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4);
const toSrgb = (v: number) => {
  const x = Math.min(1, Math.max(0, v));
  return x <= 0.0031308 ? 12.92 * x : 1.055 * x ** (1 / 2.4) - 0.055;
};
type Row = readonly [number, number, number];
/** A color as seen without one kind of cone: a linear RGB matrix of Machado et al. 2009 at severity 1. */
const dichromat =
  (rows: readonly [Row, Row, Row]) =>
  (c: UiColor): UiColor => {
    const rgb = [toLinear(c[0]), toLinear(c[1]), toLinear(c[2])] as const;
    const at = (m: Row) => toSrgb(m[0] * rgb[0] + m[1] * rgb[1] + m[2] * rgb[2]);
    return [at(rows[0]), at(rows[1]), at(rows[2]), c[3]];
  };
const VISIONS = {
  normal: (c: UiColor) => c,
  protan: dichromat([
    [0.152286, 1.052583, -0.204868],
    [0.114503, 0.786281, 0.099216],
    [-0.003882, -0.048116, 1.051998],
  ]),
  deutan: dichromat([
    [0.367322, 0.860646, -0.227968],
    [0.280085, 0.672501, 0.047413],
    [-0.01182, 0.04294, 0.968881],
  ]),
};
const labDistance = (x: UiColor, y: UiColor) => {
  const [a, b] = [toOklab(x), toOklab(y)];
  return Math.hypot(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
};

describe("deriveColorTokens", () => {
  const glacier = deriveColorTokens(seedsOf("glacier"), {}).color;
  const light = deriveColorTokens(seedsOf("glacier-light"), {}).color;

  test("Glacier and Glacier Light surfaces match the reference values", () => {
    const surfaces = (c: ColorTokens) =>
      [
        c.surface.app,
        c.surface.input,
        c.surface.panel,
        c.surface.raised,
        c.surface.overlay,
        c.surface.control,
      ].map(hex);
    expect(surfaces(glacier)).toEqual([
      "#0B0F13",
      "#121519",
      "#181C20",
      "#22262A",
      "#22262A",
      "#2B3034",
    ]);
    expect(surfaces(light)).toEqual([
      "#E0E5EB",
      "#F0F6FC",
      "#F9FCFF",
      "#EDF2F8",
      "#FFFFFF",
      "#E3E8EE",
    ]);
  });

  test("text levels share one ink and differ only in alpha", () => {
    const alphas = (c: ColorTokens) =>
      [c.text.primary, c.text.secondary, c.text.tertiary, c.text.disabled].map((x) =>
        Number(x[3].toFixed(2)),
      );
    expect(alphas(glacier)).toEqual([0.93, 0.64, 0.46, 0.3]);
    expect(alphas(light)).toEqual([0.95, 0.68, 0.52, 0.32]);
    expect(hex(glacier.text.primary)).toBe(hex(glacier.text.tertiary));
    expect(glacier.text.onAccent).toEqual([1, 1, 1, 1]);
  });

  test("accent tokens move lightness toward the ink until they meet their floors", () => {
    expect(hex(glacier.accent.base)).toBe("#24ABE8");
    expect(hex(glacier.accent.text)).toBe("#24ABE8");
    expect(hex(glacier.accent.solid)).toBe("#007EB0");
    expect(hex(light.accent.base)).toBe("#008BC1");
    expect(hex(light.accent.text)).toBe("#0076A5");
    expect(hex(light.accent.solid)).toBe("#007BAB");
    expect(glacier.focus.ring).toEqual(glacier.accent.base);
    expect(glacier.play.running).toEqual(glacier.accent.base);
    expect(glacier.play.paused).toEqual(glacier.status.warning);
    expect(glacier.accent.muted[3]).toBe(0.16);
    expect(light.accent.muted[3]).toBe(0.12);
  });

  test("selection, status and viewport colors match the reference values", () => {
    expect(hex(composite(glacier.selection.focused, glacier.surface.panel))).toBe("#1B4458");
    expect(hex(composite(light.selection.focused, light.surface.panel))).toBe("#CCE8F4");
    const status = (c: ColorTokens) =>
      [c.status.success, c.status.warning, c.status.danger, c.status.info].map(hex);
    expect(status(glacier)).toEqual(["#68CA80", "#E8A127", "#FF8A82", "#72B8F2"]);
    expect(status(light)).toEqual(["#0A7E3A", "#8D5E00", "#B63132", "#266EA4"]);
    expect(hex(glacier.viewport.selection)).toBe("#F3821D");
    expect(hex(glacier.viewport.active)).toBe("#FFBB69");
    expect(glacier.gizmo.hover).toEqual(glacier.viewport.active);
    expect(glacier.viewport.hover[3]).toBe(0.5);
    expect(glacier.status.successMuted[3]).toBe(0.14);
    expect(glacier.assetType.other).toEqual(glacier.text.tertiary);
  });

  test.each(BUILTIN_THEMES)(
    "$name's asset type colors stay apart for normal, protan and deutan vision, and stand out on the surfaces they are drawn on",
    ({ seeds }) => {
      const { color } = deriveColorTokens(seeds, {});
      const { other: _, ...hues } = color.assetType;
      const names = Object.keys(hues) as (keyof typeof hues)[];
      expect(names).toHaveLength(7);
      for (const name of names) {
        for (const on of [color.surface.panel, color.surface.raised]) {
          expect(contrastRatio(hues[name], on), name).toBeGreaterThan(3);
        }
      }
      const pairs = names.flatMap((a, i) => names.slice(i + 1).map((b) => [a, b] as const));
      for (const [vision, seen] of Object.entries(VISIONS)) {
        const least = pairs
          .map(([a, b]) => ({ a, b, distance: labDistance(seen(hues[a]), seen(hues[b])) }))
          .reduce((x, y) => (y.distance < x.distance ? y : x));
        expect(least.distance, `${vision}: ${least.a}/${least.b}`).toBeGreaterThan(0.055);
      }
    },
  );

  test("every built-in theme passes every contrast floor", () => {
    for (const theme of BUILTIN_THEMES) {
      const { contrast } = deriveColorTokens(theme.seeds, {});
      expect(contrast.length).toBeGreaterThan(30);
      expect(contrast.filter((c) => !c.pass)).toEqual([]);
    }
  });

  test("the contrast report measures the floors on the derived colors", () => {
    const { color, contrast } = deriveColorTokens(seedsOf("glacier"), {});
    const check = contrast.find((c) => c.fg === "text.primary" && c.bg === "surface.panel");
    expect(check?.floor).toBe(7);
    expect(check?.ratio).toBeCloseTo(contrastRatio(color.text.primary, color.surface.panel), 9);
    expect(check?.ratio).toBeCloseTo(14.27, 1);
    expect(colorToken(color, "surface.panel")).toBe(color.surface.panel);
  });

  test("random seeds always derive tokens that pass every floor", () => {
    let state = 0x9e3779b9;
    const rand = () => {
      state = (state * 1664525 + 1013904223) >>> 0;
      return state / 2 ** 32;
    };
    for (let i = 0; i < 300; i++) {
      const seeds: ThemeSeeds = {
        mode: rand() < 0.5 ? "dark" : "light",
        base: { hue: rand() * 360, chroma: rand() * 0.04 },
        accent: oklch(rand(), rand() * 0.37, rand() * 360),
        highlight: oklch(rand(), rand() * 0.37, rand() * 360),
        contrast: rand(),
      };
      const failing = deriveColorTokens(seeds, {}).contrast.filter((c) => !c.pass);
      expect({ seeds, failing }).toEqual({ seeds, failing: [] });
    }
  });

  test("overrides replace derived tokens and failing pairs are reported, not fixed", () => {
    const { color, contrast } = deriveColorTokens(seedsOf("glacier"), {
      "text.secondary": [1, 1, 1, 0.2],
    });
    expect(color.text.secondary).toEqual([1, 1, 1, 0.2]);
    const failing = contrast.filter((c) => !c.pass).map((c) => `${c.fg}/${c.bg}`);
    expect(failing).toContain("text.secondary/surface.panel");
  });
});
