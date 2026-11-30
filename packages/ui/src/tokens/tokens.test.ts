import { describe, expect, test } from "vitest";
import { colorText } from "./color.ts";
import { BUILTIN_THEMES, builtinTheme, DEFAULT_THEME_ID } from "./theme.ts";
import { elevationStyle, resolveDesignTokens, stateColor } from "./tokens.ts";

const glacier = builtinTheme(DEFAULT_THEME_ID);
if (!glacier) throw new Error("default theme missing");

describe("resolveDesignTokens", () => {
  test("ships the four built-in themes with Glacier as default", () => {
    expect(BUILTIN_THEMES.map((t) => [t.id, t.seeds.mode])).toEqual([
      ["glacier", "dark"],
      ["glacier-light", "light"],
      ["basalt", "dark"],
      ["glacier-contrast", "dark"],
    ]);
  });

  test("icon sizes are size tiers of the icon font; only the toolbar one follows density", () => {
    const icons = (density: "default" | "compact") => {
      const { size } = resolveDesignTokens({ theme: glacier, density, reduceMotion: false });
      return [size.iconXs, size.iconSm, size.icon, size.iconToolbar, size.iconXl];
    };
    expect(icons("default")).toEqual([12, 14, 16, 20, 32]);
    expect(icons("compact")).toEqual([12, 14, 16, 16, 32]);
  });

  test("the header's control fill is the control surface in a dark Theme and the panel surface in a light one", () => {
    const light = builtinTheme("glacier-light");
    if (!light) throw new Error("glacier-light missing");
    const dark = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const lit = resolveDesignTokens({ theme: light, density: "default", reduceMotion: false });
    expect(dark.component.header.controlBg).toEqual(dark.color.surface.control);
    expect(lit.component.header.controlBg).toEqual(lit.color.surface.panel);
    expect(lit.component.header.controlBg).not.toEqual(lit.color.surface.control);
    expect(dark.component.header.control).toBe(28);
  });

  test("density changes control sizes and padding but not type", () => {
    const normal = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const compact = resolveDesignTokens({
      theme: glacier,
      density: "compact",
      reduceMotion: false,
    });
    expect([
      normal.size.row,
      normal.size.control,
      normal.size.header,
      normal.size.pad.panel,
    ]).toEqual([24, 24, 48, 12]);
    expect([
      compact.size.row,
      compact.size.control,
      compact.size.header,
      compact.size.pad.panel,
    ]).toEqual([20, 20, 40, 8]);
    expect(compact.component.header.control).toBe(24);
    expect(compact.size.island).toEqual(normal.size.island);
    expect(compact.type).toEqual(normal.type);
    expect(normal.type.body).toEqual({
      fontFamily: "sans",
      fontSize: 12,
      lineHeight: 16,
      fontWeight: "normal",
    });
    expect(normal.type.mono.fontFamily).toBe("mono");
  });

  test("reduceMotion zeroes durations and keeps delays", () => {
    const normal = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const reduced = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: true });
    expect([
      normal.motion.enter.durationMs,
      normal.motion.exit.durationMs,
      normal.motion.hover.t95Ms,
    ]).toEqual([160, 100, 120]);
    expect(normal.motion.hover.lambda).toBeCloseTo(25, 9);
    expect([
      reduced.motion.enter.durationMs,
      reduced.motion.layout.durationMs,
      reduced.motion.press.t95Ms,
    ]).toEqual([0, 0, 0]);
    expect(reduced.motion.delay).toEqual(normal.motion.delay);
  });

  test("elevation shadows are weaker in light mode", () => {
    const light = builtinTheme("glacier-light");
    if (!light) throw new Error("light theme missing");
    const dark = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const lit = resolveDesignTokens({ theme: light, density: "default", reduceMotion: false });
    expect(dark.elevation.mid.map((l) => l.alpha)).toEqual([0.2, 0.2]);
    expect(lit.elevation.mid.map((l) => l.alpha)).toEqual([0.12, 0.12]);
    expect(dark.elevation.none).toEqual([]);
  });

  test("an elevation resolves to every layer of its recipe in the theme's shadow color", () => {
    const light = builtinTheme("glacier-light");
    if (!light) throw new Error("light theme missing");
    const lit = resolveDesignTokens({ theme: light, density: "default", reduceMotion: false });
    const [r, g, b] = lit.color.shadow.color;
    // 0 2 4 0 / 0.20 + 0 12 32 0 / 0.28, at the light-mode factor 0.6.
    expect(elevationStyle(lit, "high").shadows).toEqual([
      { x: 0, y: 2, blur: 4, spread: 0, color: [r, g, b, 0.12] },
      { x: 0, y: 12, blur: 32, spread: 0, color: [r, g, b, 0.168] },
    ]);
  });

  test("a theme change yields a different frozen token set", () => {
    const basalt = builtinTheme("basalt");
    if (!basalt) throw new Error("basalt missing");
    const a = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const b = resolveDesignTokens({ theme: basalt, density: "default", reduceMotion: false });
    expect(b.theme.id).toBe("basalt");
    expect(colorText(b.color.accent.base)).not.toBe(colorText(a.color.accent.base));
    expect(Object.isFrozen(a.color.surface)).toBe(true);
    expect(Object.isFrozen(a.size.pad)).toBe(true);
  });

  test("theme overrides reach the resolved colors", () => {
    const t = resolveDesignTokens({
      theme: { ...glacier, overrides: { "surface.panel": [0.1, 0.2, 0.3, 1] } },
      density: "default",
      reduceMotion: false,
    });
    expect(t.color.surface.panel).toEqual([0.1, 0.2, 0.3, 1]);
  });

  test("stateColor lays the hover or press veil over a fill as an opaque color", () => {
    const t = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
    const fill = t.color.surface.control;
    const hover = stateColor(fill, "hover", t);
    const press = stateColor(fill, "press", t);
    expect(hover[3]).toBe(1);
    // Dark mode veils are white, so hovering brightens and pressing brightens more.
    expect(hover[0]).toBeGreaterThan(fill[0]);
    expect(press[0]).toBeGreaterThan(hover[0]);
    // On a transparent ghost fill the veil itself shows.
    expect(stateColor([0, 0, 0, 0], "hover", t)).toEqual(t.color.state.hover);
  });
});
