import { expect, test } from "vitest";
import { arithmetic } from "./arithmetic.ts";

test("a number reads as itself, with a sign, a fraction or an exponent", () => {
  expect(arithmetic("3")).toBe(3);
  expect(arithmetic(" -0.25 ")).toBe(-0.25);
  expect(arithmetic(".5")).toBe(0.5);
  expect(arithmetic("1e3")).toBe(1000);
});

test("+ - * / ( ) work out with the usual precedence", () => {
  expect(arithmetic("1 + 2 * 3")).toBe(7);
  expect(arithmetic("(1 + 2) * 3")).toBe(9);
  expect(arithmetic("10 / 4 - 1")).toBe(1.5);
  expect(arithmetic("-(2 + 3)")).toBe(-5);
  expect(arithmetic("2 - -1")).toBe(3);
  expect(arithmetic("8 / 2 / 2")).toBe(2);
});

test("anything else, or a result that is not finite, is no number", () => {
  for (const text of ["", "abc", "1 +", "(1", "1)", "1,5", "2 ** 3", "1 / 0", "alert(1)"]) {
    expect(arithmetic(text)).toBeUndefined();
  }
});
