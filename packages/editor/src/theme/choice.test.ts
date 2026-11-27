import type { Optional } from "@icicle-engine/core/protocol-client";
import { expect, test, vi } from "vitest";
import { type UserFileStore, userFiles } from "../user-files.ts";
import { editorTheme } from "./choice.ts";

function setUp(settings?: string) {
  const files: { "settings.toml"?: Optional<string> } = { "settings.toml": settings };
  const store: UserFileStore = {
    load: async (name) => (name === "settings.toml" ? files[name] : undefined),
    async save(_, text) {
      files["settings.toml"] = text;
    },
  };
  const setTheme = vi.fn();
  const doc = document.implementation.createHTMLDocument();
  const theme = editorTheme(doc, userFiles(store, vi.fn()), setTheme);
  return { files, setTheme, doc, theme };
}

test("choosing a theme marks the document, keeps the choice in settings.toml and tells the Shell; following the system unmarks it", async () => {
  const { files, setTheme, doc, theme } = setUp('locale = "zh-CN"\n');
  await theme.choose("light");
  expect(doc.documentElement.dataset.theme).toBe("light");
  expect(files["settings.toml"]).toBe('locale = "zh-CN"\ntheme = "light"\n');
  expect(setTheme).toHaveBeenLastCalledWith("light");
  expect(theme.get()).toBe("light");
  await theme.choose("system");
  expect(doc.documentElement.hasAttribute("data-theme")).toBe(false);
  expect(files["settings.toml"]).toContain('theme = "system"');
  expect(setTheme).toHaveBeenLastCalledWith("system");
  expect(theme.get()).toBe("system");
});

test.each([
  [undefined, "dark"],
  ['theme = "light"\n', "light"],
  ['theme = "system"\n', "system"],
  ['theme = "blue"\n', "dark"],
  ["theme = 1\n", "dark"],
] as const)("settings.toml %j shows the %s theme, writing nothing", async (text, shown) => {
  const { files, setTheme, doc, theme } = setUp(text);
  await theme.load();
  expect(theme.get()).toBe(shown);
  expect(doc.documentElement.dataset.theme).toBe(shown === "system" ? undefined : shown);
  expect(setTheme).toHaveBeenCalledWith(shown);
  expect(files["settings.toml"]).toBe(text);
});
