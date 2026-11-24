import { createMemo, createRoot } from "solid-js";
import { afterEach, expect, test } from "vitest";
import type { Messages } from "./en-US/index.ts";
import { fmt, locale, m, matchLocale, parseLanguagePreference, setLocale } from "./i18n.ts";
import { pseudoLocalize } from "./pseudo.ts";

afterEach(async () => {
  await setLocale("en-US");
});

test("messages take typed parameters and format numbers in the catalog's locale", () => {
  expect(m().inspector.removeComponent({ component: "fixture.Spin" })).toBe("Remove fixture.Spin");
  expect(m().inspector.timeOfDuration({ time: 0, duration: 2 })).toBe("0.00 s / 2.00 s");
  expect(m().inspector.timeValue({ seconds: 1.5 })).toBe("1.50 seconds");
});

test("once setLocale resolves, messages and the memos reading them are in the new locale", async () => {
  let runs = 0;
  const title = createRoot(() =>
    createMemo(() => {
      runs++;
      return m().tree.title;
    }),
  );
  expect(title()).toBe("Entities");

  await setLocale("en-XA");
  expect(locale()).toBe("en-XA");
  expect(m().tree.title).toMatch(/^\[Éñţîţîéš [一二三四五六七八九十]+\]$/);
  expect(title()).toMatch(/^\[Éñţîţîéš [一二三四五六七八九十]+\]$/);
  expect(runs).toBe(2);
});

test("the pseudo locale accents, lengthens and brackets messages, and keeps their parameters", async () => {
  await setLocale("en-XA");
  expect(m().inspector.removeComponent({ component: "fixture.Spin" })).toMatch(
    /^\[Ŕéɱöṽé fixture\.Spin [一二三四五六七八九十]+\]$/,
  );
  // Numbers outside messages format as in en-US.
  expect(fmt().number(1200.5)).toBe("1,200.5");
});

test("the pseudo locale pads with Han characters, and accents only the text parts of rich text", () => {
  const catalog = pseudoLocalize({
    title: "Entities",
    rich: ["Press ", { key: "Ctrl" }, " now"],
  });
  expect(catalog.title).toBe("[Éñţîţîéš 一二三四]");
  expect(catalog.rich).toEqual(["[", "Ƥŕéšš ", { key: "Ctrl" }, " ñöŵ", " 一二三]"]);
});

test("a later locale switch wins over an earlier one still loading", async () => {
  const first = setLocale("en-XA");
  const second = setLocale("en-US");
  await Promise.all([first, second]);
  expect(locale()).toBe("en-US");
  expect(m().tree.title).toBe("Entities");
});

test("matchLocale takes the first tag shipped, or else the first whose language is", () => {
  expect(matchLocale([null, "EN-us"])).toBe("en-US");
  expect(matchLocale([undefined, "fr-FR", "en-GB"])).toBe("en-US");
  expect(matchLocale(["en-XA", "en-US"])).toBe("en-XA");
  expect(matchLocale(["de-DE"])).toBe("en-US");
  expect(matchLocale([])).toBe("en-US");
});

test("matchLocale matches Chinese by script: Simplified tags to zh-CN, Traditional ones skipped", () => {
  for (const tag of ["zh", "zh-SG", "zh-Hans", "zh-CN"]) expect(matchLocale([tag])).toBe("zh-CN");
  for (const tag of ["zh-TW", "zh-HK", "zh-Hant"]) expect(matchLocale([tag])).toBe("en-US");
  expect(matchLocale(["zh-TW", "zh-CN"])).toBe("zh-CN");
  expect(matchLocale(["not a tag", "zh"])).toBe("zh-CN");
  expect(matchLocale(["en-GB"])).toBe("en-US");
});

test("in zh-CN messages, units and plurals are Chinese", async () => {
  await setLocale("zh-CN");
  expect(m().tree.title).toBe("实体");
  expect(fmt().unit(3.5, "millisecond")).toBe("3.5毫秒");
  expect(m().console.counts({ errors: 2, warnings: 1 })).toBe("2 个错误、1 个警告。显示控制台");
});

test("a stored language preference reads back as a shipped real locale, or else as the system's", () => {
  expect(parseLanguagePreference("zh-CN")).toBe("zh-CN");
  expect(parseLanguagePreference("en-US")).toBe("en-US");
  for (const value of ["system", "en-XA", "fr", undefined, 3]) {
    expect(parseLanguagePreference(value)).toBe("system");
  }
});

test("the pseudo locale is matched only by its exact tag", () => {
  expect(matchLocale(["en-xa"])).toBe("en-XA");
  expect(matchLocale(["en-XB"])).toBe("en-US");
});

// Each @ts-expect-error below fails `pnpm typecheck` if the line ever compiles.
test("keys, parameters and catalog shape are checked by tsc", () => {
  const check = () => {
    // @ts-expect-error an unknown key
    m().tree.titel;
    // @ts-expect-error a missing parameter
    m().inspector.removeComponent({});
    // @ts-expect-error a parameter of the wrong type
    m().inspector.timeValue({ seconds: "3" });
    // @ts-expect-error a catalog missing a message
    const partial: Messages["tree"] = { title: "Entitäten" };
    // @ts-expect-error a translation reading a parameter the message does not pass
    const wrong: Messages["inspector"]["removeComponent"] = (p: { name: string }) => p.name;
    return [partial, wrong];
  };
  expect(check).toBeTypeOf("function");
});
