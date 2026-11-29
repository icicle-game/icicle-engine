import type { Optional } from "@icicle-engine/core";
import type { UiColor } from "../ui-tree.ts";

/** OKLCH lightness `[0, 1]`, chroma, hue in degrees and straight alpha. */
export type Oklch = readonly [l: number, c: number, h: number, a: number];

const GAMUT_EPSILON = 1e-7;

function oklchToLinear(l: number, c: number, h: number): [number, number, number] {
  const rad = (h * Math.PI) / 180;
  const a = c * Math.cos(rad);
  const b = c * Math.sin(rad);
  const l_ = (l + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const m_ = (l - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const s_ = (l - 0.0894841775 * a - 1.291485548 * b) ** 3;
  return [
    4.0767416621 * l_ - 3.3077115913 * m_ + 0.2309699292 * s_,
    -1.2684380046 * l_ + 2.6097574011 * m_ - 0.3413193965 * s_,
    -0.0041960863 * l_ - 0.7034186147 * m_ + 1.707614701 * s_,
  ];
}

const inGamut = (rgb: readonly number[]): boolean =>
  rgb.every((v) => v >= -GAMUT_EPSILON && v <= 1 + GAMUT_EPSILON);

const encode = (v: number): number => {
  const x = Math.min(1, Math.max(0, v));
  return x <= 0.0031308 ? 12.92 * x : 1.055 * x ** (1 / 2.4) - 0.055;
};

const decode = (v: number): number => (v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4);

/** sRGB color for an OKLCH value; out-of-gamut colors keep L and H and bisect chroma down. */
export function oklch(l: number, c: number, h: number, alpha = 1): UiColor {
  const lightness = Math.min(1, Math.max(0, l));
  let rgb = oklchToLinear(lightness, c, h);
  if (!inGamut(rgb)) {
    let lo = 0;
    let hi = c;
    rgb = oklchToLinear(lightness, 0, h);
    for (let i = 0; i < 32; i++) {
      const mid = (lo + hi) / 2;
      const candidate = oklchToLinear(lightness, mid, h);
      if (inGamut(candidate)) {
        lo = mid;
        rgb = candidate;
      } else {
        hi = mid;
      }
    }
  }
  return [encode(rgb[0]), encode(rgb[1]), encode(rgb[2]), alpha];
}

/** OKLCH of an sRGB color (hue 0 for achromatic colors). */
export function toOklch(color: UiColor): Oklch {
  const r = decode(color[0]);
  const g = decode(color[1]);
  const b = decode(color[2]);
  const l_ = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const m_ = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s_ = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
  const L = 0.2104542553 * l_ + 0.793617785 * m_ - 0.0040720468 * s_;
  const A = 1.9779984951 * l_ - 2.428592205 * m_ + 0.4505937099 * s_;
  const B = 0.0259040371 * l_ + 0.7827717662 * m_ - 0.808675766 * s_;
  const c = Math.hypot(A, B);
  const h = c < 1e-9 ? 0 : ((Math.atan2(B, A) * 180) / Math.PI + 360) % 360;
  return [L, c, h, color[3]];
}

const HEX = /^#([0-9a-f]{3}|[0-9a-f]{6}|[0-9a-f]{8})$/i;
const NUMBER = String.raw`[+-]?(?:\d+\.?\d*|\.\d+)`;
const OKLCH = new RegExp(
  String.raw`^oklch\(\s*(${NUMBER})(%?)\s+(${NUMBER})\s+(${NUMBER})\s*(?:/\s*(${NUMBER})\s*)?\)$`,
  "i",
);

/** Parses `#rgb`, `#rrggbb`, `#rrggbbaa`, `oklch(L C H)` and `oklch(L C H / A)` (L as 0–1 or a percentage). */
export function parseColor(text: string): Optional<UiColor> {
  const s = text.trim();
  const hex = HEX.exec(s)?.[1];
  if (hex !== undefined) {
    const full = hex.length === 3 ? [...hex].map((d) => d + d).join("") : hex;
    const byte = (i: number) => Number.parseInt(full.slice(i * 2, i * 2 + 2), 16) / 255;
    return [byte(0), byte(1), byte(2), full.length === 8 ? byte(3) : 1];
  }
  const m = OKLCH.exec(s);
  if (!m) return undefined;
  const l = Number(m[1]) / (m[2] === "%" ? 100 : 1);
  return oklch(l, Number(m[3]), Number(m[4]), m[5] === undefined ? 1 : Number(m[5]));
}

/** `#rrggbbaa` text of a color. */
export function colorText(color: UiColor): string {
  return `#${color
    .map((v) =>
      Math.round(Math.min(1, Math.max(0, v)) * 255)
        .toString(16)
        .padStart(2, "0"),
    )
    .join("")}`;
}

/** The same color with a different straight alpha. */
export function withAlpha(color: UiColor, alpha: number): UiColor {
  return [color[0], color[1], color[2], alpha];
}

/** `fg` (straight alpha) drawn over `bg` in sRGB-encoded space, as the renderer blends. */
export function composite(fg: UiColor, bg: UiColor): UiColor {
  const a = fg[3];
  const out = a + bg[3] * (1 - a);
  if (out <= 0) return [0, 0, 0, 0];
  const mix = (i: 0 | 1 | 2) => (fg[i] * a + bg[i] * bg[3] * (1 - a)) / out;
  return [mix(0), mix(1), mix(2), out];
}

const luminance = (c: UiColor): number =>
  0.2126 * decode(c[0]) + 0.7152 * decode(c[1]) + 0.0722 * decode(c[2]);

/** WCAG 2 contrast ratio of `fg` composited over the opaque `bg`. */
export function contrastRatio(fg: UiColor, bg: UiColor): number {
  const a = luminance(composite(fg, bg));
  const b = luminance(bg);
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}
