import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type AppearanceOptions, createAppearance } from "./appearance.ts";
import { enUS } from "./i18n/en-US/index.ts";
import type { UserPreferenceStore } from "./preferences.ts";

/** An appearance over Theme files in memory, and what it told and wrote. */
function appearanceOver(options: Partial<AppearanceOptions> = {}) {
  const files = new Map<string, string>();
  const toasts: [string, unknown?][] = [];
  const saved: string[] = [];
  const preferences: UserPreferenceStore = {
    readSettings: async () => ({}),
    writeSetting: async () => true,
    writeSettings: async () => true,
    listThemes: async () => [...files].map(([id, text]) => ({ id, path: `${id}.toml`, text })),
    writeTheme: async (id) => `${id}.toml`,
    deleteTheme: async () => {},
  };
  const appearance = createAppearance({
    preferences,
    save: async (_table, key) => {
      saved.push(key);
      return true;
    },
    toast: ({ kind, text, detail }) =>
      toasts.push([`${kind}: ${text(enUS)}`, typeof detail === "function" ? detail(enUS) : detail]),
    changed: () => {},
    ...options,
  });
  return { appearance, files, toasts, saved };
}
const look = (appearance: JsonObject): JsonObject => ({ appearance });
const fjord = `name = "Fjord"
extends = "glacier"

[colors]
"surface.app" = "#ff0000"
`;
const red = { "surface.app": [1, 0, 0, 1] };

test("a stored Theme that is broken starts in Glacier with an error Toast, keeps the preference, and comes back once its file is fixed", async () => {
  const { appearance, files, toasts, saved } = appearanceOver();
  files.set("fjord", 'extends = "glacier"\nmode = ');
  await appearance.load(look({ theme: "fjord" }));
  expect([appearance.theme.id, appearance.current.theme]).toEqual(["glacier", "fjord"]);
  expect(toasts).toEqual([
    [
      "error: “fjord” has 1 error. Fix the theme file to use it.",
      expect.stringMatching(/^The file isn't valid TOML at line 2/),
    ],
  ]);

  files.set("fjord", fjord);
  await appearance.load();
  expect(appearance.theme).toMatchObject({ id: "fjord", name: "Fjord", overrides: red });
  expect(saved).toEqual([]);
});

test("when the Theme in use breaks it keeps its last colors with one Toast, and when its file goes Glacier stands in", async () => {
  const { appearance, files, toasts } = appearanceOver();
  files.set("fjord", fjord);
  await appearance.load(look({ theme: "fjord" }));
  expect(toasts).toEqual([]);

  // Setting a key twice is a TOML syntax error, so the whole file is unusable.
  files.set("fjord", `${fjord}"surface.app" = "#00ff00"\n`);
  await appearance.load();
  await appearance.load();
  expect(appearance.theme).toMatchObject({ id: "fjord", overrides: red });
  expect(toasts.map(([text]) => text)).toEqual([
    "error: “fjord” has 1 error. Keeping its last colors until the theme file is fixed.",
  ]);

  files.delete("fjord");
  await appearance.load();
  expect([appearance.theme.id, appearance.current.theme]).toEqual(["glacier", "fjord"]);
});

test("an edit to a Theme that is missing keeps the Theme shown with a Toast, and uses it once its file appears", async () => {
  const { appearance, files, toasts } = appearanceOver();
  await appearance.load(look({ theme: "basalt" }));
  await appearance.load(look({ theme: "fjord" }));
  expect(appearance.theme.id).toBe("basalt");
  expect(toasts.map(([text]) => text)).toEqual([
    "error: Theme “fjord” isn't available. Check its file name in the themes folder.",
  ]);

  files.set("fjord", fjord);
  await appearance.load();
  expect(appearance.theme.id).toBe("fjord");
  expect(toasts).toHaveLength(1);
});

test("the stored values that are unknown or out of range leave the defaults", async () => {
  const { appearance, saved } = appearanceOver();
  await appearance.load(look({ theme: "neon", density: "roomy", uiScale: 9, reduceMotion: "yes" }));
  expect(appearance.theme.id).toBe("glacier");
  expect(appearance.current).toMatchObject({
    density: "default",
    uiScale: 1,
    reduceMotion: false,
  });
  expect(saved).toEqual([]);
});

test("the session's overrides and locale stand over the stored appearance until an edit of it changes them", async () => {
  const { appearance } = appearanceOver({ overrides: { density: "compact" }, locale: "en-XA" });
  const stored = look({ density: "default", uiScale: 1.5, language: "zh-CN" });
  await appearance.load(stored);
  expect(appearance.current).toMatchObject({ density: "compact", uiScale: 1.5 });
  expect(appearance.locale).toBe("en-XA");
  // Nothing of it changed.
  await appearance.load(stored);
  expect([appearance.current.density, appearance.locale]).toEqual(["compact", "en-XA"]);
  await appearance.load(look({ uiScale: 1.5, language: "en-US" }));
  expect([appearance.current.density, appearance.locale]).toEqual(["default", "en-US"]);
});
