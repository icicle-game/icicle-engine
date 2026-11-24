import { expect, test } from "vitest";
import {
  formatHex,
  hsvToRgb,
  linearToSrgb,
  parseHex,
  rgbToHsv,
  shownColor,
  srgbToLinear,
  storedColor,
} from "./color.ts";

test("sRGB and linear channels convert both ways within 1e-6", () => {
  // Known points of the IEC 61966-2-1 curve: the linear segment, and mid-grey.
  expect(srgbToLinear(0.04045)).toBeCloseTo(0.04045 / 12.92, 9);
  expect(srgbToLinear(0.5)).toBeCloseTo(0.214041, 6);
  expect(linearToSrgb(0.214041)).toBeCloseTo(0.5, 6);
  for (let i = 0; i <= 100; i++) {
    const c = i / 100;
    expect(Math.abs(linearToSrgb(srgbToLinear(c)) - c)).toBeLessThan(1e-6);
    expect(Math.abs(srgbToLinear(linearToSrgb(c)) - c)).toBeLessThan(1e-6);
  }
});

test("hex reads and writes 6 and 8 digits, and rejects anything else", () => {
  expect(parseHex("#FF8000")).toEqual([1, 128 / 255, 0, 1]);
  expect(parseHex("ff800040")).toEqual([1, 128 / 255, 0, 64 / 255]);
  expect(parseHex("#ff80")).toBeUndefined();
  expect(parseHex("#gg8000")).toBeUndefined();
  expect(formatHex([1, 128 / 255, 0, 64 / 255], false)).toBe("#FF8000");
  expect(formatHex([1, 128 / 255, 0, 64 / 255], true)).toBe("#FF800040");
  // Out of range shows clamped.
  expect(formatHex([2, -1, 0.5, 1], false)).toBe("#FF0080");
});

test("HSV and RGB convert both ways", () => {
  expect(hsvToRgb(0, 1, 1)).toEqual([1, 0, 0]);
  expect(hsvToRgb(120, 1, 1)).toEqual([0, 1, 0]);
  expect(hsvToRgb(240, 0.5, 0.5)).toEqual([0.25, 0.25, 0.5]);
  expect(rgbToHsv(0.25, 0.25, 0.5)).toEqual([240, 0.5, 0.5]);
  expect(rgbToHsv(1, 1, 0)).toEqual([60, 1, 1]);
  // Grey has no hue.
  expect(rgbToHsv(0.5, 0.5, 0.5)).toEqual([0, 0, 0.5]);
  for (const [h, s, v] of [
    [10, 0.3, 0.8],
    [200, 0.9, 0.2],
    [330, 1, 1],
  ] as const) {
    const back = rgbToHsv(...hsvToRgb(h, s, v));
    expect(back[0]).toBeCloseTo(h, 9);
    expect(back[1]).toBeCloseTo(s, 9);
    expect(back[2]).toBeCloseTo(v, 9);
  }
});

const premultipliedLinear = { space: "linear", premultiplied: true, alpha: true } as const;

test("a premultiplied linear color shows straight in sRGB, and is stored back premultiplied", () => {
  // Linear 0.214041 is sRGB 0.5; premultiplied by a half.
  const shown = shownColor([0.107021, 0, 0.5, 0.5], premultipliedLinear);
  expect(shown[0]).toBeCloseTo(0.5, 5);
  expect(shown[1]).toBe(0);
  expect(shown[2]).toBeCloseTo(1, 5);
  expect(shown[3]).toBe(0.5);
  const stored = storedColor([0.5, 0, 1, 0.5], premultipliedLinear);
  expect(stored[0]).toBeCloseTo(0.107021, 6);
  expect(stored[1]).toBe(0);
  expect(stored[2]).toBeCloseTo(0.5, 9);
  expect(stored[3]).toBe(0.5);
});

test("a fully transparent premultiplied color is not divided by its alpha", () => {
  expect(shownColor([0, 0, 0, 0], premultipliedLinear)).toEqual([0, 0, 0, 0]);
  expect(storedColor([1, 1, 1, 0], premultipliedLinear)).toEqual([0, 0, 0, 0]);
});

test("an sRGB color is shown as stored; an RGB one gets alpha 1 and is stored with three channels", () => {
  const srgb = { space: "srgb", premultiplied: false, alpha: false } as const;
  expect(shownColor([0.2, 0.4, 0.6], srgb)).toEqual([0.2, 0.4, 0.6, 1]);
  expect(storedColor([0.2, 0.4, 0.6, 1], srgb)).toEqual([0.2, 0.4, 0.6]);
});

test("channels brighter than 1 show clamped", () => {
  const linear = { space: "linear", premultiplied: false, alpha: true } as const;
  expect(shownColor([4, 0, 0, 1], linear)).toEqual([1, 0, 0, 1]);
});
