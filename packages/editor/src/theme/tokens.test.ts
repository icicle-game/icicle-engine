import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, test } from "vitest";
import { color, effect, lightColor, lightEffect, themeCss } from "./tokens.ts";

type Token = keyof typeof color;

/** Foreground, background, and the least contrast the pair must reach; 0 where WCAG exempts it. */
const pairs: readonly (readonly [Token, Token, number])[] = [
  ["text.primary", "bg.frame", 4.5],
  ["text.primary", "bg.panel", 4.5],
  ["text.primary", "bg.header", 4.5],
  ["text.primary", "bg.input", 4.5],
  ["text.primary", "bg.overlay", 4.5],
  ["text.primary", "control.bg", 4.5],
  ["text.primary", "control.bg.hover", 4.5],
  ["text.primary", "control.bg.active", 4.5],
  ["text.primary", "row.bg.hover", 4.5],
  ["text.primary", "selection.bg.focused", 4.5],
  ["text.primary", "selection.bg.unfocused", 4.5],
  ["text.primary", "match.bg", 4.5],
  ["text.primary", "error.bg", 4.5],
  ["text.primary", "warning.bg", 4.5],
  ["text.primary", "success.bg", 4.5],
  ["text.primary", "play.bg", 4.5],
  ["text.secondary", "bg.frame", 4.5],
  ["text.secondary", "bg.panel", 4.5],
  ["text.secondary", "bg.header", 4.5],
  ["text.secondary", "bg.input", 4.5],
  ["text.secondary", "bg.overlay", 4.5],
  ["text.secondary", "control.bg", 4.5],
  ["text.secondary", "control.bg.hover", 4.5],
  ["text.secondary", "row.bg.hover", 4.5],
  ["text.secondary", "selection.bg.unfocused", 4.5],
  ["text.muted", "bg.frame", 4.5],
  ["text.muted", "bg.panel", 4.5],
  ["text.muted", "bg.header", 4.5],
  ["text.muted", "bg.input", 4.5],
  ["text.muted", "bg.overlay", 4.5],
  ["text.muted", "control.bg", 4.5],
  ["text.muted", "row.bg.hover", 4.5],
  ["text.muted", "selection.bg.unfocused", 4.5],
  ["text.on-selection-secondary", "selection.bg.focused", 4.5],
  ["text.on-accent", "accent.bg", 4.5],
  ["text.on-accent", "accent.bg.hover", 4.5],
  ["text.on-accent", "accent.bg.active", 4.5],
  ["text.on-accent", "danger.bg", 4.5],
  ["text.on-accent", "danger.bg.hover", 4.5],
  ["accent.fg", "bg.panel", 4.5],
  ["accent.fg", "bg.overlay", 4.5],
  ["error.fg", "bg.panel", 4.5],
  ["error.fg", "bg.header", 4.5],
  ["error.fg", "bg.frame", 4.5],
  ["error.fg", "error.bg", 4.5],
  ["warning.fg", "bg.panel", 4.5],
  ["warning.fg", "bg.frame", 4.5],
  ["warning.fg", "warning.bg", 4.5],
  ["success.fg", "bg.panel", 4.5],
  ["success.fg", "success.bg", 4.5],
  ["axis.x", "bg.panel", 4.5],
  ["axis.x", "bg.input", 4.5],
  ["axis.y", "bg.panel", 4.5],
  ["axis.y", "bg.input", 4.5],
  ["axis.z", "bg.panel", 4.5],
  ["axis.z", "bg.input", 4.5],
  ["axis.w", "bg.input", 4.5],
  ["play.fg", "bg.header", 4.5],
  ["play.fg", "play.bg", 4.5],
  ["play.fg", "bg.frame", 4.5],
  ["text.disabled", "bg.panel", 0],
  ["text.disabled", "bg.input", 0],
  ["focus.ring", "bg.panel", 3],
  ["focus.ring", "bg.header", 3],
  ["focus.ring", "bg.input", 3],
  ["focus.ring", "bg.overlay", 3],
  ["focus.ring", "control.bg", 3],
  ["focus.ring", "selection.bg.focused", 3],
  ["focus.ring", "bg.frame", 3],
  ["accent.fg", "bg.header", 3],
  ["tab.indicator.unfocused", "bg.panel", 3],
  ["icon.default", "bg.panel", 3],
  ["icon.default", "bg.header", 3],
  ["icon.default", "control.bg.hover", 3],
  ["icon.default", "bg.overlay", 3],
  ["icon.active", "selection.bg.focused", 3],
  ["border.strong", "bg.panel", 3],
  ["border.strong", "bg.input", 3],
  ["border.strong", "bg.overlay", 3],
  ["accent.bg", "bg.panel", 3],
  ["text.on-accent", "accent.bg", 3],
  ["slider.thumb", "bg.panel", 3],
  ["slider.fill", "bg.panel", 0],
  ["play.fg", "bg.panel", 3],
  ["play.fg", "bg.frame", 3],
  ["axis.x", "bg.panel", 3],
  ["error.fg", "bg.input", 3],
  ["chart.fixed", "bg.panel", 3],
  ["chart.simulation", "bg.panel", 3],
  ["chart.render", "bg.panel", 3],
  ["chart.gpu", "bg.panel", 3],
  ["border.subtle", "bg.panel", 0],
  ["border.control", "bg.panel", 0],
];

/** WCAG 2.x relative luminance of an opaque `#rrggbb`. */
function luminance(hex: string): number {
  const [r, g, b] = [1, 3, 5].map((i) => {
    const c = Number.parseInt(hex.slice(i, i + 2), 16) / 255;
    return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  }) as [number, number, number];
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}

test("contrast gives the WCAG ratios of known pairs", () => {
  expect(contrast("#ffffff", "#000000")).toBeCloseTo(21, 5);
  expect(contrast("#e6e6e6", "#1c1c1c")).toBeCloseTo(13.65, 2);
  expect(contrast("#6aa8ff", "#1d4f86")).toBeCloseTo(3.44, 2);
});

test("the contrast table has every pair once", () => {
  expect(pairs).toHaveLength(93);
});

test("the light theme has every color and effect the dark one has, and no other", () => {
  expect(Object.keys(lightColor).sort()).toEqual(Object.keys(color).sort());
  expect(Object.keys(lightEffect).sort()).toEqual(Object.keys(effect).sort());
});

describe.each([
  ["dark", color],
  ["light", lightColor],
])("the %s theme", (_, theme: Record<Token, string>) => {
  test.each(pairs)("%s on %s reaches %f:1", (fg, bg, min) => {
    expect(contrast(theme[fg], theme[bg])).toBeGreaterThanOrEqual(min);
  });

  test("colors that take part in contrast are opaque six-digit hex", () => {
    for (const value of Object.values(theme)) expect(value).toMatch(/^#[0-9a-f]{6}$/);
  });
});

test("every text color, axis color, chart color, the Play color and the focus ring is checked as a foreground", () => {
  const foregrounds = new Set(pairs.map(([fg]) => fg));
  const needed = (Object.keys(color) as Token[]).filter(
    (t) => /^(text|axis|chart)\./.test(t) || t === "play.fg" || t === "focus.ring",
  );
  expect(needed.filter((t) => !foregrounds.has(t))).toEqual([]);
});

test("the theme sets each token as a CSS variable named with dashes for dots", () => {
  const css = themeCss();
  expect(css).toContain("--bg-panel: #1c1c1c;");
  expect(css).toContain("--text-on-selection-secondary: #c7d6ec;");
  expect(css).toContain("--space-8: 8px;");
  expect(css).toContain("--shadow-overlay: 0 4px 16px rgba(0,0,0,0.45);");
  expect(css).toMatch(/prefers-reduced-motion: reduce[^}]*--duration-fast: 0ms/);
});

/** The declarations of the first rule whose selector is `selector`, in `css`. */
function block(css: string, selector: string): string {
  const start = css.indexOf(`${selector} {`);
  expect(start, selector).toBeGreaterThanOrEqual(0);
  return css.slice(start + selector.length + 2, css.indexOf("}", start));
}

test("the theme is dark by default and on the scene, light where the OS prefers it unless dark is chosen, and light where chosen", () => {
  const css = themeCss();
  const dark = block(css, ":root, [data-on-scene]");
  expect(dark).toContain("--bg-panel: #1c1c1c;");
  expect(dark).toContain("--scrim: rgba(0,0,0,0.5);");
  expect(dark).toContain("color-scheme: dark;");
  expect(dark).not.toContain("--space-8");
  const system = css.slice(css.indexOf("@media (prefers-color-scheme: light) {"));
  const light = [
    block(system, ':root:not([data-theme="dark"])'),
    block(css, ':root[data-theme="light"]'),
  ];
  for (const b of light) {
    expect(b).toContain(`--bg-panel: ${lightColor["bg.panel"]};`);
    expect(b).toContain(`--scrim: ${lightEffect.scrim};`);
    expect(b).toContain("color-scheme: light;");
    expect(b.match(/--/g)).toHaveLength(Object.keys(color).length + Object.keys(effect).length);
  }
  expect(css.indexOf(":root, [data-on-scene]")).toBeLessThan(
    css.indexOf(':root[data-theme="light"]'),
  );
});

test("no Editor source writes a color of its own: colors come from the theme's tokens", () => {
  const src = join(import.meta.dirname, "..");
  // The color picker draws the colors it picks from: its spectrum, and rings seen on any color.
  const own = [
    join("theme", "tokens.ts"),
    join("ui", "color-field.tsx"),
    join("ui", "color-field.css"),
  ];
  const files = readdirSync(src, { recursive: true, encoding: "utf8" }).filter(
    (f) => /\.(ts|tsx|css)$/.test(f) && !/\.test\./.test(f) && !own.includes(f),
  );
  // A CSS color function, not a name ending in one, such as `hsvToRgb(`.
  const literal = /#[0-9a-f]{3,8}\b|(?<![a-z])(rgba?|hsla?)\(/i;
  expect(files.filter((f) => literal.test(readFileSync(join(src, f), "utf8")))).toEqual([]);
});
