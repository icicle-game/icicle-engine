import type { Optional } from "@icicle-engine/core/protocol-client";
/**
 * Colors as a color picker shows them, straight sRGB from 0 to 1, and as a color field stores
 * them, in its space and maybe premultiplied. Alpha is never converted between spaces.
 */

/** How a color field stores its channels. */
export interface ColorStorage {
  readonly space: "linear" | "srgb";
  readonly premultiplied: boolean;
  /** Stored as RGBA, else as RGB. */
  readonly alpha: boolean;
}

const clamp01 = (c: number) => Math.min(1, Math.max(0, c));

/** One channel by the IEC 61966-2-1 transfer function. */
export const srgbToLinear = (c: number): number =>
  c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
export const linearToSrgb = (c: number): number =>
  c <= 0.0031308 ? c * 12.92 : 1.055 * c ** (1 / 2.4) - 0.055;

/** Straight sRGB RGBA from `#RRGGBB` or `#RRGGBBAA`, the `#` optional; undefined for anything else. */
export function parseHex(text: string): Optional<number[]> {
  const hex = /^#?([0-9a-f]{6}|[0-9a-f]{8})$/i.exec(text.trim())?.[1];
  if (!hex) return undefined;
  const channels = hex.match(/../g)?.map((pair) => Number.parseInt(pair, 16) / 255) ?? [];
  return channels.length === 4 ? channels : [...channels, 1];
}

/** `#RRGGBB`, or with `alpha` `#RRGGBBAA`, of straight sRGB RGBA, clamped to 0 to 1. */
export function formatHex(rgba: readonly number[], alpha: boolean): string {
  const channels = alpha ? rgba.slice(0, 4) : rgba.slice(0, 3);
  return `#${channels
    .map((c) =>
      Math.round(clamp01(c) * 255)
        .toString(16)
        .padStart(2, "0"),
    )
    .join("")
    .toUpperCase()}`;
}

/** RGB from hue in degrees, saturation and value from 0 to 1. */
export function hsvToRgb(h: number, s: number, v: number): [number, number, number] {
  const f = (n: number) => {
    const k = (n + h / 60) % 6;
    return v - v * s * Math.max(0, Math.min(k, 4 - k, 1));
  };
  return [f(5), f(3), f(1)];
}

/** Hue in degrees from 0 below 360, saturation and value; a grey's hue is 0. */
export function rgbToHsv(r: number, g: number, b: number): [number, number, number] {
  const v = Math.max(r, g, b);
  const d = v - Math.min(r, g, b);
  const s = v === 0 ? 0 : d / v;
  if (d === 0) return [0, s, v];
  const h = v === r ? ((g - b) / d + 6) % 6 : v === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return [h * 60, s, v];
}

/** The stored channels as straight sRGB RGBA, clamped to 0 to 1; RGB shows with alpha 1. */
export function shownColor(stored: readonly number[], storage: ColorStorage): number[] {
  const a = storage.alpha ? (stored[3] ?? 1) : 1;
  return [
    ...stored.slice(0, 3).map((c) => {
      const straight = storage.premultiplied && a > 0 ? c / a : c;
      return clamp01(storage.space === "linear" ? linearToSrgb(straight) : straight);
    }),
    clamp01(a),
  ];
}

/** Straight sRGB RGBA as the field stores it. */
export function storedColor(shown: readonly number[], storage: ColorStorage): number[] {
  const a = shown[3] ?? 1;
  const rgb = shown.slice(0, 3).map((c) => {
    const inSpace = storage.space === "linear" ? srgbToLinear(c) : c;
    return storage.premultiplied ? inSpace * a : inSpace;
  });
  return storage.alpha ? [...rgb, a] : rgb;
}
