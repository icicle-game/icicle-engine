import { expect, test } from "vitest";
import { catalog, matchLocale } from "./locale.ts";

test("an exact tag matches regardless of case, and only an exact tag picks the pseudo-locale", () => {
  expect(matchLocale(["en-US"])).toBe("en-US");
  expect(matchLocale(["EN-xa"])).toBe("en-XA");
  expect(matchLocale(["en-XB"])).toBe("en-US");
});

test("any English matches en-US by language and script", () => {
  expect(matchLocale(["en"])).toBe("en-US");
  expect(matchLocale(["en-GB"])).toBe("en-US");
  expect(matchLocale(["en-Latn-AU"])).toBe("en-US");
});

test("Simplified Chinese by language and script matches zh-CN, while a Traditional Chinese tag is skipped", () => {
  expect(matchLocale(["zh"])).toBe("zh-CN");
  expect(matchLocale(["zh-SG"])).toBe("zh-CN");
  expect(matchLocale(["zh-Hans-HK"])).toBe("zh-CN");
  expect(matchLocale(["ZH-cn"])).toBe("zh-CN");
  expect(matchLocale(["zh-TW", "en-GB"])).toBe("en-US");
  expect(matchLocale(["zh-HK", "zh"])).toBe("zh-CN");
});

test("tags are tried in order, a tag in another script or a malformed tag is skipped, and nothing matched is en-US", () => {
  expect(matchLocale(["fr-FR", "en-XA"])).toBe("en-XA");
  expect(matchLocale(["en-Cyrl", "en-XA"])).toBe("en-XA");
  expect(matchLocale(["not a tag", "en-XA"])).toBe("en-XA");
  expect(matchLocale(["fr-FR", "de"])).toBe("en-US");
  expect(matchLocale([])).toBe("en-US");
});

test("each locale has its catalog, the pseudo-locale's being the en-US one pseudo-localized", () => {
  expect(catalog("en-US").commands.entityCreateEmpty).toBe("Create Empty Entity");
  expect(catalog("zh-CN").commands.entityCreateEmpty).not.toBe("Create Empty Entity");
  expect(catalog("en-XA").commands.entityCreateEmpty).toMatch(/^［[^a-z]+汉+］$/);
});
