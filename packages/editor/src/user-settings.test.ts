import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import { parse } from "smol-toml";
import { afterEach, expect, test, vi } from "vitest";
import { locale, setLocale } from "./i18n/i18n.ts";
import { defaultSnap } from "./snap.ts";
import { type UserFileName, type UserFileStore, userFiles } from "./user-files.ts";
import { createUserSettings, type Theme } from "./user-settings.ts";

afterEach(async () => {
  await setLocale("en-US");
});

function setUp(
  initial?: Optional<string>,
  options: {
    systemLocales?: readonly string[];
    localeOverride?: Optional<Nullable<string>>;
    asyncIo?: boolean;
    loadError?: Optional<Error>;
    saveError?: Optional<Error>;
  } = {},
) {
  const files: Partial<Record<UserFileName, string>> =
    initial === undefined ? {} : { "settings.toml": initial };
  const tick = () => new Promise((resolve) => setTimeout(resolve));
  const load = vi.fn(async (name: UserFileName) => {
    if (options.asyncIo) await tick();
    if (options.loadError) throw options.loadError;
    return files[name];
  });
  const save = vi.fn(async (name: UserFileName, text: string) => {
    if (options.asyncIo) await tick();
    if (options.saveError) throw options.saveError;
    files[name] = text;
  });
  const store: UserFileStore = { load, save };
  const messages: string[] = [];
  const report = vi.fn((e: Error) => {
    messages.push(e.message);
  });
  const setTheme = vi.fn<(theme: Theme) => void>();
  const doc = document.implementation.createHTMLDocument();
  const prefs = userFiles(store, report);
  const settings = createUserSettings(prefs, {
    doc,
    setTheme,
    systemLocales: options.systemLocales,
    localeOverride: options.localeOverride,
  });
  return { files, load, save, messages, report, setTheme, doc, prefs, settings };
}

test("load reads settings.toml once and hydrates language, theme, and viewport without writing back", async () => {
  const text = [
    'locale = "zh-CN"',
    'theme = "light"',
    "[viewport]",
    "grid = false",
    "[viewport.snap]",
    "enabled = true",
    "translate = 0.5",
    "rotate = 7",
    "scale = 0.25",
  ].join("\n");
  const { files, load, save, report, setTheme, doc, settings } = setUp(text, {
    systemLocales: ["en-US"],
  });

  await settings.load();

  expect(load).toHaveBeenCalledTimes(1);
  expect(load).toHaveBeenCalledWith("settings.toml");
  expect(save).not.toHaveBeenCalled();
  expect(report).not.toHaveBeenCalled();
  expect(files["settings.toml"]).toBe(text);

  expect(settings.language()).toBe("zh-CN");
  expect(locale()).toBe("zh-CN");
  expect(settings.theme()).toBe("light");
  expect(doc.documentElement.dataset.theme).toBe("light");
  expect(setTheme).toHaveBeenCalledTimes(1);
  expect(setTheme).toHaveBeenCalledWith("light");
  expect(settings.viewport.grid()).toBe(false);
  expect(settings.viewport.snap()).toBe(true);
  expect(settings.viewport.steps()).toEqual({ translate: 0.5, rotate: 7, scale: 0.25 });
});

test("localeOverride takes precedence over saved locale and systemLocales while keeping the saved preference", async () => {
  const { settings } = setUp('locale = "zh-CN"\n', {
    systemLocales: ["en-US"],
    localeOverride: "en-XA",
  });

  await settings.load();

  expect(locale()).toBe("en-XA");
  expect(settings.language()).toBe("zh-CN");
});

test.each([
  [undefined, "dark"],
  ['theme = "light"\n', "light"],
  ['theme = "system"\n', "system"],
  ['theme = "blue"\n', "dark"],
  ["theme = 1\n", "dark"],
] as const)("settings.toml %j shows the %s theme and writes nothing", async (text, shown) => {
  const { files, load, save, report, setTheme, doc, settings } = setUp(text);

  await settings.load();

  expect(load).toHaveBeenCalledTimes(1);
  expect(save).not.toHaveBeenCalled();
  expect(report).not.toHaveBeenCalled();
  expect(settings.theme()).toBe(shown);
  expect(doc.documentElement.dataset.theme).toBe(shown === "system" ? undefined : shown);
  expect(setTheme).toHaveBeenCalledWith(shown);
  expect(files["settings.toml"]).toBe(text);
});

test("invalid individual fields fall back to defaults without reporting or writing", async () => {
  const text = [
    'locale = "en-XA"',
    'theme = "sepia"',
    "[viewport]",
    'grid = "yes"',
    "[viewport.snap]",
    "enabled = 1",
    "translate = 0",
    "rotate = -5",
    'scale = "big"',
  ].join("\n");
  const { save, report, settings } = setUp(text, { systemLocales: ["en-US"] });

  await settings.load();

  expect(save).not.toHaveBeenCalled();
  expect(report).not.toHaveBeenCalled();
  expect(settings.language()).toBe("system");
  expect(locale()).toBe("en-US");
  expect(settings.theme()).toBe("dark");
  expect(settings.viewport.grid()).toBe(true);
  expect(settings.viewport.snap()).toBe(false);
  expect(settings.viewport.steps()).toEqual(defaultSnap);
});

test("corrupt settings.toml reads once, activates the resolved locale before reporting, reports once, and is never overwritten", async () => {
  const text = 'theme = "light"\nbroken = [\n';
  const { files, load, save, messages, report, doc, setTheme, settings } = setUp(text, {
    systemLocales: ["zh-CN"],
  });

  await settings.load();

  expect(load).toHaveBeenCalledTimes(1);
  expect(locale()).toBe("zh-CN");
  expect(report).toHaveBeenCalledTimes(1);
  expect(messages[0]).toMatch(/^settings\.toml 无法读取（3:1 .+）。/);
  expect(settings.language()).toBe("system");
  expect(settings.theme()).toBe("dark");
  expect(doc.documentElement.dataset.theme).toBe("dark");
  expect(setTheme).toHaveBeenCalledWith("dark");
  expect(settings.viewport.grid()).toBe(true);
  expect(settings.viewport.snap()).toBe(false);
  expect(settings.viewport.steps()).toEqual(defaultSnap);

  await settings.setTheme("light");
  expect(save).not.toHaveBeenCalled();
  expect(files["settings.toml"]).toBe(text);
});

test("a store read failure sets the resolved locale first and reports once", async () => {
  const { load, messages, report, settings } = setUp(undefined, {
    localeOverride: "zh-CN",
    loadError: new Error("500 Internal Server Error"),
  });

  await settings.load();

  expect(load).toHaveBeenCalledTimes(1);
  expect(locale()).toBe("zh-CN");
  expect(report).toHaveBeenCalledTimes(1);
  expect(messages[0]).toBe(
    "settings.toml 无法读取（500 Internal Server Error）。修复之前，对它的更改不会被保存。",
  );
});

test("choosing theme, language, and viewport updates state, side effects, and settings.toml while preserving unknown keys", async () => {
  const { files, setTheme, doc, settings } = setUp(
    ['other = "kept"', "[viewport.snap]", 'later = "kept"'].join("\n"),
    { systemLocales: ["zh-TW", "en-US"] },
  );
  await settings.load();

  await settings.setTheme("light");
  expect(settings.theme()).toBe("light");
  expect(doc.documentElement.dataset.theme).toBe("light");
  expect(setTheme).toHaveBeenLastCalledWith("light");

  await settings.setTheme("system");
  expect(settings.theme()).toBe("system");
  expect(doc.documentElement.hasAttribute("data-theme")).toBe(false);
  expect(setTheme).toHaveBeenLastCalledWith("system");

  await settings.setLanguage("zh-CN");
  expect(settings.language()).toBe("zh-CN");
  expect(locale()).toBe("zh-CN");

  await settings.setLanguage("system");
  expect(settings.language()).toBe("system");
  expect(locale()).toBe("en-US");

  await settings.viewport.set({ grid: false, snap: true, steps: { rotate: 30 } });
  expect(settings.viewport.grid()).toBe(false);
  expect(settings.viewport.snap()).toBe(true);
  expect(settings.viewport.steps()).toEqual({ translate: 1, rotate: 30, scale: 0.1 });

  expect(parse(files["settings.toml"] ?? "")).toEqual({
    other: "kept",
    theme: "system",
    locale: "system",
    viewport: {
      grid: false,
      snap: { enabled: true, rotate: 30, later: "kept" },
    },
  });
});

test("concurrent and interleaved writes across language, theme, and viewport do not overwrite each other", async () => {
  const { files, settings } = setUp('other = "kept"\n', {
    systemLocales: ["en-US"],
    asyncIo: true,
  });
  await settings.load();

  await Promise.all([
    settings.setLanguage("zh-CN"),
    settings.setTheme("light"),
    settings.viewport.set({ grid: false }),
    settings.viewport.set({ snap: true, steps: { translate: 0.5 } }),
  ]);

  expect(parse(files["settings.toml"] ?? "")).toEqual({
    other: "kept",
    locale: "zh-CN",
    theme: "light",
    viewport: {
      grid: false,
      snap: { enabled: true, translate: 0.5 },
    },
  });

  await Promise.all([
    settings.viewport.set({ steps: { rotate: 45 } }),
    settings.setTheme("dark"),
    settings.setLanguage("en-US"),
    settings.viewport.set({ grid: true }),
  ]);

  expect(parse(files["settings.toml"] ?? "")).toEqual({
    other: "kept",
    locale: "en-US",
    theme: "dark",
    viewport: {
      grid: true,
      snap: { enabled: true, translate: 0.5, rotate: 45 },
    },
  });
});

test("a save failure when changing language reports the error while keeping the chosen language in the UI", async () => {
  const { messages, report, settings } = setUp('locale = "en-US"\n', {
    systemLocales: ["en-US"],
    saveError: new Error("disk full"),
  });
  await settings.load();

  await settings.setLanguage("zh-CN");

  expect(locale()).toBe("zh-CN");
  expect(settings.language()).toBe("zh-CN");
  expect(report).toHaveBeenCalledTimes(1);
  expect(messages[0]).toBe("保存 settings.toml 失败：disk full");
});
