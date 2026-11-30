import type { JsonObject, JsonValue, Optional } from "@icicle-engine/core";
import { DEFAULT_THEME_ID, type Density, THEME_ID, type UserThemeFile } from "@icicle-engine/ui";
import { LOCALES, type Locale } from "./i18n/locale.ts";

/**
 * A preference file: `settings.toml`, `keymap.toml`, `history.toml`, `layouts.toml` or
 * `recent.toml`.
 */
export type PreferenceFile = "settings" | "keymap" | "history" | "layouts" | "recent";

/**
 * The user's Editor preferences: `settings.toml`, `keymap.toml`, `history.toml`, `recent.toml`
 * and the Theme files of the user config directory.
 */
export interface UserPreferenceStore {
  /** The file's plain values, `settings.toml` by default; empty when it is missing or does not parse. */
  readSettings(file?: PreferenceFile): Promise<JsonObject>;
  /**
   * Rereads the file, `settings.toml` by default, sets `[table].key`, or removes it for nothing,
   * and writes it back; false when it cannot write.
   */
  writeSetting(
    table: string,
    key: string,
    value: Optional<JsonValue>,
    file?: PreferenceFile,
  ): Promise<boolean>;
  /** Writes the file whole as `doc`; false when it cannot. */
  writeSettings(doc: JsonObject, file: PreferenceFile): Promise<boolean>;
  /** The user's Theme files, by id. */
  listThemes(): Promise<readonly UserThemeFile[]>;
  /** Writes the Theme file of `id` whole and answers its path. */
  writeTheme(id: string, text: string): Promise<string>;
  deleteTheme(id: string): Promise<void>;
  /**
   * Calls `listener` when the settings, the Keymap or a Theme file change other than by `writeSetting`;
   * returns the unwatch.
   */
  watch?(listener: () => void): () => void;
}

/** The `[appearance]` table of `settings.toml`. */
export interface Appearance {
  /** `system`, or a locale; en-XA only as its exact tag. */
  readonly language: "system" | Locale;
  /** A Theme id. */
  readonly theme: string;
  readonly density: Density;
  readonly uiScale: number;
  readonly reduceMotion: boolean;
}

export const DENSITIES: readonly Density[] = ["default", "compact"];
export const UI_SCALES: readonly number[] = [0.75, 1, 1.25, 1.5, 1.75, 2];

export const defaultAppearance: Appearance = {
  language: "system",
  theme: DEFAULT_THEME_ID,
  density: "default",
  uiScale: 1,
  reduceMotion: false,
};

/** The `[appearance]` table of the settings as written; empty when there is none. */
export function appearanceTable(settings: JsonObject): JsonObject {
  const table = settings.appearance;
  return typeof table === "object" && table !== null && !Array.isArray(table)
    ? (table as JsonObject)
    : {};
}

/** The valid entries of a stored `[appearance]` table; a wrong one is left to the default. */
export function storedAppearance(settings: JsonObject): Partial<Appearance> {
  const { language, theme, density, uiScale, reduceMotion } = appearanceTable(settings);
  return {
    ...((language === "system" || LOCALES.includes(language as Locale)) && {
      language: language as Appearance["language"],
    }),
    ...(typeof theme === "string" && THEME_ID.test(theme) && { theme }),
    ...(DENSITIES.includes(density as Density) && { density: density as Density }),
    ...(UI_SCALES.includes(uiScale as number) && { uiScale: uiScale as number }),
    ...(typeof reduceMotion === "boolean" && { reduceMotion }),
  };
}
