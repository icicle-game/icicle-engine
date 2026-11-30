import {
  type JsonObject,
  type JsonValue,
  type Optional,
  parseToml,
  schema,
  tomlText,
} from "@icicle-engine/core";
import {
  BUILTIN_THEMES,
  builtinTheme,
  DEFAULT_THEME_ID,
  type Density,
  resolveThemeCatalog,
  THEME_ID,
  type ThemeCatalog,
  type ThemeDefinition,
  type ThemeEntry,
  themeFileText,
} from "@icicle-engine/ui";
import { checkedId } from "./commands/args.ts";
import type { CommandRegistry, Toast } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import {
  LANGUAGE_NAMES,
  type LanguagePreference,
  type Locale,
  matchLocale,
  PUBLISHED,
  type PublishedLocale,
} from "./i18n/locale.ts";
import type { MenuCommand } from "./menus/menu.ts";
import {
  type Appearance,
  appearanceTable,
  DENSITIES,
  defaultAppearance,
  storedAppearance,
  UI_SCALES,
  type UserPreferenceStore,
} from "./preferences.ts";
import type { EditorState } from "./protocol.ts";
import { availableTheme, firstError, themeToast } from "./themes.ts";

export interface AppearanceOptions {
  readonly preferences?: Optional<UserPreferenceStore>;
  /** Writes a setting, and tells the user when it cannot. */
  readonly save: UserPreferenceStore["writeSetting"];
  /** What the session starts in, over the stored appearance. */
  readonly overrides?: Optional<Partial<Appearance>>;
  /** The session's locale, over the stored language until the user picks one. */
  readonly locale?: Optional<Locale>;
  /** The system's language tags, most preferred first, for the `system` language. */
  readonly systemLanguages?: Optional<readonly string[]>;
  readonly toast: (toast: Toast) => void;
  /** Hears each change, which lands at once, without transitions. */
  readonly changed: () => void;
}

/** How the Editor looks and which language it speaks: the Themes and the `[appearance]` settings. */
export interface AppearanceModel {
  readonly current: Appearance;
  readonly locale: Locale;
  /** The Theme in use: the appearance's, or what stands in for it while that does not load. */
  readonly theme: ThemeDefinition;
  /** Every Theme, the built-in ones first. */
  readonly themes: ThemeCatalog;
  find(id: string): Optional<ThemeEntry>;
  /** The language choices, as the View menu and the Settings list them. */
  languages(): MenuCommand[];
  /** Why the user cannot name a new Theme `id`, as the input box asking for it tells. */
  newThemeReason(id: string): Optional<(m: Messages) => string>;
  /**
   * Reads the Theme files and takes the `[appearance]` keys of `settings` that changed since the
   * last time, none of them without settings. The first time, the session's overrides stay.
   */
  load(settings?: JsonObject): Promise<void>;
  /** What `editor.state` tells of it. */
  state(): Pick<EditorState, "locale" | "theme">;
  /** Registers the `view.*` commands that change it. */
  register(commands: CommandRegistry): void;
}

const glacier = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;

const newThemeId = (id: string): Optional<string> =>
  THEME_ID.test(id) && !builtinTheme(id)
    ? undefined
    : `must be lowercase letters, digits and hyphens, and not a built-in Theme id, not "${id}"`;

export function createAppearance(options: AppearanceOptions): AppearanceModel {
  const { preferences, overrides = {}, toast, changed } = options;
  let current: Appearance = { ...defaultAppearance, ...overrides };
  let themes: ThemeCatalog = resolveThemeCatalog(BUILTIN_THEMES, []);
  let inUse: ThemeDefinition = glacier;
  /** The Theme id a Toast told could not load, until it loads. */
  let toldTheme: Optional<string>;
  /** The `[appearance]` table as last read or written; none before the first read. */
  let stored: Optional<JsonObject>;
  let session = options.locale;
  const systemLocale = matchLocale(options.systemLanguages ?? []);
  const systemName = (): string => LANGUAGE_NAMES[systemLocale as PublishedLocale] ?? systemLocale;
  // Built-in Themes come first, so a user file with a built-in id never stands for it.
  const find = (id: string) => themes.find((e) => e.id === id);

  /**
   * Uses the Theme the appearance names. While it does not load the Editor keeps the Theme it
   * shows, its last colors when it broke while in use, and Glacier when its file went while in
   * use; one Toast tells of it until it loads.
   */
  function pickTheme() {
    const wanted = current.theme;
    const entry = find(wanted);
    if (entry?.definition) {
      inUse = entry.definition;
      toldTheme = undefined;
      return;
    }
    if (!entry && inUse.id === wanted) inUse = glacier;
    if (toldTheme === wanted) return;
    toldTheme = wanted;
    toast(themeToast(wanted, entry, entry !== undefined && inUse.id === wanted));
  }
  function apply(change: Partial<Appearance>) {
    current = { ...current, ...change };
    pickTheme();
    changed();
  }
  /** Applies `change` at once, then writes it to the preferences unless `persist` is false. */
  async function set(change: Partial<Appearance>, persist = true): Promise<undefined> {
    apply(change);
    if (!persist) return;
    for (const [key, value] of Object.entries(change)) {
      if (await options.save("appearance", key, value)) stored = { ...stored, [key]: value };
    }
  }
  const files = (): UserPreferenceStore => {
    if (!preferences)
      throw new Error("This Editor has no user config directory to keep Themes in.");
    return preferences;
  };
  async function readThemes() {
    themes = resolveThemeCatalog(
      BUILTIN_THEMES,
      (await preferences?.listThemes().catch(() => [])) ?? [],
    );
  }
  /** Writes the Theme file of `id`, and answers its path once the Editor has read it. */
  async function writeTheme(id: string, text: string): Promise<string> {
    const path = await files().writeTheme(id, text);
    await readThemes();
    apply({});
    return path;
  }

  /** Why `id` names no Theme that loads. */
  const notUsable = (id: string): Optional<string> => {
    const entry = find(id);
    if (entry?.definition) return undefined;
    const error = entry?.diagnostics.find((d) => d.severity === "error");
    if (!error) return `must be a Theme id that editor.state lists, not "${id}"`;
    const at = error.path === "" ? "" : `${error.path}: `;
    return `is the Theme "${id}", which does not load: ${at}${error.message}`;
  };
  const newThemeReason = (id: string): Optional<(m: Messages) => string> =>
    newThemeId(id) !== undefined
      ? (m) => m.commands.themeIdInvalid
      : find(id)
        ? (m) => m.commands.themeExists({ id })
        : undefined;
  const userThemeId = (id: string): Optional<string> =>
    themes.some((e) => e.source === "user" && e.id === id)
      ? undefined
      : `must be the id of a user Theme, not "${id}"`;
  const languageLabel = (language: LanguagePreference) => (m: Messages) =>
    language === "system"
      ? m.settings.languageSystem({ name: systemName() })
      : LANGUAGE_NAMES[language];
  const languages = ["system", ...PUBLISHED] as const;

  return {
    get current() {
      return current;
    },
    get locale() {
      return session ?? (current.language === "system" ? systemLocale : current.language);
    },
    get theme() {
      return inUse;
    },
    get themes() {
      return themes;
    },
    find,
    languages: () =>
      languages.map((language) => ({
        command: "view.language",
        key: language,
        args: { language },
        label: languageLabel(language),
        checked: () => current.language === language,
      })),
    newThemeReason,

    async load(settings) {
      await readThemes();
      let change: Partial<Appearance> = {};
      if (settings) {
        const first = stored === undefined;
        const before = stored ?? {};
        const table = appearanceTable(settings);
        const valid = storedAppearance(settings);
        stored = table;
        const keys = (Object.keys(defaultAppearance) as (keyof Appearance)[]).filter(
          (key) =>
            JSON.stringify(table[key]) !== JSON.stringify(before[key]) &&
            !(first && key in overrides),
        );
        if (keys.includes("language")) {
          if (!first) session = undefined;
          const { language } = table;
          // A stored language the Editor does not have is read as `system`.
          if (language !== undefined && valid.language === undefined) {
            const value = typeof language === "string" ? language : JSON.stringify(language);
            toast({ kind: "warning", text: (m) => m.settings.unknownLanguage({ value }) });
          }
        }
        change = Object.fromEntries(keys.map((key) => [key, valid[key] ?? defaultAppearance[key]]));
      }
      apply(change);
    },

    state: () => ({
      locale: {
        active: session ?? (current.language === "system" ? systemLocale : current.language),
        preference: current.language,
        available: PUBLISHED,
      },
      theme: {
        active: inUse.id,
        density: current.density,
        uiScale: current.uiScale,
        reduceMotion: current.reduceMotion,
        available: themes.map(availableTheme),
      },
    }),

    register(commands) {
      commands.register({
        id: "view.theme",
        title: (m) => m.commands.viewTheme,
        icon: "theme",
        params: schema.object({
          theme: checkedId(notUsable),
          persist: schema.optional(schema.boolean()),
        }),
        ask(ctx) {
          const before = current.theme;
          return ctx.quickPick({
            placeholder: (m) => m.commands.searchThemes,
            activeId: current.theme,
            // A broken user Theme shows greyed, its first error in the Tooltip.
            items: themes.map((entry) => {
              const error = entry.definition ? undefined : firstError(entry);
              return {
                id: entry.id,
                label: entry.name,
                value: { theme: entry.id },
                ...(!entry.definition && {
                  disabledReason: (m: Messages) => m.commands.themeUnusable,
                }),
                ...(error && { tooltip: error }),
              };
            }),
            onActive: ({ theme }) => void set({ theme }, false),
            onCancel: () => void set({ theme: before }, false),
          });
        },
        async run(ctx, { theme, persist }: { theme: string; persist?: Optional<boolean> }) {
          const name = find(theme)?.name ?? theme;
          ctx.status((m) => m.commands.themeReceipt({ name }));
          await set({ theme }, persist);
        },
      });
      commands.register({
        id: "view.new-theme",
        title: (m) => m.commands.viewNewTheme,
        params: schema.object({
          id: checkedId(newThemeId),
          from: schema.optional(checkedId(notUsable)),
        }),
        async ask(ctx) {
          const id = await ctx.inputBox({
            placeholder: (m) => m.commands.newThemeId,
            validate: newThemeReason,
          });
          return id === undefined ? undefined : { id };
        },
        async run(_ctx, { id, from }: { id: string; from?: Optional<string> }) {
          if (find(id))
            throw new Error(`The Theme "${id}" already exists; view.save-theme changes it.`);
          const source = find(from ?? inUse.id)?.definition ?? inUse;
          const path = await writeTheme(id, themeFileText({ ...source, name: id }));
          await set({ theme: id });
          return { path };
        },
      });
      commands.register({
        id: "view.save-theme",
        title: (m) => m.commands.viewSaveTheme,
        palette: false,
        params: schema.object({
          id: checkedId(newThemeId),
          name: schema.optional(schema.string()),
          mode: schema.optional(schema.enum("dark", "light")),
          base: schema.optional(
            schema.object({
              hue: schema.optional(schema.number()),
              chroma: schema.optional(schema.number()),
            }),
          ),
          accent: schema.optional(schema.string()),
          highlight: schema.optional(schema.string()),
          contrast: schema.optional(schema.number()),
          colors: schema.optional(schema.record(schema.string())),
        }),
        async run(_ctx, { id, ...fields }: { id: string } & JsonObject) {
          const file = (await files().listThemes()).find((f) => f.id === id);
          let doc: JsonObject = {};
          if (file) {
            try {
              doc = parseToml(file.text);
            } catch (e) {
              throw new Error(
                `${file.path} does not parse, so it is left as it is: ${(e as Error).message}`,
              );
            }
          }
          const { colors, ...rest } = { ...doc, ...fields };
          // An empty [colors] table is left out, as a Theme file without overrides has none.
          const written = colors && Object.keys(colors).length > 0 ? { ...rest, colors } : rest;
          const path = await writeTheme(id, tomlText(written));
          const saved = find(id);
          const diagnostics = (saved?.diagnostics ?? []) as unknown as JsonValue;
          return { path, status: saved?.status ?? "broken", diagnostics };
        },
      });
      commands.register({
        id: "view.edit-theme",
        title: (m) => m.commands.viewEditTheme,
        icon: "theme-editor",
        params: schema.object({ theme: schema.optional(checkedId(notUsable)) }),
        async run(_ctx, { theme }: { theme?: Optional<string> }) {
          if (theme !== undefined && theme !== inUse.id) await set({ theme });
          const opened = await commands.run("panel.focus.theme-editor", undefined, "button", false);
          if (!opened.ok) throw new Error(opened.message);
        },
      });
      commands.register({
        id: "view.delete-theme",
        title: (m) => m.commands.viewDeleteTheme,
        palette: false,
        params: schema.object({ id: checkedId(userThemeId) }),
        async run(_ctx, { id }: { id: string }) {
          if (current.theme === id) await set({ theme: DEFAULT_THEME_ID });
          await files().deleteTheme(id);
          await readThemes();
          apply({});
        },
      });
      commands.register({
        id: "view.language",
        title: (m) => m.commands.viewLanguage,
        params: schema.object({
          language: schema.enum(...languages),
          persist: schema.optional(schema.boolean()),
        }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.commands.searchLanguages,
            activeId: current.language,
            items: languages.map((language) => ({
              id: language,
              label: languageLabel(language),
              value: { language },
            })),
          }),
        run(
          _ctx,
          { language, persist }: { language: LanguagePreference; persist?: Optional<boolean> },
        ) {
          session = undefined;
          return set({ language }, persist);
        },
      });
      commands.register({
        id: "view.density",
        title: (m) => m.commands.viewDensity,
        checked: () => current.density === "compact",
        params: schema.object({ density: schema.optional(schema.enum(...DENSITIES)) }),
        run: (_ctx, { density }: { density?: Optional<Density> }) =>
          set({ density: density ?? (current.density === "default" ? "compact" : "default") }),
      });
      commands.register({
        id: "view.ui-scale",
        title: (m) => m.commands.viewUiScale,
        params: schema.object({ scale: schema.enum(...UI_SCALES) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.commands.searchUiScales,
            activeId: String(current.uiScale),
            items: UI_SCALES.map((scale) => ({
              id: String(scale),
              label: (m: Messages) => m.shell.uiScale({ ratio: scale }),
              value: { scale },
            })),
          }),
        run: (_ctx, { scale }: { scale: number }) => set({ uiScale: scale }),
      });
      /** Goes to the UI scale `to` gives, while there is one. */
      const zoom = (
        id: string,
        title: (m: Messages) => string,
        to: () => Optional<number>,
        reason: (m: Messages) => string,
      ) =>
        commands.register({
          id,
          title,
          enabled: () => (to() === undefined ? reason : undefined),
          run: () => set({ uiScale: to() as number }),
        });
      zoom(
        "view.zoom-in",
        (m) => m.commands.viewZoomIn,
        () => UI_SCALES.find((s) => s > current.uiScale),
        (m) => m.commands.requiresSmallerUi,
      );
      zoom(
        "view.zoom-out",
        (m) => m.commands.viewZoomOut,
        () => UI_SCALES.findLast((s) => s < current.uiScale),
        (m) => m.commands.requiresLargerUi,
      );
      commands.register({
        id: "view.zoom-reset",
        title: (m) => m.commands.viewZoomReset,
        run: () => set({ uiScale: 1 }),
      });
      commands.register({
        id: "view.reduce-motion",
        title: (m) => m.commands.viewReduceMotion,
        checked: () => current.reduceMotion,
        params: schema.object({ enabled: schema.optional(schema.boolean()) }),
        run: (_ctx, { enabled }: { enabled?: Optional<boolean> }) =>
          set({ reduceMotion: enabled ?? !current.reduceMotion }),
      });
    },
  };
}
