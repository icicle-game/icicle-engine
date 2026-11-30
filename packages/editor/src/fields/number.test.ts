import { InputModifier } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  editText,
  formatNumber,
  modifierFactor,
  scrubSpeed,
  scrubValue,
  stepValue,
  typedValue,
} from "./number.ts";

describe("scrub speed per logical pixel", () => {
  test("a soft range crosses its span over one field width, at least 120 px", () => {
    expect(scrubSpeed({ softMin: 0, softMax: 1 }, 200, 0)).toBe(1 / 200);
    expect(scrubSpeed({ softMin: 0, softMax: 360 }, 60, 0)).toBe(3);
  });

  test("a step without a range moves a step a pixel; an angle 1°; an integer a quarter", () => {
    expect(scrubSpeed({ step: 0.5 }, 100, 0)).toBe(0.5);
    expect(scrubSpeed({ unit: "°" }, 100, 30)).toBe(1);
    expect(scrubSpeed({ integer: true }, 100, 30)).toBe(0.25);
  });

  test("other floats move a hundredth of the start value, at least 0.01", () => {
    expect(scrubSpeed({}, 100, 0.2)).toBe(0.01);
    expect(scrubSpeed({}, 100, -250)).toBe(2.5);
  });

  test("Shift multiplies by 10 and Ctrl by 0.1", () => {
    expect(modifierFactor(0)).toBe(1);
    expect(modifierFactor(InputModifier.Shift)).toBe(10);
    expect(modifierFactor(InputModifier.Control)).toBe(0.1);
  });
});

describe("scrubbed values", () => {
  test("round to the precision the speed shows and drop float noise", () => {
    // 0.01 a pixel: two decimals.
    expect(scrubValue({}, 1, 0.123456, 0.01)).toBe(1.12);
    // 0.001 a pixel (Ctrl): three decimals.
    expect(scrubValue({}, 1, 0.123456, 0.001)).toBe(1.123);
    expect(scrubValue({}, 0.1, 0.2, 0.01)).toBe(0.3);
  });

  test("snap to the step, keep integers whole, and stop at the soft then hard range", () => {
    expect(scrubValue({ step: 0.25 }, 0, 0.6, 0.25)).toBe(0.5);
    expect(scrubValue({ integer: true }, 3, 1.4, 0.25)).toBe(4);
    expect(scrubValue({ softMin: 0, softMax: 1 }, 0.9, 0.5, 0.01)).toBe(1);
    expect(scrubValue({ min: 0, softMin: -5, softMax: 5 }, 1, -3, 0.01)).toBe(0);
  });

  test("a typed value is the shortest number that is the same 32-bit float, so a file gets 0.53", () => {
    expect(typedValue({}, 0.53)).toBe(0.53);
    expect(typedValue({}, 0.1 + 0.2)).toBe(0.3);
    expect(typedValue({}, 16777217)).toBe(16777216);
    expect(typedValue({ max: 1 }, 2)).toBe(1);
    expect(typedValue({ integer: true }, 2.6)).toBe(3);
  });

  test("Up and Down step by the speed with modifiers, rounded the same way, inside the hard range", () => {
    expect(stepValue({}, 1, 1, 0)).toBe(1.01);
    expect(stepValue({}, 1, -1, InputModifier.Shift)).toBe(0.9);
    expect(stepValue({ integer: true, max: 3 }, 3, 1, 0)).toBe(3);
  });
});

describe("number text", () => {
  test("shows at most 3 decimals, at least 1 for floats, none for integers", () => {
    expect(formatNumber(1, {})).toBe("1.0");
    expect(formatNumber(0.25, {})).toBe("0.25");
    expect(formatNumber(12.375, {})).toBe("12.375");
    expect(formatNumber(Math.fround(0.1), {})).toBe("0.1");
    expect(formatNumber(1.23456, {})).toBe("1.235");
    expect(formatNumber(-0, {})).toBe("0.0");
    expect(formatNumber(1234567.5, {})).toBe("1234567.5");
    expect(formatNumber(7, { integer: true })).toBe("7");
  });

  test("editing shows the shortest text that reads back to the same 32-bit float", () => {
    expect(editText(Math.fround(0.1), {})).toBe("0.1");
    expect(editText(Math.fround(1.2345678), {})).toBe("1.2345678");
    expect(editText(Math.fround(16777217), {})).toBe("16777216");
    expect(editText(3, { integer: true })).toBe("3");
  });
});
