import { expect, test } from "vitest";
import { formatters } from "./format.ts";

test("formatters pick plural forms, join lists and show units by their locale's rules", () => {
  const { number, list, plural, unit } = formatters("en-US");
  expect(number(16.6667, { maximumFractionDigits: 2 })).toBe("16.67");
  expect(plural(1, { one: "# entity", other: "# entities" })).toBe("1 entity");
  expect(plural(1200, { one: "# entity", other: "# entities" })).toBe("1,200 entities");
  expect(list(["Mesh", "Light", "Camera"])).toBe("Mesh, Light, and Camera");
  expect(unit(3, "millisecond")).toBe("3 ms");
  expect(formatters("de-DE").plural(1200, { one: "# Entity", other: "# Entities" })).toBe(
    "1.200 Entities",
  );
});

test("formatters for the same locale and options are made once", () => {
  expect(formatters("en-US")).toBe(formatters("en-US"));
});
