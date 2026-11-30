import { expect, test } from "vitest";
import { formatters } from "./format.ts";

const f = formatters("en-US");

test("integers are grouped by thousands and decimals keep a fixed number of digits", () => {
  expect(f.integer(1204)).toBe("1,204");
  expect(f.integer(7.6)).toBe("8");
  expect(f.decimal(16.64, 1)).toBe("16.6");
  expect(f.decimal(2, 2)).toBe("2.00");
  expect(f.decimal(12345.678, 1)).toBe("12,345.7");
});

test("percent is a whole percentage of a ratio", () => {
  expect(f.percent(0.666)).toBe("67%");
  expect(f.percent(1.25)).toBe("125%");
});

test("a quantity is the number, a space and the unit symbol, except for degrees and percent", () => {
  expect(f.quantity(16.62, "ms", 1)).toBe("16.6 ms");
  expect(f.quantity(60, "fps")).toBe("60 fps");
  expect(f.quantity(1500, "m")).toBe("1,500 m");
  expect(f.quantity(2.5, "MB", 1)).toBe("2.5 MB");
  expect(f.quantity(90, "°")).toBe("90°");
  expect(f.quantity(50, "%")).toBe("50%");
});

test("plural picks the locale's CLDR category and writes the count for #", () => {
  const forms = { one: "# asset selected", other: "# assets selected" };
  expect(f.plural(1, forms)).toBe("1 asset selected");
  expect(f.plural(0, forms)).toBe("0 assets selected");
  expect(f.plural(1204, forms)).toBe("1,204 assets selected");
  expect(f.plural(1, { other: "# items" })).toBe("1 items");
});

test("the Play clock reads mm:ss.t and never shows a tenth not yet reached", () => {
  expect(f.clock(12.4)).toBe("00:12.4");
  expect(f.clock(2.3)).toBe("00:02.3");
  expect(f.clock(0.09)).toBe("00:00.0");
  expect(f.clock(754.99)).toBe("12:34.9");
});

test("a time within seven days reads as a short relative time, an older one as a medium date", () => {
  const now = Date.UTC(2026, 10, 29, 12);
  const hours = (h: number) => now - h * 3_600_000;
  expect(f.ago(hours(2), now)).toBe("2h ago");
  expect(f.ago(hours(72), now)).toBe("3d ago");
  expect(f.ago(now - 5 * 60_000, now)).toBe("5m ago");
  expect(f.ago(now - 5_000, now)).toBe("1m ago");
  expect(f.ago(Date.UTC(2026, 10, 12, 12), now)).toBe("Nov 12, 2026");
  const zh = formatters("zh-CN");
  expect(zh.ago(hours(2), now)).toBe("2小时前");
  expect(zh.ago(Date.UTC(2026, 10, 12, 12), now)).toBe("2026年11月12日");
});
