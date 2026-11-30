import { describe, expect, test } from "vitest";
import { evaluateNumberExpression as evaluate } from "./number-expression.ts";

const value = (source: string, options?: Parameters<typeof evaluate>[1]) => {
  const result = evaluate(source, options);
  if ("error" in result) throw new Error(`${source}: ${result.error} at ${result.at}`);
  return result.value;
};

describe("number expressions", () => {
  test("numbers in plain, leading-dot and exponent forms", () => {
    expect([value("42"), value(".5"), value("1e-3"), value("2.5E2"), value("  7 ")]).toEqual([
      42, 0.5, 0.001, 250, 7,
    ]);
  });

  test("operators bind as in arithmetic: ^ before unary minus before * / % before + -", () => {
    expect(value("1 + 2 * 3")).toBe(7);
    expect(value("(1 + 2) * 3")).toBe(9);
    expect(value("-2^2")).toBe(-4);
    expect(value("2^3^2")).toBe(512);
    expect(value("7 % 4 - 10 / 4")).toBe(0.5);
    expect(value("--3")).toBe(3);
  });

  test("constants pi and tau, and the functions sqrt abs min max round floor ceil", () => {
    expect(value("2*pi")).toBeCloseTo(2 * Math.PI);
    expect(value("tau / 4")).toBeCloseTo(Math.PI / 2);
    expect(value("sqrt(16) + abs(-1) + min(3, 1, 2) + max(4, 5)")).toBe(11);
    expect([value("round(2.5)"), value("floor(-1.5)"), value("ceil(1.2)")]).toEqual([3, -2, 2]);
  });

  test("+=, -=, *= and /= work on the current value", () => {
    expect(value("+= 2", { current: 5 })).toBe(7);
    expect(value("-=1+1", { current: 5 })).toBe(3);
    expect(value("*= 3", { current: 5 })).toBe(15);
    expect(value("/= 2", { current: 5 })).toBe(2.5);
  });

  test("a suffix of the field's dimension converts to the field's unit", () => {
    expect(value("50cm", { unit: "m" })).toBe(0.5);
    expect(value("1 km + 20 mm", { unit: "m" })).toBe(1000.02);
    expect(value("1m", { unit: "m" })).toBe(1);
    expect(value("90°", { unit: "°" })).toBe(90);
    expect(value("pi rad", { unit: "°" })).toBeCloseTo(180);
    expect(value("(1 + 1) deg", { unit: "°" })).toBe(2);
  });

  test("full-width digits and signs read as their ASCII forms", () => {
    expect(value("１２．５ ＋ ３")).toBe(15.5);
    expect(value("4 × 2 − 1")).toBe(7);
  });

  test("an error tells what is wrong and where, counting from 0", () => {
    expect(evaluate("1 + )")).toEqual({ error: "unexpected", token: ")", at: 4 });
    expect(evaluate("2 *")).toEqual({ error: "unexpected-end", at: 3 });
    expect(evaluate("")).toEqual({ error: "unexpected-end", at: 0 });
    expect(evaluate("foo + 1")).toEqual({ error: "unknown-name", token: "foo", at: 0 });
    expect(evaluate("constructor(1)")).toEqual({
      error: "unknown-name",
      token: "constructor",
      at: 0,
    });
    expect(evaluate("3 toString", { unit: "m" })).toEqual({
      error: "unknown-unit",
      token: "toString",
      at: 2,
    });
    expect(evaluate("3 kg", { unit: "m" })).toEqual({ error: "unknown-unit", token: "kg", at: 2 });
    expect(evaluate("3 cm", { unit: "°" })).toEqual({ error: "unknown-unit", token: "cm", at: 2 });
    expect(evaluate("3 cm")).toEqual({ error: "unknown-unit", token: "cm", at: 2 });
    expect(evaluate("1 / 0")).toEqual({ error: "not-finite", at: 0 });
    expect(evaluate("(1")).toEqual({ error: "unexpected-end", at: 2 });
    expect(evaluate("1 2")).toEqual({ error: "unexpected", token: "2", at: 2 });
  });

  test("a relative edit without a current value is an error at the operator", () => {
    expect(evaluate("+= 1")).toEqual({ error: "no-current", at: 0 });
  });
});
