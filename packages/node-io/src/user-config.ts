import { mkdirSync, watch } from "node:fs";
import { readdir, readFile, rm } from "node:fs/promises";
import { homedir } from "node:os";
import { join } from "node:path";
import {
  type JsonObject,
  type JsonValue,
  type Nullable,
  type Optional,
  parseToml,
  tomlText,
} from "@icicle-engine/core";
import { isWriteTemp, writeWhole } from "./fs.ts";

/**
 * The user's Icicle config directory: `ICICLE_CONFIG_DIR`, else `icicle` in the OS user config
 * directory (`$XDG_CONFIG_HOME` or `~/.config` on Linux, `%APPDATA%` on Windows,
 * `~/Library/Application Support` on macOS).
 */
export function userConfigDir(
  env: Readonly<Record<string, Optional<string>>> = process.env,
  platform: NodeJS.Platform = process.platform,
  home: string = homedir(),
): string {
  if (env.ICICLE_CONFIG_DIR) return env.ICICLE_CONFIG_DIR;
  if (platform === "win32") return join(env.APPDATA ?? join(home, "AppData", "Roaming"), "icicle");
  if (platform === "darwin") return join(home, "Library", "Application Support", "icicle");
  return join(env.XDG_CONFIG_HOME || join(home, ".config"), "icicle");
}

/**
 * The system's languages as language tags, most preferred first: `LANGUAGE` (a colon-separated
 * list), `LC_ALL`, `LC_MESSAGES` and `LANG` without their `.UTF-8` and `@…` suffixes, the C and
 * POSIX locales left out, then the runtime's own locale, which is the one Windows and macOS give.
 */
export function systemLanguages(
  env: Readonly<Record<string, Optional<string>>> = process.env,
): string[] {
  const posix = [...(env.LANGUAGE ?? "").split(":"), env.LC_ALL, env.LC_MESSAGES, env.LANG]
    .map((value) => (value ?? "").replace(/[.@].*$/, "").replaceAll("_", "-"))
    .filter((tag) => tag !== "" && tag !== "C" && tag !== "POSIX");
  return [...posix, Intl.DateTimeFormat().resolvedOptions().locale];
}

/** A user Theme file in `<dir>/editor/themes/`, by its id (the file name without `.toml`). */
export interface UserThemeFileText {
  readonly id: string;
  readonly path: string;
  readonly text: string;
}

/**
 * A preference file of `<dir>/editor/`: `settings.toml`, `keymap.toml`, `history.toml`,
 * `layouts.toml` or `recent.toml`.
 */
export type PreferenceFile = "settings" | "keymap" | "history" | "layouts" | "recent";

/**
 * The Editor's preferences in `<dir>/editor/settings.toml`, its Keymap in `keymap.toml`, what it
 * remembers in `history.toml`, its Recent Projects in `recent.toml`, and its Themes in
 * `<dir>/editor/themes/`.
 */
export interface UserPreferenceStore {
  /** The file's plain values, `settings.toml` by default; empty when it is missing or does not parse. */
  readSettings(file?: PreferenceFile): Promise<JsonObject>;
  /**
   * Rereads the file, `settings.toml` by default, sets `[table].key` (removes it for nothing) and
   * writes it back whole, without its comments; writes nothing and answers false when the file
   * does not parse, so a hand edit is never lost.
   */
  writeSetting(
    table: string,
    key: string,
    value: Optional<JsonValue>,
    file?: PreferenceFile,
  ): Promise<boolean>;
  /** Writes the file whole as `doc`, a list of tables as `[[name]]` entries; false when it cannot. */
  writeSettings(doc: JsonObject, file: PreferenceFile): Promise<boolean>;
  /** Every `*.toml` file of `themes/`, by file name. */
  listThemes(): Promise<readonly UserThemeFileText[]>;
  /** Writes `themes/<id>.toml` whole and answers its path. */
  writeTheme(id: string, text: string): Promise<string>;
  deleteTheme(id: string): Promise<void>;
  /**
   * Makes `themes/`, then calls `listener` 100 ms after the last change to a Theme file,
   * `settings.toml` or `keymap.toml`, unless the change is only those files holding what the
   * store last wrote or told of; returns the unwatch. A folder the system cannot watch is left out.
   */
  watch(listener: () => void): () => void;
}

const isTable = (v: unknown): v is JsonObject =>
  typeof v === "object" && v !== null && !Array.isArray(v);

/** The preference files a hand edit of reloads. */
const WATCHED: readonly PreferenceFile[] = ["settings", "keymap", "layouts"];

/** The folder of the user's Editor Theme files under the user config directory `dir`. */
export const userThemesDir = (dir: string): string => join(dir, "editor", "themes");

/** Reads and writes the Editor's preference files and Theme files under the user config directory `dir`. */
export function createUserPreferenceStore(dir: string): UserPreferenceStore {
  const editorDir = join(dir, "editor");
  const themesDir = userThemesDir(dir);
  const pathOf = (file: PreferenceFile) => join(editorDir, `${file}.toml`);
  const themeFile = (id: string) => join(themesDir, `${id}.toml`);
  /** The file's values, or nothing when it is there and does not parse. */
  const read = async (file: PreferenceFile): Promise<Optional<JsonObject>> => {
    let text: string;
    try {
      text = await readFile(pathOf(file), "utf8");
    } catch (e) {
      if ((e as NodeJS.ErrnoException).code === "ENOENT") return {};
      throw e;
    }
    try {
      return parseToml(text);
    } catch {
      return undefined;
    }
  };
  // One read-modify-write at a time, so quick changes in a row all land.
  let queue: Promise<unknown> = Promise.resolve();
  /** Each file's text as the store last wrote it or told a listener of it. */
  const known = new Map<PreferenceFile, string>();
  return {
    readSettings: async (file = "settings") => (await read(file)) ?? {},
    writeSetting(table, key, value, file = "settings") {
      const write = queue.then(async () => {
        const settings = await read(file);
        if (!settings) return false;
        const at = settings[table];
        const { [key]: _, ...others } = isTable(at) ? at : {};
        const rows = value === undefined ? others : { ...others, [key]: value };
        const text = tomlText({ ...settings, [table]: rows });
        known.set(file, text);
        await writeWhole(pathOf(file), new TextEncoder().encode(text));
        return true;
      });
      queue = write.catch(() => {});
      return write;
    },
    writeSettings(doc, file) {
      const tables = Object.keys(doc).filter((k) => {
        const v = doc[k];
        return Array.isArray(v) && v.length > 0 && v.every(isTable);
      });
      const schema = {
        properties: Object.fromEntries(
          tables.map((k) => [k, { type: "array", items: { type: "object" } }]),
        ),
      };
      const write = queue.then(async () => {
        const text = tomlText(doc, schema);
        known.set(file, text);
        await writeWhole(pathOf(file), new TextEncoder().encode(text));
        return true;
      });
      queue = write.catch(() => {});
      return write.catch(() => false);
    },
    async listThemes() {
      let names: string[];
      try {
        names = await readdir(themesDir);
      } catch (e) {
        if ((e as NodeJS.ErrnoException).code === "ENOENT") return [];
        throw e;
      }
      const files = names.filter((n) => n.endsWith(".toml")).sort();
      return Promise.all(
        files.map(async (name) => {
          const path = join(themesDir, name);
          return { id: name.slice(0, -".toml".length), path, text: await readFile(path, "utf8") };
        }),
      );
    },
    async writeTheme(id, text) {
      await writeWhole(themeFile(id), new TextEncoder().encode(text));
      return themeFile(id);
    },
    deleteTheme: (id) => rm(themeFile(id), { force: true }),
    watch(listener) {
      mkdirSync(themesDir, { recursive: true });
      let timer: Optional<NodeJS.Timeout>;
      let themes = false;
      const settled = async () => {
        let edited = themes;
        themes = false;
        for (const file of WATCHED) {
          const text = await readFile(pathOf(file), "utf8").catch(() => "");
          if (text !== (known.get(file) ?? "")) edited = true;
          known.set(file, text);
        }
        if (edited) listener();
      };
      const changed = (theme: boolean) => {
        themes ||= theme;
        clearTimeout(timer);
        timer = setTimeout(() => void settled(), 100);
      };
      // The system may have no watcher left: all of a user's processes share its inotify instances.
      const watched = (dir: string, edited: (name: Nullable<string>) => void) => {
        try {
          return [watch(dir, (_event, name) => edited(name))];
        } catch {
          return [];
        }
      };
      const watchers = [
        ...watched(editorDir, (name) => {
          if (name === null || WATCHED.some((f) => name === `${f}.toml`)) changed(false);
        }),
        ...watched(themesDir, (name) => {
          if (name === null || (name.endsWith(".toml") && !isWriteTemp(name))) changed(true);
        }),
      ];
      for (const w of watchers) w.on("error", () => {});
      return () => {
        clearTimeout(timer);
        for (const w of watchers) w.close();
      };
    },
  };
}
