/**
 * Single owner of the user's `settings.toml` schema: language preference (`locale`), theme
 * (`theme`), and viewport ground grid and snapping (`[viewport]` / `[viewport.snap]`).
 */
import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import {
  type LanguagePreference,
  matchLocale,
  parseLanguagePreference,
  setLocale,
} from "./i18n/i18n.ts";
import { defaultSnap, type SnapSteps } from "./snap.ts";
import { state } from "./state.ts";
import type { UserFiles } from "./user-files.ts";

export const themes = ["system", "dark", "light"] as const;
/** Which colors the Editor shows: the OS's preference, or dark or light whatever it prefers. */
export type Theme = (typeof themes)[number];

/** The snap steps each kind's menu offers. */
export const snapPresets = {
  translate: [0.1, 0.25, 0.5, 1, 2, 5, 10],
  rotate: [1, 5, 10, 15, 30, 45, 90],
  scale: [0.01, 0.05, 0.1, 0.25, 0.5],
} as const;

export type SnapKind = keyof typeof snapPresets;

export interface ViewportSettings {
  /** Reactive; whether the cells with an editor camera draw the ground grid. */
  readonly grid: () => boolean;
  /** Reactive; whether a Gizmo drag snaps while Mod is not held. */
  readonly snap: () => boolean;
  /** Reactive; any step above 0, a preset or not. */
  readonly steps: () => SnapSteps;
  /** Shows `change` and keeps it in `settings.toml`, leaving the rest of the file as it was. */
  set(change: { grid?: boolean; snap?: boolean; steps?: Partial<SnapSteps> }): Promise<void>;
}

export interface UserSettings {
  /** Reactive; the user's language preference (`"system"` or a shipped locale). */
  readonly language: () => LanguagePreference;
  /** Switches the active locale and keeps `preference` as `locale` in `settings.toml`. */
  setLanguage(preference: LanguagePreference): Promise<void>;
  /** Reactive; the chosen Editor theme. */
  readonly theme: () => Theme;
  /** Applies `theme` to the document and Shell, and keeps it in `settings.toml`. */
  setTheme(theme: Theme): Promise<void>;
  /** Viewport ground grid and snapping settings. */
  readonly viewport: ViewportSettings;
  /**
   * Reads and parses `settings.toml` once, applies the loaded theme and locale, and reports any
   * read or parse error at most once after the locale is active.
   */
  load(): Promise<void>;
}

export interface UserSettingsOptions {
  /** The document whose root element carries `data-theme`. */
  readonly doc?: Optional<Document>;
  /** Tells the Shell the theme, so that what it draws natively follows. */
  readonly setTheme?: Optional<(theme: Theme) => void>;
  /** The system's languages in order, as `navigator.languages` gives them. */
  readonly systemLocales?: Optional<readonly string[]>;
  /** An explicit locale override (for example `?locale=`), ahead of the saved preference. */
  readonly localeOverride?: Optional<Nullable<string>>;
}

type Table = Record<string, unknown>;

/** A TOML table, as smol-toml reads one or as made here: no array, and no date either. */
const isTable = (v: unknown): v is Table =>
  typeof v === "object" &&
  v !== null &&
  [null, Object.prototype].includes(Object.getPrototypeOf(v));

/** `parent`'s table `key`, made where it has none. */
const table = (parent: Table, key: string): Table => {
  const found = parent[key];
  if (isTable(found)) return found;
  const made: Table = {};
  parent[key] = made;
  return made;
};

/** Marks `doc`'s root element with `theme` (removing `data-theme` to follow the OS). */
export function applyTheme(doc: Document, theme: Theme): void {
  if (theme === "system") doc.documentElement.removeAttribute("data-theme");
  else doc.documentElement.dataset.theme = theme;
}

function parseViewport(raw: unknown): { grid: boolean; snap: boolean; steps: SnapSteps } {
  const v = isTable(raw) ? raw : {};
  const s = isTable(v.snap) ? v.snap : {};
  const step = (kind: SnapKind) => {
    const value = s[kind];
    return typeof value === "number" && value > 0 && Number.isFinite(value)
      ? value
      : defaultSnap[kind];
  };
  return {
    grid: typeof v.grid === "boolean" ? v.grid : true,
    snap: typeof s.enabled === "boolean" ? s.enabled : false,
    steps: { translate: step("translate"), rotate: step("rotate"), scale: step("scale") },
  };
}

/**
 * User preferences stored in `settings.toml`: `locale`, `theme`, `[viewport] grid`, and
 * `[viewport.snap]` (`enabled`, `translate`, `rotate`, `scale`).
 */
export function createUserSettings(
  files: UserFiles,
  options: UserSettingsOptions = {},
): UserSettings {
  const systemLocales = options.systemLocales ?? [];
  const language = state<LanguagePreference>("system");
  const theme = state<Theme>("dark");
  const viewport = state({ grid: true, snap: false, steps: defaultSnap });

  const showTheme = (next: Theme) => {
    theme.set(next);
    if (options.doc) applyTheme(options.doc, next);
    options.setTheme?.(next);
  };

  return {
    language: language.get,
    async setLanguage(preference) {
      language.set(preference);
      await setLocale(preference === "system" ? matchLocale(systemLocales) : preference);
      if (language.get() !== preference) return;
      await files.update("settings.toml", (doc) => {
        doc.locale = preference;
      });
    },
    theme: theme.get,
    setTheme(next) {
      showTheme(next);
      return files.update("settings.toml", (doc) => {
        doc.theme = next;
      });
    },
    viewport: {
      grid: () => viewport.get().grid,
      snap: () => viewport.get().snap,
      steps: () => viewport.get().steps,
      set({ grid, snap, steps }) {
        const was = viewport.get();
        viewport.set({
          grid: grid ?? was.grid,
          snap: snap ?? was.snap,
          steps: { ...was.steps, ...steps },
        });
        return files.update("settings.toml", (doc) => {
          const vp = table(doc, "viewport");
          if (grid !== undefined) vp.grid = grid;
          if (snap === undefined && steps === undefined) return;
          const snapping = table(vp, "snap");
          if (snap !== undefined) snapping.enabled = snap;
          Object.assign(snapping, steps);
        });
      },
    },
    async load() {
      const { doc, reportError } = await files.readDeferred("settings.toml");
      const pref = parseLanguagePreference(doc.locale);
      language.set(pref);
      showTheme(themes.find((t) => t === doc.theme) ?? "dark");
      viewport.set(parseViewport(doc.viewport));
      await setLocale(
        matchLocale([options.localeOverride, pref === "system" ? null : pref, ...systemLocales]),
      );
      reportError?.();
    },
  };
}
