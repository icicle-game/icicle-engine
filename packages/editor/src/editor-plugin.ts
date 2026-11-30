import {
  type Applied,
  defineMethod,
  definePlugin,
  defineSystem,
  type HostInputEvent,
  IcicleError,
  type JsonObject,
  type JsonValue,
  logger,
  type Optional,
  type Plugin,
  parseToml,
  RedrawRequest,
  res,
  type SchemaValue,
  type Send,
  schema,
  Time,
  Transform,
  tomlText,
  Update,
} from "@icicle-engine/core";
import { createInspectionClient, type InspectionClient } from "@icicle-engine/core/protocol-client";
import {
  BUILTIN_THEMES,
  builtinTheme,
  DEFAULT_THEME_ID,
  type Density,
  type DesignTokens,
  describeUiTree,
  layoutUiText,
  resolveDesignTokens,
  resolveThemeCatalog,
  THEME_ID,
  type ThemeCatalog,
  type ThemeDefinition,
  themeFileText,
  UiInteractionController,
  type UiNode,
  UiPlugin,
  UiRuntime,
  type UiText,
  UiTree,
  uiHudCamera,
} from "@icicle-engine/ui";
import { createAssetBrowser } from "./assets/assets.ts";
import type { BuildContext } from "./build-context.ts";
import { createProtocolCache, type ProtocolCache } from "./cache.ts";
import { keymapConflicts, parseChord, readKeymap, resolveShortcut } from "./commands/keymap.ts";
import {
  type CommandContext,
  CommandError,
  commandCategory,
  createCommandRegistry,
  type EditorCommand,
  type Toast,
} from "./commands/registry.ts";
import type { ContextKeys } from "./commands/when.ts";
import { createConsole } from "./console/console.ts";
import { registerDndCommands } from "./dnd/commands.ts";
import { createDrops } from "./dnd/drops.ts";
import { dragPreview } from "./dnd/preview.ts";
import { createDock, type LayoutStore } from "./dock/dock.ts";
import { createLayouts } from "./dock/layouts.ts";
import { groupOf } from "./dock/model.ts";
import { createFeedback, toastStack } from "./feedback.ts";
import { createFields } from "./fields/fields.ts";
import { createFieldGallery } from "./fields/gallery.ts";
import { createGameView } from "./game-view.ts";
import { header, type WindowAction, type WindowEdge, windowEdges } from "./header.ts";
import { createHierarchy } from "./hierarchy/hierarchy.ts";
import { kindIcon } from "./hierarchy/rows.ts";
import { enUS, type Messages } from "./i18n/en-US/index.ts";
import { type Formatters, formatters } from "./i18n/format.ts";
import {
  catalog,
  LANGUAGE_NAMES,
  type LanguagePreference,
  type Locale,
  matchLocale,
  PUBLISHED,
  type PublishedLocale,
} from "./i18n/locale.ts";
import { createInspector } from "./inspector/inspector.ts";
import { mainMenu } from "./menus/main-menu.ts";
import { createMenus } from "./menus/menu.ts";
import { createPalette, PALETTE_LIST } from "./palette/palette.ts";
import { EDITED_APP, PANELS, type PanelSpec } from "./panels.ts";
import { createPlay, PLAY_APP } from "./play.ts";
import {
  type Appearance,
  appearanceTable,
  DENSITIES,
  defaultAppearance,
  storedAppearance,
  UI_SCALES,
  type UserPreferenceStore,
} from "./preferences.ts";
import { createProjects, type OpenedProject, type ProjectSession } from "./project.ts";
import type { EditorCommandInfo, EditorState, EditorThemeInfo, EditorUiTree } from "./protocol.ts";
import { createSceneSession, type RecoveryStore } from "./scene.ts";
import { entityIndexReader } from "./selection/entities.ts";
import { createSelectionModel } from "./selection/model.ts";
import { NO_SELECTION, type Selection, selectionOf, withRemoved } from "./selection/selection.ts";
import {
  createSettings,
  SETTINGS_PAGES,
  type SettingsPage,
  UPSCALE_QUALITIES,
  UPSCALER_CHOICES,
} from "./settings/settings.ts";
import { type StatusBarView, statusBar } from "./status-bar.ts";
import { createStatusFeed } from "./status-feed.ts";
import { createThemeEditor } from "./theme-editor/theme-editor.ts";
import { availableTheme, firstError, themeInfo, themeToast } from "./themes.ts";
import { createTimeline } from "./timeline/timeline.ts";
import { commandTooltip, tooltipView } from "./tooltip.ts";
import { createUndoStack } from "./undo.ts";
import { createVfxGraph } from "./vfx/vfx-graph.ts";
import { createViewport, STATS_MS, WINDOWS } from "./viewport/viewport.ts";

export interface EditorPluginOptions {
  /** An endpoint of the App `appId` in the Editor's Host: JSON-RPC text in and out. */
  readonly connect: (appId: string) => Send;
  /** Where the appearance is read from on start and written to on change; none keeps it in memory. */
  readonly preferences?: Optional<UserPreferenceStore>;
  /** The id of the Theme to start in, over the stored one; Glacier by default. */
  readonly theme?: Optional<string>;
  /** The Density to start in, over the stored one. */
  readonly density?: Optional<Density>;
  /** The UI scale to start in, over the stored one; 1 by default. */
  readonly uiScale?: Optional<number>;
  /** The locale of the Editor's text for this session, over the stored language. */
  readonly locale?: Optional<Locale>;
  /** The system's language tags, most preferred first, for the `system` language. */
  readonly systemLanguages?: Optional<readonly string[]>;
  /** Where the Project's Layout is read from on start and written to on change; none keeps it in memory. */
  readonly layout?: Optional<LayoutStore>;
  /** The directory of the Project `main` runs; none for a Game without one. */
  readonly project?: Optional<string>;
  /**
   * The absolute path of the Scene file `main` started from, as `icicle editor --scene` gave it,
   * in place of the Project's start Scene until another Project opens.
   */
  readonly scene?: Optional<string>;
  /** Where the World of a Scene with unsaved changes is kept every 2 s; none keeps no recovery save. */
  readonly recovery?: Optional<RecoveryStore>;
  /** Where the Project keeps which Hierarchy rows are open; none keeps it in memory. */
  readonly hierarchy?: Optional<LayoutStore>;
  /**
   * Opens, makes and closes Projects; with it the Editor shows the Start Screen while no Project
   * is open. None leaves the Editor on the Game it started with.
   */
  readonly projects?: Optional<ProjectSession>;
  /** A directory the Editor was asked to open that is no Project; the Start Screen tells of it. */
  readonly notAProject?: Optional<string>;
  /** Where the Project keeps where the VFX Graph's nodes were moved to; none keeps it in memory. */
  readonly vfxGraph?: Optional<LayoutStore>;
  /** Where the Project keeps the Assets Panel's folder, view and Thumbnail size; none keeps them in memory. */
  readonly assets?: Optional<LayoutStore>;
}

const edited = EDITED_APP;
/** The Editor App's own appId, under which it reads its log as any client would. */
const EDITOR_APP = "editor";
/** The header's Main Menu button, which the Main Menu opens below. */
const MAIN_MENU_BUTTON = "shell/header/main-menu";
/** The Project button's menu, after Recent Projects ▸. */
const PROJECT_MENU = ["project.open", "project.new", "project.reveal", "project.close"];

/**
 * The window: the header, the Dock and the status bar, and over them a drag's drop preview; or the
 * header over the Start Screen.
 */
function shell(
  { t }: BuildContext,
  top: UiNode,
  dock: { readonly dock: UiNode; readonly overlay: readonly UiNode[] },
  status?: UiNode,
): UiNode {
  return {
    key: "shell",
    style: {
      width: "100%",
      height: "100%",
      flexDirection: "column",
      background: t.color.surface.app,
    },
    children: [top, dock.dock, ...(status ? [status] : []), ...dock.overlay],
  };
}

const win = schema.optional(schema.string());
const modifiers = schema.optional(schema.integer());
const at = { x: schema.number(), y: schema.number() };
/** One event of `editor.input`: a Host Input Event with defaults for what an agent leaves out. */
const inputEvent = schema.union(
  schema.object({
    kind: schema.literal("pointer"),
    window: win,
    phase: schema.enum("down", "move", "up", "cancel"),
    ...at,
    button: schema.optional(schema.integer()),
    buttons: schema.optional(schema.integer()),
    pointerId: schema.optional(schema.integer()),
    modifiers,
    dx: schema.optional(schema.number()),
    dy: schema.optional(schema.number()),
  }),
  schema.object({
    kind: schema.literal("wheel"),
    window: win,
    ...at,
    dx: schema.optional(schema.number()),
    dy: schema.optional(schema.number()),
    modifiers,
  }),
  schema.object({
    kind: schema.literal("key"),
    window: win,
    phase: schema.optional(schema.enum("down", "up")),
    key: schema.string(),
    code: schema.optional(schema.string()),
    repeat: schema.optional(schema.boolean()),
    modifiers,
  }),
  schema.object({ kind: schema.literal("text"), window: win, text: schema.string() }),
  schema.object({
    kind: schema.literal("ime"),
    window: win,
    phase: schema.enum("start", "update", "commit", "cancel"),
    text: schema.string(),
    cursor: schema.optional(schema.integer()),
  }),
  schema.object({
    kind: schema.literal("drop"),
    window: win,
    ...at,
    paths: schema.array(schema.string()),
  }),
  schema.object({ kind: schema.literal("focus"), window: win, focused: schema.boolean() }),
);

/** The `buttons` bit of each `button`: primary, middle, secondary. */
const BUTTON_BITS: Readonly<Record<number, number>> = { 0: 1, 1: 4, 2: 2 };

function hostEvent(e: SchemaValue<typeof inputEvent>): HostInputEvent {
  const window = e.window ?? "main";
  switch (e.kind) {
    case "pointer": {
      const button = e.button ?? (e.phase === "move" ? -1 : 0);
      return {
        kind: "pointer",
        window,
        phase: e.phase,
        pointerId: e.pointerId ?? 0,
        x: e.x,
        y: e.y,
        button,
        buttons: e.buttons ?? (e.phase === "down" ? (BUTTON_BITS[button] ?? 1) : 0),
        modifiers: e.modifiers ?? 0,
        ...(e.dx !== undefined && { dx: e.dx }),
        ...(e.dy !== undefined && { dy: e.dy }),
      };
    }
    case "wheel":
      return {
        kind: "wheel",
        window,
        x: e.x,
        y: e.y,
        dx: e.dx ?? 0,
        dy: e.dy ?? 0,
        modifiers: e.modifiers ?? 0,
      };
    case "key":
      return {
        kind: "key",
        window,
        phase: e.phase ?? "down",
        key: e.key,
        code: e.code ?? (e.key.length > 1 ? e.key : ""),
        repeat: e.repeat ?? false,
        modifiers: e.modifiers ?? 0,
      };
    case "text":
      return { kind: "text", window, text: e.text };
    case "ime":
      return {
        kind: "ime",
        window,
        phase: e.phase,
        text: e.text,
        ...(e.cursor !== undefined && { cursor: e.cursor }),
      };
    case "drop":
      return { kind: "drop", window, x: e.x, y: e.y, paths: e.paths };
    case "focus":
      return { kind: "focus", window, focused: e.focused };
  }
}

const glacier = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;

/** An id in `args`, such as a Theme id, valid when `why` answers nothing for it. */
const checkedId = (why: (id: string) => Optional<string>) =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const problem = typeof value === "string" ? why(value) : "must be a string";
    return problem === undefined ? undefined : { path, message: problem };
  });

/**
 * The Plugin of the Editor App: its UI, its Editor Commands and the `editor.*` Inspection Methods.
 * It reaches the Game Apps only through `connect`, one JSON-RPC message per read or write.
 */
export function editorPlugin({
  connect,
  preferences,
  theme: initialTheme,
  density: initialDensity,
  uiScale: initialUiScale,
  locale: sessionLocale,
  systemLanguages = [],
  layout: layoutStore,
  project,
  scene,
  recovery,
  hierarchy: hierarchyStore,
  projects: projectSession,
  notAProject,
  vfxGraph: vfxGraphStore,
  assets: assetsStore,
}: EditorPluginOptions): Plugin {
  let startedFrom = scene;
  const overrides: Partial<Appearance> = {
    ...(initialTheme !== undefined && { theme: initialTheme }),
    ...(initialDensity !== undefined && { density: initialDensity }),
    ...(initialUiScale !== undefined && { uiScale: initialUiScale }),
  };
  /**
   * The Project open, if any, and its Editor files; the stores below reach the one open at each
   * call. None only on the Start Screen.
   */
  let opened: Optional<Omit<OpenedProject, "path"> & { readonly path: Optional<string> }> =
    project === undefined && projectSession !== undefined
      ? undefined
      : {
          path: project,
          layout: layoutStore,
          hierarchy: hierarchyStore,
          vfxGraph: vfxGraphStore,
          assets: assetsStore,
          recovery,
        };
  const projectLayout: LayoutStore = {
    read: async () => opened?.layout?.read(),
    write: async (text) => opened?.layout?.write(text),
  };
  const projectHierarchy: LayoutStore = {
    read: async () => opened?.hierarchy?.read(),
    write: async (text) => opened?.hierarchy?.write(text),
  };
  const projectVfxGraph: LayoutStore = {
    read: async () => opened?.vfxGraph?.read(),
    write: async (text) => opened?.vfxGraph?.write(text),
  };
  const projectAssets: LayoutStore = {
    read: async () => opened?.assets?.read(),
    write: async (text) => opened?.assets?.write(text),
  };
  const projectRecovery: RecoveryStore = {
    read: async () => opened?.recovery?.read(),
    write: async (text) => opened?.recovery?.write(text),
    remove: async () => opened?.recovery?.remove(),
  };
  /** Whether the window is the Start Screen: no Project is open where one may be. */
  const onStart = () => projectSession !== undefined && opened === undefined;
  const clients = new Map<string, InspectionClient>();
  /**
   * The status bar and the Viewport both poll `render.view_info` 4 times a second: one read of an
   * App serves every frame of its quarter second, under way or answered. A failed read is not kept.
   */
  const viewInfo = new Map<string, { readonly at: number; readonly answer: Promise<unknown> }>();
  const sharedViewInfo = (appId: string, read: () => Promise<unknown>) => {
    const last = viewInfo.get(appId);
    if (last && now() - last.at < STATS_MS) return last.answer;
    const entry = { at: now(), answer: read() };
    entry.answer.catch(() => viewInfo.get(appId) === entry && viewInfo.delete(appId));
    viewInfo.set(appId, entry);
    return entry.answer;
  };
  const client = (appId: string): InspectionClient => {
    let made = clients.get(appId);
    if (!made) {
      const raw = createInspectionClient(connect(appId));
      made = {
        call: ((method: string, params?: unknown) => {
          if (method === "render.view_info") {
            return sharedViewInfo(appId, () => raw.call(method, params as never));
          }
          // The Settings page reads back the upscaling it set at once.
          if (method === "render.set_upscaling") viewInfo.delete(appId);
          return raw.call(method, params as never);
        }) as InspectionClient["call"],
      };
      clients.set(appId, made);
    }
    return made;
  };

  let appearance: Appearance = { ...defaultAppearance, ...overrides };
  let themes: ThemeCatalog = resolveThemeCatalog(BUILTIN_THEMES, []);
  /** The Theme the tokens come from: the appearance's, or what stands in while it does not load. */
  let inUse: ThemeDefinition = glacier;
  /** The Theme id a Toast told could not load, until it loads. */
  let toldTheme: Optional<string>;
  let toldNotSaved = false;
  // Built-in Themes come first, so a user file with a built-in id never stands for it.
  const findTheme = (id: string) => themes.find((e) => e.id === id);
  let tree: Optional<UiTree>;
  let redraw: Optional<() => void>;
  let runtime: Optional<UiRuntime>;
  /** What the keyboard routes through to the Editor Commands' Shortcuts. */
  const controller = () => runtime?.windowSurface("main")?.controller;
  /** Whether a drag of Entities drops copies: Ctrl is held, which its preview shows with a `+`. */
  const dragCopies = () => {
    const keys = controller()?.state.pressedKeys;
    return keys?.has("ControlLeft") === true || keys?.has("ControlRight") === true;
  };
  let previewCopies = false;
  /** The session's locale, until the user picks a language. */
  let session = sessionLocale;
  const systemLocale = matchLocale(systemLanguages);
  const activeLocale = (): Locale =>
    session ?? (appearance.language === "system" ? systemLocale : appearance.language);
  const fmts: Partial<Record<Locale, Formatters>> = {};
  const cache = createProtocolCache(client(edited), (gone, components) => {
    timeline.changed(components);
    if (world() === edited) {
      selection.prune(gone);
      inspector.stale();
      viewport.stale();
    } else mainSelection = withRemoved(mainSelection, gone);
    rebuild();
  });
  const feed = createStatusFeed(client(edited), () => rebuild());
  /** Milliseconds of the UI frame clock. */
  const now = () => runtime?.clock() ?? 0;
  /** New for each receipt, so each fades in; and when it came. */
  let receiptId = 0;
  let receiptAt = 0;
  /** Where the receipt is: its last `motion.hover` before `delay.statusReceipt` fades it out. */
  const receiptPhase = (): "shown" | "leaving" | "gone" => {
    if (!feedback.receipt) return "gone";
    if (!tokens) return "shown";
    const { delay, hover } = tokens.motion;
    return now() - receiptAt < delay.statusReceipt - hover.t95Ms ? "shown" : "leaving";
  };
  /** What the status bar was last built with, so a frame that changes either builds it again. */
  let built = { phase: "gone", width: 0 };
  /** The header, status bar and gap above it: the window's height less the Dock's. */
  let chrome = 0;
  /** The tokens of the last build, which a shown Tooltip is drawn with. */
  let tokens: Optional<DesignTokens>;
  function rebuild() {
    if (!tree) return;
    const t = resolveDesignTokens({
      theme: themeEditor.shown(),
      density: appearance.density,
      reduceMotion: appearance.reduceMotion,
    });
    tokens = t;
    chrome = t.size.header + t.size.statusBar + t.size.island.gap;
    const locale = activeLocale();
    tree.setScale(appearance.uiScale);
    tree.motion.tokens = t.motion;
    tree.wheelStep = 3 * t.size.row;
    tree.locale = locale;
    fmts[locale] ??= formatters(locale);
    const msg = catalog(locale);
    const ctx = {
      t,
      msg,
      fmt: fmts[locale],
      locale,
      commandTooltip(id: string) {
        const command = registry.get(id);
        if (!command) throw new Error(`No Editor Command "${id}" for a Tooltip.`);
        return commandTooltip(command, msg, keysOf(command), registry.context("button", false));
      },
    };
    const ui = controller();
    if (ui) {
      ui.dragPreview = (payload) =>
        dragPreview(ctx, payload, payload.kind === "entities" && dragCopies());
      ui.refreshDragPreview(tree);
    }
    const phase = receiptPhase();
    built = { phase, width: tree.width };
    const shown = feedback.receipt;
    const view: StatusBarView = {
      play: play.state,
      receipt: shown && { id: receiptId, text: shown, leaving: phase === "leaving" },
      feed,
      selected: selection.store.current.ids.length,
      entities: (world() === edited ? cache : playLog()).hierarchy.length,
      uiScale: appearance.uiScale,
      run: (id, args) => void registry.run(id, args, "button", true),
    };
    const engine = runtime?.atlas.engine;
    const fit =
      engine && tree.width > 0
        ? {
            width: tree.width,
            measure: (text: UiText) =>
              layoutUiText(engine, text, undefined, locale).maxContentWidth,
          }
        : undefined;
    const start = onStart();
    const top = header(
      ctx,
      {
        scene: sceneSession.view(),
        play: play.state,
        clock: play.clock,
        start,
        window: nativeWindow,
        mainMenu: mainMenuButton,
        projectMenu: PROJECT_MENU.some((id) => registry.get(id)) ? projectMenuButton : undefined,
        has: (id) => registry.get(id) !== undefined,
        run: (id, anchor) => void registry.run(id, undefined, "button", true, anchor),
        layout: layouts.view(msg),
        layouts: (anchor) => void layouts.pick(anchor),
        control: windowControl,
      },
      { width: tree.width, measure: fit?.measure },
    );
    const base =
      start && projects
        ? shell(ctx, top, { dock: projects.build(ctx, fit?.measure), overlay: [] })
        : shell(ctx, top, dock.build(ctx), statusBar(ctx, view, fit));
    const portals = [
      // Under the menus and the Palette, which open over it.
      settings.node(ctx),
      ...menus.nodes(ctx),
      palette.node(ctx),
      toastStack(ctx, feedback, {
        title: (id) => registry.get(id)?.title,
        run: (id) => void registry.run(id, undefined, "button", true),
        rebuild,
        fade: (id) => void tree?.motion.presence(id, false),
      }),
    ].filter((p) => p !== undefined);
    const edges = nativeWindow && !nativeWindow.maximized ? windowEdges(windowControl) : [];
    tree.root = {
      ...base,
      drop: drops.files,
      children: [...(base.children ?? []), ...edges, ...portals],
    };
  }
  /**
   * Uses the Theme the appearance names. While it does not load the Editor keeps the Theme it
   * shows, its last colors when it broke while in use, and Glacier when its file went while in
   * use; one Toast tells of it until it loads.
   */
  function pickTheme() {
    const wanted = appearance.theme;
    const entry = findTheme(wanted);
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
  /** Tells, once a session, that the preferences cannot be saved. */
  function notSaved() {
    if (toldNotSaved) return;
    toldNotSaved = true;
    toast({ kind: "error", text: (m) => m.settings.notSaved });
  }
  /** Applies `change` at once, then writes it to the preferences unless `persist` is false. */
  async function setAppearance(change: Partial<Appearance>, persist = true): Promise<undefined> {
    appearance = { ...appearance, ...change };
    pickTheme();
    // A Theme, Density, UI scale or Reduce Motion change lands at once, without transitions.
    tree?.motion.snapAll();
    rebuild();
    if (!persist || !preferences) return;
    for (const [key, value] of Object.entries(change)) {
      if (await preferences.writeSetting("appearance", key, value)) {
        storedTable = { ...storedTable, [key]: value };
      } else {
        notSaved();
      }
    }
  }
  const store = (): UserPreferenceStore => {
    if (!preferences)
      throw new Error("This Editor has no user config directory to keep Themes in.");
    return preferences;
  };

  /** The `[appearance]` table as last read or written, so a reload applies only the keys an edit changed. */
  let storedTable: JsonObject = {};
  let unwatch: Optional<() => void>;
  /** Rereads the Theme files, and applies the appearance keys an edit of the settings changed. */
  async function reload(from: UserPreferenceStore) {
    const [settings, files] = await Promise.all([
      from.readSettings().catch(() => ({})),
      from.listThemes().catch(() => []),
      loadKeymap(from),
      layouts.load(),
    ]);
    themes = resolveThemeCatalog(BUILTIN_THEMES, files);
    warnConflicts();
    // shortcut: a file that does not parse reads as empty, so an empty read changes nothing; a
    // deleted file keeps the appearance until the next start.
    if (Object.keys(settings).length === 0) return setAppearance({}, false);
    viewport.load(settings);
    const table = appearanceTable(settings);
    const stored = storedAppearance(settings);
    const changed = (Object.keys(defaultAppearance) as (keyof Appearance)[]).filter(
      (key) => JSON.stringify(table[key]) !== JSON.stringify(storedTable[key]),
    );
    storedTable = table;
    if (changed.includes("language")) {
      session = undefined;
      warnUnknownLanguage(settings, stored);
    }
    const change = Object.fromEntries(
      changed.map((key) => [key, stored[key] ?? defaultAppearance[key]]),
    );
    return setAppearance(change, false);
  }

  /** The user's Shortcuts by command id, from `keymap.toml`; each replaces the command's own. */
  let userKeys: Readonly<Record<string, readonly string[]>> = {};
  /** The keymap.toml problems a Toast told of, so a reload tells only of new ones. */
  let toldKeymap = new Set<string>();
  async function loadKeymap(from: UserPreferenceStore) {
    const doc = await from.readSettings("keymap").catch(() => ({}));
    const { bindings, problems } = readKeymap(doc, (id) => registry.get(id) !== undefined);
    userKeys = bindings;
    const told = new Set<string>();
    for (const problem of problems) {
      const at = JSON.stringify(problem);
      told.add(at);
      if (toldKeymap.has(at)) continue;
      toast({
        kind: "warning",
        text: (m) =>
          problem.kind === "unknown-command"
            ? m.settings.keymapUnknownCommand({ id: problem.id })
            : m.settings.keymapBadShortcut({ id: problem.id, chord: problem.chord }),
      });
    }
    toldKeymap = told;
  }
  const keysOf = (command: EditorCommand<never>): readonly string[] =>
    userKeys[command.id] ?? command.keys ?? [];
  /** Warnings for the Editor's log that are not Toasts, such as Shortcut conflicts. */
  const toWarn: ((m: Messages) => string)[] = [];
  /** The Shortcut conflicts the log told of, so a reload tells only of new ones. */
  let toldConflicts = new Set<string>();
  /** Logs each new pair of commands on one Shortcut whose When Clauses can both hold. */
  function warnConflicts() {
    const bindings = registry.list().map((c) => ({ id: c.id, keys: keysOf(c), when: c.when }));
    const told = new Set<string>();
    for (const { chord, ids } of keymapConflicts(bindings)) {
      const at = `${chord} ${ids.join(" ")}`;
      told.add(at);
      if (toldConflicts.has(at)) continue;
      const [first, second] = ids.map((id) => {
        const title = registry.get(id)?.title;
        return (m: Messages) => `${title?.(m) ?? id} (${id})`;
      }) as [(m: Messages) => string, (m: Messages) => string];
      toWarn.push((m) =>
        m.settings.keymapConflictWarning({ chord, first: first(m), second: second(m) }),
      );
    }
    toldConflicts = told;
  }
  /** Writes `[bindings]` of keymap.toml for `id`, or removes it for nothing. */
  async function writeKeys(id: string, keys: Optional<readonly string[]>): Promise<undefined> {
    const { [id]: _, ...others } = userKeys;
    userKeys = keys === undefined ? others : { ...others, [id]: keys };
    // Tooltips show the Shortcuts in effect.
    rebuild();
    const written = await preferences?.writeSetting("bindings", id, keys && [...keys], "keymap");
    if (written === false) notSaved();
    return undefined;
  }

  /** Whether a field's commit is running, whose own commands commit nothing more. */
  let committing = false;
  /** Commits the field being edited, as Enter does, before a command runs. */
  function commitField() {
    const ui = controller();
    if (committing || !tree || !ui) return;
    committing = true;
    try {
      ui.submitText(tree);
    } finally {
      committing = false;
    }
  }

  /** The ids last run from the Palette, newest first, as `history.toml` keeps them. */
  let recent: readonly string[] = [];
  const palette = createPalette({
    get registry() {
      return registry;
    },
    keysOf,
    recent: () => recent,
    run(id) {
      recent = [id, ...recent.filter((r) => r !== id)].slice(0, 50);
      void preferences?.writeSetting("palette", "recent", [...recent], "history");
      void registry.run(id, undefined, "palette", true);
    },
    rebuild: () => rebuild(),
    reveal: (index) => tree?.scrollToIndex(PALETTE_LIST, index),
    widthOf: (id) => tree?.findLayout(id)?.width,
    focus(id) {
      if (tree?.findLayout(id)) controller()?.focus(tree, id, controller()?.state.modality);
    },
    prefixed(prefix) {
      const run = (id: string, args?: JsonObject) => registry.run(id, args, "palette", true);
      if (prefix === "#") {
        return assetBrowser.quickOpen().map((item) => ({
          ...item,
          value: () => void run("assets.quick-open", item.value),
        }));
      }
      const index = lastWorldIndex();
      if (!index) return [];
      return index.selectable.map((sceneId) => ({
        id: sceneId,
        label: sceneId,
        icon: kindIcon(index.componentsOf(index.entityOf(sceneId) as number)),
        async value() {
          await run("selection.set", { entities: [sceneId] });
          if (!onStart()) void run("viewport.frame-selection");
        },
      }));
    },
  });
  const defaults = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
  const feedback = createFeedback(
    () => runtime?.clock() ?? 0,
    defaults.motion.delay,
    defaults.motion.exit.durationMs,
  );
  const menus = createMenus({
    get registry() {
      return registry;
    },
    keysOf,
    rebuild: () => rebuild(),
    focus(id) {
      const ui = controller();
      if (tree && ui) ui.focus(tree, id, "pointer");
    },
    pick: (x, y) => tree?.pick(x, y)?.id,
    now: () => runtime?.clock() ?? 0,
    fade: (id, open) => void tree?.motion.presence(id, open),
  });
  const systemName = (): string => LANGUAGE_NAMES[systemLocale as PublishedLocale] ?? systemLocale;
  /** The View menu's Language choices, which the Settings dropdown lists too. */
  const languageEntries = () =>
    (["system", ...PUBLISHED] as const).map((language) => ({
      command: "view.language",
      key: language,
      args: { language },
      label: (m: Messages) =>
        language === "system"
          ? m.settings.languageSystem({ name: systemName() })
          : LANGUAGE_NAMES[language],
      checked: () => appearance.language === language,
    }));
  const settings = createSettings({
    get registry() {
      return registry;
    },
    menus,
    appearance: () => appearance,
    themes: () => themes,
    languages: languageEntries,
    surface: () => surface(),
    keysOf,
    rebound: (id) => id in userKeys,
    viewport: () => viewport.state(),
    focusGameView: () => focusGameView,
    feed,
    upscalingError: () => upscalingError,
    rebuild: () => rebuild(),
  });
  /** Toasts not yet written to the Editor App's log, which keeps each one after it closes. */
  const toLog: Toast[] = [];
  const toast = (given: Toast) => {
    feedback.toast(given);
    toLog.push(given);
    rebuild();
  };
  /** The Main Menu as the header's button and `menu.open` open it. */
  const mainMenuSpec = () =>
    ({
      entries: mainMenu(languageEntries(), layouts.menu(), projects?.menu()),
      placement: "bottom-start",
      offset: 4,
      source: "menu",
    }) as const;
  const mainMenuButton = menus.button(mainMenuSpec);
  const projectMenuButton = menus.button(
    () =>
      ({
        entries: [
          {
            submenu: "recent-projects",
            title: (m: Messages) => m.menus.recentProjects,
            items: projects?.menu() ?? [],
          },
          "-",
          ...PROJECT_MENU.map((command) => ({ command })),
        ],
        placement: "bottom-start",
        offset: 4,
        source: "menu",
      }) as const,
  );
  /** The Host Methods the edited App's Host answers, as its rpc.discover lists them. */
  let hostCan = new Set<string>();
  const readHost = () =>
    client(edited)
      .call("rpc.discover")
      .then(({ methods }) => {
        hostCan = new Set(methods.map((m) => m.name).filter((n) => n.startsWith("host.")));
        rebuild();
      })
      .catch(() => {});
  /** The native window, while the Host has one; read again as the Editor's window changes. */
  let nativeWindow: Optional<{ readonly maximized: boolean }>;
  const readWindow = () =>
    client(edited)
      .call("host.window", {})
      .then(({ maximized }) => {
        nativeWindow = { maximized };
        rebuild();
      })
      .catch(() => {});
  // The controls show only while the Host answers host.window, so it has host.window_control too.
  // Close quits as app.quit does, asking first about a Scene with unsaved changes.
  const windowControl = (action: WindowAction, edge?: WindowEdge) =>
    action === "close"
      ? void registry.run("app.quit", undefined, "button", true)
      : void client(edited)
          .call("host.window_control", { action, ...(edge && { edge }) })
          .then(readWindow)
          .catch(() => {});
  const status = (given: (m: Messages) => string) => {
    feedback.status(given);
    receiptId++;
    receiptAt = now();
    rebuild();
  };
  /** A stored language the Editor does not have is read as `system`, with a warning. */
  const warnUnknownLanguage = (settings: JsonObject, stored: Partial<Appearance>) => {
    const { language } = appearanceTable(settings);
    if (language === undefined || stored.language !== undefined) return;
    const value = typeof language === "string" ? language : JSON.stringify(language);
    toast({ kind: "warning", text: (m) => m.settings.unknownLanguage({ value }) });
  };

  /** The Asset Selection's Active Asset Path, and whether it changed after the Selection did. */
  let activeAsset: Optional<string>;
  let assetsLast = false;
  /** The App whose World the Panels show and edit: main, or the Play App while playing. */
  const world = () => (play.state === "stopped" ? edited : PLAY_APP);
  /** main's Entities, read again once its structure changed. */
  const mainIndex = entityIndexReader(
    (method, params) => callApp(edited, method, params),
    () => cache,
    () => rebuild(),
  );
  /** The Play App's Entities, which the Panels show while playing; each Play starts a new one. */
  const playIndexReader = () =>
    entityIndexReader(
      (method, params) => callApp(PLAY_APP, method, params),
      () => playLog(),
      () => rebuild(),
    );
  let playIndex = playIndexReader();
  /** The shown World's Entity index, as of its last structural change. */
  const worldIndex = () => (world() === edited ? mainIndex : playIndex).index();
  /** The shown World's index last read, for what is drawn each frame. */
  const lastWorldIndex = () => (world() === edited ? mainIndex : playIndex).last;
  const selection = createSelectionModel({
    index: worldIndex,
    changed: () => {
      assetsLast = false;
      rebuild();
    },
    shown: () => hierarchy.shown(),
  });
  /** main's Selection while playing, which Stop gives back. */
  let mainSelection: Selection = NO_SELECTION;
  const undo = createUndoStack({
    apply: (ops) => client(edited).call("world.apply", { ops }),
    selection: selection.store,
  });
  /**
   * Edit gestures on the Play App while playing: only a cancel takes one back, none enters main's
   * Undo. Asset files are main's, so their writes go on main's Undo even while playing.
   */
  const playUndo = createUndoStack({
    apply: (ops) => client(PLAY_APP).call("world.apply", { ops }),
    selection: selection.store,
    files: undo,
  });
  const registry = createCommandRegistry(() => {
    const target = world();
    const groups = target === edited ? undo : playUndo;
    return {
      selection: selection.store,
      undo: groups,
      world: target,
      async call(appId, method, params) {
        const result = await client(appId).call(method, params as never);
        // Writes to the shown World join its groups; the Play App's go with it on Stop.
        if (appId === target && Array.isArray((result as Partial<Applied>)?.inverse))
          groups.record(result as Applied);
        return result;
      },
      quickPick: (spec) => palette.quickPick(spec),
      inputBox: (spec) => palette.inputBox(spec),
      status,
      toast,
    };
  }, commitField);
  const sceneSession = createSceneSession({
    get project() {
      return opened?.path;
    },
    startedFrom: () => startedFrom,
    recovery: projectRecovery,
    call: (method, params) => client(edited).call(method as never, params as never),
    undo,
    cancelGestures: () => cancelGestures(),
    selection: selection.store,
    toast,
    rebuild: () => rebuild(),
  });
  sceneSession.register(registry);
  /**
   * Cancels every gesture under way, on main and on the Play App, before what it edits is gone or
   * no longer shown; resolves once its values are written back.
   */
  const cancelGestures = async (): Promise<void> => {
    if (tree) controller()?.cancelGesture(tree);
    await Promise.all([undo.cancel(), playUndo.cancel()]);
  };
  const callApp = (appId: string, method: string, params?: unknown) =>
    client(appId).call(method as never, params as never);
  /** Whether Play brought Game to the front of the Viewport's group, which Stop then undoes. */
  let broughtGame = false;
  const sharedGroup = () => {
    const layout = dock.layout;
    const g = layout && groupOf(layout, "game");
    return g && g === groupOf(layout, "viewport") ? g : undefined;
  };
  /** The `[play] focusGameView` setting: whether Play brings Game to the front. */
  let focusGameView = true;
  const play = createPlay({
    call: callApp,
    changed: () => rebuild(),
    leaving: cancelGestures,
    started() {
      void cancelGestures();
      mainSelection = selection.store.current;
      // What the last Play App held is gone with it: its Entities never show in this one.
      playCache = undefined;
      playIndex = playIndexReader();
      playUndo.clear();
      inspector.stale();
      const g = sharedGroup();
      if (!focusGameView || !g || g.active === "game") return;
      dock.show("game");
      broughtGame = true;
    },
    stopped() {
      void cancelGestures();
      playUndo.clear();
      selection.store.set(mainSelection);
      inspector.stale();
      if (broughtGame && sharedGroup()?.active === "game") dock.show("viewport");
      broughtGame = false;
    },
  });
  const gameView = createGameView({
    play: () => play.state,
    call: callApp,
    surface: () => surface(),
    rebuild: () => rebuild(),
  });
  const surface = () => {
    const ui = controller();
    return tree && ui ? { tree, controller: ui } : undefined;
  };
  /** What the Editor knows of the Play App, its log and World, made on the first Play. */
  let playCache: Optional<ProtocolCache>;
  const playLog = () => {
    playCache ??= createProtocolCache(client(PLAY_APP), (gone) => {
      if (world() === PLAY_APP) {
        selection.prune(gone);
        inspector.stale();
        viewport.stale();
      }
      rebuild();
    });
    return playCache;
  };
  /** The Editor App's own log, read through its own endpoint as any client would. */
  let editorCache: Optional<ProtocolCache>;
  const editorLog = () => {
    editorCache ??= createProtocolCache(client(EDITOR_APP), () => rebuild());
    return editorCache;
  };
  const logPanel = createConsole({
    cache: (source) => (source === "play" ? playLog() : source === "editor" ? editorLog() : cache),
    playing: () => play.state !== "stopped",
    surface,
    rebuild,
    requestFrame: () => redraw?.(),
  });
  const hierarchy = createHierarchy({
    selection: selection.store,
    index: () => {
      // Reads the index again once the shown App's structure changed; the read rebuilds the UI.
      void worldIndex().catch(() => {});
      return lastWorldIndex();
    },
    call: (method, params) => callApp(world(), method, params),
    playing: () => world() === PLAY_APP,
    store: projectHierarchy,
    surface,
    menus,
    undo,
    rebuild,
    requestFrame: () => redraw?.(),
  });
  const assetBrowser = createAssetBrowser({
    call: (method, params) => client(edited).call(method as never, params as never),
    surface,
    menus,
    rebuild,
    requestFrame: () => redraw?.(),
    changed(next) {
      activeAsset = next.active ?? undefined;
      assetsLast = true;
    },
    can: (method) => hostCan.has(method),
    importFiles: (paths, folder) => drops.importFiles(paths, folder),
    store: projectAssets,
    filesChanged: (paths) => inspector.filesChanged(paths),
  });
  const drops = createDrops({
    call: (method, params) => client(edited).call(method as never, params as never),
    run: (id, args) => registry.run(id, args, "drop", false),
    undo,
    status,
    toast,
    folder: () => assetBrowser.folder(),
    surface,
    tokens: () => tokens,
  });
  const viewport = createViewport({
    call: callApp,
    selection: () => selection.store.current,
    index: worldIndex,
    lastIndex: lastWorldIndex,
    entities: () => (world() === edited ? cache : playLog()).hierarchy,
    surface,
    rebuild,
    requestFrame: () => redraw?.(),
    drop: (i) =>
      drops.viewport(
        i,
        (x, y) => viewport.dropPoint(i, x, y),
        () => {
          const cell = tree?.findKey(`viewport-cell-${i}`);
          const ui = controller();
          if (tree && ui && cell) ui.focus(tree, cell.id, "pointer");
        },
      ),
    play: () => play.state,
    preferences,
  });
  const fields = createFields({
    rebuild,
    surface,
    reverted: (field) => status((m) => m.inspector.reverted({ field })),
  });
  const gallery = createFieldGallery(fields, rebuild);
  const inspector = createInspector({
    call: callApp,
    world,
    selection: () => selection.store.current,
    asset: () => (assetsLast ? activeAsset : undefined),
    fields,
    menus,
    surface,
    rebuild,
    now,
    preferences,
    sceneName: (msg) => sceneSession.view()?.scene(msg),
  });
  const timeline = createTimeline({
    call: (method, params) => client(edited).call(method as never, params as never),
    selection: () => selection.store.current,
    undo,
    playing: () => play.state !== "stopped",
    game: (method, params) => callApp(PLAY_APP, method, params),
    surface,
    rebuild,
    requestFrame: () => redraw?.(),
  });
  const themeEditor = createThemeEditor({
    fields: createFields({ rebuild, surface }),
    theme: () => inUse,
    path: () => findTheme(inUse.id)?.path,
    isOpen: () => !dock.layout || groupOf(dock.layout, "theme-editor") !== undefined,
    run: (id, args) => registry.run(id, args, "button", false),
    inputBox: (spec) => palette.inputBox(spec),
    quickPick: (spec) => palette.quickPick(spec),
    validateId: (text) => newThemeReason(text),
    toast,
    rebuild: () => rebuild(),
  });
  const vfxGraph = createVfxGraph({
    call: (method, params) => client(edited).call(method as never, params as never),
    undo,
    fields: createFields({
      rebuild,
      surface,
      reverted: (field) => status((m) => m.inspector.reverted({ field })),
    }),
    surface,
    run: (id, source) => void registry.run(id, undefined, source, true),
    status,
    toast,
    rebuild,
    requestFrame: () => redraw?.(),
    now,
    store: projectVfxGraph,
  });
  const builds: Readonly<Record<string, Partial<PanelSpec>>> = {
    console: { build: logPanel.build, actions: logPanel.actions },
    hierarchy: { build: hierarchy.build, actions: hierarchy.actions, play: () => play.state },
    assets: { build: assetBrowser.build, actions: assetBrowser.actions },
    viewport: { build: viewport.build },
    game: { build: gameView.build, actions: gameView.actions },
    "field-gallery": { build: gallery.build },
    "theme-editor": { build: themeEditor.build },
    inspector: { build: inspector.build, actions: inspector.actions, play: () => play.state },
    timeline: { build: timeline.build },
    "vfx-graph": { build: vfxGraph.build },
  };
  const dock = createDock({
    panels: PANELS.map((p) => ({ ...p, ...builds[p.id] })),
    store: projectLayout,
    surface,
    rebuild,
    status,
    requestFrame: () => redraw?.(),
    menus,
  });
  dock.register(registry);
  const layouts = createLayouts({
    dock,
    preferences,
    known: (panel) => PANELS.some((p) => p.id === panel),
    quickPick: (spec) => palette.quickPick(spec),
    run: (id, args) => void registry.run(id, args, "button", true),
  });
  layouts.register(registry);
  logPanel.register(registry);
  hierarchy.register(registry);
  inspector.register(registry);
  assetBrowser.register(registry);
  vfxGraph.register(registry);
  viewport.register(registry);
  timeline.register(registry);
  selection.register(registry);
  registerDndCommands(registry, { edited, index: worldIndex });
  /** Moves the Editor's per-Project state to the Project opened: none for the Start Screen. */
  async function switchTo(next: Optional<OpenedProject>): Promise<void> {
    opened = next;
    // Another Project's main starts from its own start Scene.
    startedFrom = undefined;
    menus.close();
    undo.clear();
    selection.store.set(NO_SELECTION);
    assetBrowser.reset();
    await Promise.all([dock.load(), hierarchy.load(), vfxGraph.load(), assetBrowser.load()]);
    viewInfo.clear();
    if (next) void viewport.reset();
    await sceneSession.start();
    rebuild();
  }
  const projects =
    projectSession &&
    createProjects({
      session: projectSession,
      preferences,
      current: () => opened?.path,
      leaving: cancelGestures,
      switchTo,
      goOn: (ctx) => sceneSession.confirm(ctx),
      keys(id) {
        const command = registry.get(id);
        return command && keysOf(command)[0];
      },
      run: (id, args) => void registry.run(id, args, "button", true),
      rebuild: () => rebuild(),
      nativeFolder: () =>
        hostCan.has("host.pick_files")
          ? client(edited)
              .call("host.pick_files", { folder: true })
              .then(({ paths }) => paths[0])
          : undefined,
    });
  projects?.register(registry);
  registry.register({
    id: "project.reveal",
    title: (m) => m.commands.projectReveal,
    icon: "reveal",
    enabled: () =>
      opened?.path === undefined
        ? (m) => m.commands.requiresProject
        : hostCan.has("host.reveal")
          ? undefined
          : (m) => m.commands.requiresFileManager,
    async run(ctx) {
      await ctx.call(edited, "host.reveal", { path: "" });
    },
  });
  registry.register({
    id: "view.open-themes-folder",
    title: (m) => m.settings.openThemesFolder,
    icon: "reveal",
    enabled: () => (hostCan.has("host.reveal") ? undefined : (m) => m.commands.requiresFileManager),
    async run(ctx) {
      await ctx.call(edited, "host.reveal", { path: "", root: "themes" });
    },
  });
  registry.register({
    id: "app.quit",
    title: (m) => m.commands.appQuit,
    ask: async (ctx) => ((await sceneSession.confirm(ctx)) ? {} : undefined),
    async run() {
      await client(edited).call("host.window_control", { action: "close" });
    },
  });
  registry.register({
    id: "entity.create-empty",
    title: (m) => m.commands.entityCreateEmpty,
    icon: "entity",
    async run(ctx) {
      const sceneId = `entity-${crypto.randomUUID().slice(0, 8)}`;
      const applied = (await ctx.call(ctx.world, "world.apply", {
        ops: [{ op: "spawn", sceneId, components: { "icicle.Transform": {} } }],
      })) as Applied;
      ctx.selection.set(selectionOf([sceneId]));
      return { entity: applied.results[0]?.entity ?? null, sceneId };
    },
  });
  /** Undoes or redoes the last group, telling of a conflict with a Toast that offers to force it. */
  const undoing =
    (redo: boolean, force: boolean) =>
    async (ctx: CommandContext): Promise<undefined> => {
      try {
        const done = await (redo ? undo.redo(force) : undo.undo(force));
        // A group of file writes changes no World, so no Change Feed tells the Inspector.
        inspector.stale();
        if (done)
          ctx.status((m) => (redo ? m.commands.redid : m.commands.undid)({ label: done(m) }));
      } catch (e) {
        const label = redo ? undo.redoLabel : undo.undoLabel;
        if (!(e instanceof IcicleError) || e.kind !== "icicle.conflict" || !label) throw e;
        throw new CommandError(e.message, {
          kind: "error",
          text: (m) =>
            (redo ? m.commands.redoConflict : m.commands.undoConflict)({ label: label(m) }),
          detail: e.message,
          actions: [redo ? "edit.force-redo" : "edit.force-undo", "edit.cancel-force"],
        });
      }
    };
  // Play App writes are not on the stack, and main's would change a World not shown while playing.
  const playing = (m: Messages) => m.commands.availableWhileNotPlaying;
  const nothingToUndo = () =>
    play.state !== "stopped"
      ? playing
      : undo.canUndo
        ? undefined
        : (m: Messages) => m.commands.nothingToUndo;
  const nothingToRedo = () =>
    play.state !== "stopped"
      ? playing
      : undo.canRedo
        ? undefined
        : (m: Messages) => m.commands.nothingToRedo;
  registry.register({
    id: "edit.undo",
    title: (m) => {
      const label = undo.undoLabel;
      return label ? m.commands.undoGroup({ label: label(m) }) : m.commands.editUndo;
    },
    icon: "undo",
    enabled: nothingToUndo,
    run: undoing(false, false),
  });
  registry.register({
    id: "edit.redo",
    title: (m) => {
      const label = undo.redoLabel;
      return label ? m.commands.redoGroup({ label: label(m) }) : m.commands.editRedo;
    },
    icon: "redo",
    enabled: nothingToRedo,
    run: undoing(true, false),
  });
  registry.register({
    id: "edit.force-undo",
    title: (m) => m.commands.editForceUndo,
    palette: false,
    enabled: nothingToUndo,
    run: undoing(false, true),
  });
  registry.register({
    id: "edit.force-redo",
    title: (m) => m.commands.editForceRedo,
    palette: false,
    enabled: nothingToRedo,
    run: undoing(true, true),
  });
  registry.register({
    id: "edit.cancel-force",
    title: (m) => m.commands.editCancelForce,
    palette: false,
    // A Toast's button closes it; there is nothing else to do.
    run: () => undefined,
  });
  /** Why `id` names no Theme that loads. */
  const notUsable = (id: string): Optional<string> => {
    const entry = findTheme(id);
    if (entry?.definition) return undefined;
    const error = entry?.diagnostics.find((d) => d.severity === "error");
    if (!error) return `must be a Theme id that editor.state lists, not "${id}"`;
    const at = error.path === "" ? "" : `${error.path}: `;
    return `is the Theme "${id}", which does not load: ${at}${error.message}`;
  };
  const newThemeId = (id: string): Optional<string> =>
    THEME_ID.test(id) && !builtinTheme(id)
      ? undefined
      : `must be lowercase letters, digits and hyphens, and not a built-in Theme id, not "${id}"`;
  /** Why the user cannot name a new Theme `id`, as the input box asking for it tells. */
  const newThemeReason = (id: string): Optional<(m: Messages) => string> =>
    newThemeId(id) !== undefined
      ? (m) => m.commands.themeIdInvalid
      : findTheme(id)
        ? (m) => m.commands.themeExists({ id })
        : undefined;
  const userThemeId = (id: string): Optional<string> =>
    themes.some((e) => e.source === "user" && e.id === id)
      ? undefined
      : `must be the id of a user Theme, not "${id}"`;
  registry.register({
    id: "view.theme",
    title: (m) => m.commands.viewTheme,
    icon: "theme",
    params: schema.object({
      theme: checkedId(notUsable),
      persist: schema.optional(schema.boolean()),
    }),
    ask(ctx) {
      const before = appearance.theme;
      return ctx.quickPick({
        placeholder: (m) => m.commands.searchThemes,
        activeId: appearance.theme,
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
        onActive: ({ theme }) => void setAppearance({ theme }, false),
        onCancel: () => void setAppearance({ theme: before }, false),
      });
    },
    async run(ctx, { theme, persist }: { theme: string; persist?: Optional<boolean> }) {
      const name = findTheme(theme)?.name ?? theme;
      ctx.status((m) => m.commands.themeReceipt({ name }));
      await setAppearance({ theme }, persist);
    },
  });
  registry.register({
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
      if (findTheme(id))
        throw new Error(`The Theme "${id}" already exists; view.save-theme changes it.`);
      const source = findTheme(from ?? inUse.id)?.definition ?? inUse;
      const path = await store().writeTheme(id, themeFileText({ ...source, name: id }));
      await reload(store());
      await setAppearance({ theme: id });
      return { path };
    },
  });
  registry.register({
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
      const file = (await store().listThemes()).find((f) => f.id === id);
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
      const path = await store().writeTheme(id, tomlText(written));
      await reload(store());
      const saved = findTheme(id);
      const diagnostics = (saved?.diagnostics ?? []) as unknown as JsonValue;
      return { path, status: saved?.status ?? "broken", diagnostics };
    },
  });
  registry.register({
    id: "view.edit-theme",
    title: (m) => m.commands.viewEditTheme,
    icon: "theme-editor",
    params: schema.object({ theme: schema.optional(checkedId(notUsable)) }),
    async run(_ctx, { theme }: { theme?: Optional<string> }) {
      if (theme !== undefined && theme !== inUse.id) await setAppearance({ theme });
      const opened = await registry.run("panel.focus.theme-editor", undefined, "button", false);
      if (!opened.ok) throw new Error(opened.message);
    },
  });
  registry.register({
    id: "view.delete-theme",
    title: (m) => m.commands.viewDeleteTheme,
    palette: false,
    params: schema.object({ id: checkedId(userThemeId) }),
    async run(_ctx, { id }: { id: string }) {
      if (appearance.theme === id) await setAppearance({ theme: DEFAULT_THEME_ID });
      await store().deleteTheme(id);
      await reload(store());
    },
  });
  registry.register({
    id: "view.language",
    title: (m) => m.commands.viewLanguage,
    params: schema.object({
      language: schema.enum("system", ...PUBLISHED),
      persist: schema.optional(schema.boolean()),
    }),
    ask: (ctx) =>
      ctx.quickPick({
        placeholder: (m) => m.commands.searchLanguages,
        activeId: appearance.language,
        items: [
          {
            id: "system",
            value: { language: "system" as LanguagePreference },
            label: (m) =>
              m.settings.languageSystem({
                name: LANGUAGE_NAMES[systemLocale as PublishedLocale] ?? systemLocale,
              }),
          },
          ...PUBLISHED.map((id) => ({
            id,
            label: LANGUAGE_NAMES[id],
            value: { language: id as LanguagePreference },
          })),
        ],
      }),
    run(
      _ctx,
      { language, persist }: { language: LanguagePreference; persist?: Optional<boolean> },
    ) {
      session = undefined;
      return setAppearance({ language }, persist);
    },
  });
  registry.register({
    id: "view.density",
    title: (m) => m.commands.viewDensity,
    checked: () => appearance.density === "compact",
    params: schema.object({ density: schema.optional(schema.enum(...DENSITIES)) }),
    run: (_ctx, { density }: { density?: Optional<Density> }) =>
      setAppearance({
        density: density ?? (appearance.density === "default" ? "compact" : "default"),
      }),
  });
  registry.register({
    id: "view.ui-scale",
    title: (m) => m.commands.viewUiScale,
    params: schema.object({ scale: schema.enum(...UI_SCALES) }),
    ask: (ctx) =>
      ctx.quickPick({
        placeholder: (m) => m.commands.searchUiScales,
        activeId: String(appearance.uiScale),
        items: UI_SCALES.map((scale) => ({
          id: String(scale),
          label: (m: Messages) => m.shell.uiScale({ ratio: scale }),
          value: { scale },
        })),
      }),
    run: (_ctx, { scale }: { scale: number }) => setAppearance({ uiScale: scale }),
  });
  registry.register({
    id: "view.reduce-motion",
    title: (m) => m.commands.viewReduceMotion,
    checked: () => appearance.reduceMotion,
    params: schema.object({ enabled: schema.optional(schema.boolean()) }),
    run: (_ctx, { enabled }: { enabled?: Optional<boolean> }) =>
      setAppearance({ reduceMotion: enabled ?? !appearance.reduceMotion }),
  });
  registry.register({
    id: "palette.open",
    title: (m) => m.commands.paletteOpen,
    icon: "search",
    params: schema.object({ query: schema.optional(schema.string()) }),
    run: (_ctx, { query }: { query?: Optional<string> }) =>
      palette.open(query ?? "", contextKeys()),
  });
  registry.register({
    id: "menu.open",
    title: (m) => m.commands.menuOpen,
    params: schema.object({ path: schema.optional(schema.array(schema.string())) }),
    run(_ctx, { path }: { path?: Optional<string[]> }) {
      menus.open({ ...mainMenuSpec(), anchor: MAIN_MENU_BUTTON, keyboard: true, path });
    },
  });
  play.register(registry);
  registry.register({
    id: "play.toggle-focus-game-view",
    title: (m) => m.commands.playFocusGameView,
    params: schema.object({ enabled: schema.optional(schema.boolean()) }),
    checked: () => focusGameView,
    run(_ctx, { enabled }: { enabled?: Optional<boolean> }) {
      focusGameView = enabled ?? !focusGameView;
      void preferences?.writeSetting("play", "focusGameView", focusGameView);
      rebuild();
    },
  });
  gameView.register(registry);
  /** Why main last refused an upscaling request; it never falls back to another upscaler. */
  let upscalingError: Optional<string>;
  registry.register({
    id: "viewport.upscaling",
    title: (m) => m.commands.viewportUpscaling,
    palette: false,
    params: schema.object({
      enabled: schema.optional(schema.boolean()),
      backend: schema.optional(schema.enum(...UPSCALER_CHOICES)),
      quality: schema.optional(schema.enum(...UPSCALE_QUALITIES)),
    }),
    async run(
      ctx,
      args: { enabled?: Optional<boolean>; backend?: Optional<string>; quality?: Optional<string> },
    ) {
      const now = feed.upscaling;
      try {
        await ctx.call(edited, "render.set_upscaling", {
          window: "main",
          enabled: args.enabled ?? now?.enabled ?? true,
          backend: args.backend ?? now?.backend ?? "auto",
          quality: args.quality ?? now?.quality ?? "quality",
        });
        upscalingError = undefined;
      } catch (e) {
        upscalingError = (e as Error).message;
        throw e;
      } finally {
        await feed.pull().catch(() => {});
        rebuild();
      }
    },
  });
  registry.register({
    id: "settings.open",
    title: (m) => m.commands.settingsOpen,
    icon: "settings",
    params: schema.object({ page: schema.optional(schema.enum(...SETTINGS_PAGES)) }),
    run: (_ctx, { page }: { page?: Optional<SettingsPage> }) => settings.open(page),
  });
  registry.register({
    id: "keymap.open",
    title: (m) => m.commands.keymapOpen,
    icon: "keyboard",
    run: () => settings.open("keymap"),
  });
  const commandId = checkedId((id) =>
    registry.get(id)
      ? undefined
      : `must be an Editor Command id that editor.commands lists, not "${id}"`,
  );
  const chord = checkedId((written) =>
    parseChord(written)
      ? undefined
      : `must be a Shortcut written as [Ctrl+][Alt+][Shift+][Meta+]<Key>, not "${written}"`,
  );
  registry.register({
    id: "keymap.set",
    title: (m) => m.commands.keymapSet,
    palette: false,
    params: schema.object({ command: commandId, keys: schema.array(chord) }),
    run: (_ctx, { command, keys }: { command: string; keys: string[] }) =>
      writeKeys(
        command,
        keys.map((k) => parseChord(k) as string),
      ),
  });
  registry.register({
    id: "keymap.reset",
    title: (m) => m.commands.keymapReset,
    params: schema.object({ command: schema.optional(commandId) }),
    async run(_ctx, { command }: { command?: Optional<string> }) {
      for (const id of command === undefined ? Object.keys(userKeys) : [command]) {
        await writeKeys(id, undefined);
      }
    },
  });

  /** While the Palette is open, the Panel it was opened over. */
  const openedOver = (): Optional<string> => {
    const panel = palette.keys?.focusedPanel;
    return typeof panel === "string" && panel !== "none" ? panel : undefined;
  };
  const state = (): EditorState => ({
    selection: { entities: selection.store.current.ids, active: selection.store.current.active },
    ...sceneSession.state(),
    layout: layouts.state(),
    recentProjects: projects?.state() ?? [],
    play: play.state,
    ...viewport.state(),
    locale: { active: activeLocale(), preference: appearance.language, available: PUBLISHED },
    theme: {
      active: inUse.id,
      density: appearance.density,
      uiScale: appearance.uiScale,
      reduceMotion: appearance.reduceMotion,
      available: themes.map(availableTheme),
    },
    focus: {
      panel: openedOver() ?? (tree && controller()?.focusedPanel(tree)) ?? null,
      popup: palette.popup ?? menus.popup ?? (settings.isOpen ? "modal" : null),
    },
    assetSelection: assetBrowser.selected(),
    undo: {
      canUndo: undo.canUndo,
      canRedo: undo.canRedo,
      ...(undo.undoLabel && { undoLabel: undo.undoLabel(enUS) }),
      ...(undo.redoLabel && { redoLabel: undo.redoLabel(enUS) }),
      depth: undo.depth,
    },
    status: feedback.receipt?.(enUS) ?? null,
    context: contextKeys(),
    toasts: feedback.toasts.map(({ id, count, toast: { kind, text, detail, actions = [] } }) => ({
      id,
      kind,
      text: text(enUS),
      ...(detail !== undefined && { detail: typeof detail === "string" ? detail : detail(enUS) }),
      actions,
      ...(count > 1 && { count }),
    })),
  });

  const commands = (): EditorCommandInfo[] => {
    const ctx = registry.context("protocol", false);
    return registry.list().map((command) => {
      const disabled = command.enabled?.(ctx);
      const checked = command.checked?.(ctx);
      const description = command.description?.(enUS);
      return {
        id: command.id,
        title: command.title(enUS),
        ...(description !== undefined && { description }),
        category: commandCategory(command.id) as string,
        keys: keysOf(command),
        ...(command.when !== undefined && { when: command.when }),
        enabled: disabled === undefined,
        ...(disabled && { disabledReason: disabled(enUS) }),
        ...(checked !== undefined && { checked }),
        ...(command.params && { params: command.params.json }),
      };
    });
  };

  /** The Context Keys When Clauses read, as the Editor is now. */
  const contextKeys = (): ContextKeys => {
    const input = controller()?.state;
    const focused = input?.focusedId == null ? undefined : tree?.findNode(input.focusedId);
    const role = focused?.role;
    const shown = world() === edited ? undo : playUndo;
    return {
      focusedPanel: openedOver() ?? (tree && controller()?.focusedPanel(tree)) ?? "none",
      textInputFocus: focused?.textInput !== undefined,
      listFocus: ["list", "listitem", "tree", "treeitem", "grid", "gridcell"].includes(role ?? ""),
      popupOpen: palette.popup !== null || menus.popup !== null,
      modalOpen: settings.isOpen,
      gesture: input?.capturedId != null || input?.drag != null,
      ...sceneSession.contextKeys(),
      ...(onStart() && { sceneOpen: false }),
      playState: play.state,
      inputToGame: gameView.inputToGame,
      selectionCount: selection.store.current.ids.length,
      ...viewport.contextKeys(),
      canUndo: shown.canUndo,
      canRedo: shown.canRedo,
    };
  };
  /**
   * Runs the command `chord` is bound to in one stage of key dispatch, if any; a held key's
   * repeats run only a repeatable one, and the others take them without running.
   */
  const runShortcut = (chord: string, panelStage: boolean, repeat: boolean): boolean => {
    const bindings = registry.list().map((command) => ({
      id: command.id,
      keys: keysOf(command),
      when: command.when,
      user: command.id in userKeys,
    }));
    const id = resolveShortcut(bindings, chord, contextKeys(), panelStage);
    if (id === undefined) return false;
    if (repeat && registry.get(id)?.repeat !== true) return true;
    void registry.run(id, undefined, "key", true);
    return true;
  };

  return definePlugin({
    name: "icicle.editor",
    requires: [UiPlugin],
    register: [
      defineSystem({
        id: "icicle.editor.dock",
        on: Update,
        edit: "run",
        params: { time: res(Time) },
        run({ time }) {
          menus.frame();
          if (onStart()) return;
          dock.frame((h) => h - chrome);
          themeEditor.frame();
          logPanel.frame();
          hierarchy.frame();
          inspector.frame();
          assetBrowser.frame();
          vfxGraph.frame();
          viewport.frame(time.dt, time.elapsed * 1000);
          timeline.frame(time.dt);
          drops.frame(
            (i) => WINDOWS[i] as string,
            (i, x, y) => viewport.dropPoint(i, x, y),
            async (i, x, y) => {
              const entity = (await viewport.pickAt(i, x, y))?.entity ?? undefined;
              if (entity === undefined) return undefined;
              return { entity, derived: (await worldIndex()).promoted(entity) !== entity };
            },
          );
        },
      }),
      defineSystem({
        id: "icicle.editor.feedback",
        on: Update,
        params: { log: logger() },
        run({ log }) {
          for (const warning of toWarn.splice(0)) log.warn(warning(enUS));
          for (const { kind, text, detail } of toLog.splice(0)) {
            const shown = typeof detail === "function" ? detail(enUS) : detail;
            log[kind === "warning" ? "warn" : kind](
              shown === undefined ? text(enUS) : `${text(enUS)}\n${shown}`,
            );
          }
          if (feedback.tick()) rebuild();
        },
      }),
      defineMethod({
        id: "editor.state",
        summary:
          "Reads the Editor's client state: the Selection by Scene Id and its Active Entity, the Project and the Scene with whether it has unsaved changes, Play state, tool, transform space, the Windows the Viewport shows, the locale, the Theme, the focused Panel and open overlay, the Asset Selection, the Undo Groups, the status receipt and the Toasts, texts in en-US.",
        effect: "read",
        params: schema.empty(),
        result: schema.raw<EditorState>({ type: "object" }),
        handle: state,
      }),
      defineMethod({
        id: "editor.commands",
        summary:
          "Lists the Editor Commands in registration order, each with its en-US title, category, Shortcuts in effect, When Clause, whether it is enabled and why not, and its args Schema.",
        effect: "read",
        params: schema.empty(),
        result: schema.raw<readonly EditorCommandInfo[]>({ type: "array" }),
        handle: commands,
      }),
      defineMethod({
        id: "editor.theme",
        summary:
          "Reads a Theme in full, the one in use unless id names another: its seeds (accent and highlight as oklch() text), the color tokens it overrides and every color token as #rrggbbaa, its contrast report and its diagnostics; fails with editor.unknown_theme.",
        effect: "read",
        params: schema.object({ id: schema.optional(schema.string()) }),
        result: schema.raw<EditorThemeInfo>({ type: "object" }),
        handle({ id = inUse.id }) {
          const entry = findTheme(id);
          // The draft the Theme Editor shows, unless another Theme is asked for.
          const draft = themeEditor.shown();
          if (entry && id === draft.id && themeEditor.unsaved) {
            return {
              ...themeInfo({ ...entry, name: draft.name, definition: draft }),
              unsaved: true,
            };
          }
          if (!entry) {
            throw new IcicleError(
              "editor.unknown_theme",
              `No Theme "${id}"; editor.state lists them.`,
            );
          }
          return themeInfo(entry);
        },
      }),
      defineMethod({
        id: "editor.ui_tree",
        summary:
          "Reads the Editor's UI as laid out: nodes with a role, name, content or input, each with its id, role, en-US or data name, rect in logical pixels of the Editor's main Window (times scale for editor.input coordinates), states, what its Tooltip says and UI Layer; Portals after the base tree; from root and depth levels deep when given.",
        effect: "read",
        params: schema.object({
          root: schema.optional(schema.string()),
          depth: schema.optional(schema.integer()),
        }),
        result: schema.raw<EditorUiTree>({ type: "object" }),
        handle({ root, depth }) {
          if (!tree || !runtime)
            throw new IcicleError("icicle.bad_state", "The Editor has not started.");
          tree.layout(runtime.atlas.engine);
          const nodes = describeUiTree(tree, controller(), {
            ...(root !== undefined && { root }),
            ...(depth !== undefined && { depth }),
          });
          if (nodes === null) {
            throw new IcicleError(
              "icicle.not_found",
              `No UI node "${root}"; editor.ui_tree lists them.`,
            );
          }
          return { scale: tree.scale, nodes };
        },
      }),
      defineMethod({
        id: "editor.input",
        summary:
          "Queues pointer, wheel, key, text, IME, file drop and focus events for the Editor's next frame, which dispatches them along the same path as the Host's: pointer coordinates are Window pixels (editor.ui_tree's rect times its scale), dx and dy a locked pointer's relative motion, window defaults to main, a press's buttons to its button. Returns how many events wait.",
        effect: "control",
        params: schema.object({ events: schema.array(inputEvent) }),
        result: schema.object({ queued: schema.integer() }),
        handle({ events }) {
          if (!runtime) throw new IcicleError("icicle.bad_state", "The Editor has not started.");
          // The params Schema checked each event against `inputEvent`.
          const checked = events as readonly SchemaValue<typeof inputEvent>[];
          return { queued: runtime.queueInput(checked.map(hostEvent)) };
        },
      }),
      defineMethod({
        id: "editor.run_command",
        summary:
          "Runs an Editor Command by id with its args, as a Shortcut, menu or the Palette would, ignoring its When Clause; fails with editor.unknown_command, editor.command_disabled, editor.invalid_args or editor.command_failed.",
        effect: "control",
        params: schema.object({
          id: schema.string(),
          args: schema.optional(schema.raw<JsonValue>({})),
          interactive: schema.optional(schema.boolean()),
        }),
        result: schema.raw<{ result?: Optional<JsonValue> }>({ type: "object" }),
        async handle({ id, args, interactive = false }) {
          const outcome = await registry.run(id, args, "protocol", interactive);
          if (!outcome.ok) throw new IcicleError(outcome.code, outcome.message);
          return outcome.result === undefined ? {} : { result: outcome.result };
        },
      }),
    ],
    async start({ world, onStep }) {
      if (preferences) {
        // Preferences that cannot be read leave the Editor on its defaults, never unable to start.
        const [settings, files, history] = await Promise.all([
          preferences.readSettings().catch((): JsonObject => ({})),
          preferences.listThemes().catch(() => []),
          preferences.readSettings("history").catch((): JsonObject => ({})),
          loadKeymap(preferences),
        ]);
        const ids = (history.palette as Optional<JsonObject>)?.recent;
        if (Array.isArray(ids)) recent = ids.filter((id) => typeof id === "string");
        const stored = storedAppearance(settings);
        appearance = { ...defaultAppearance, ...stored, ...overrides };
        storedTable = appearanceTable(settings);
        themes = resolveThemeCatalog(BUILTIN_THEMES, files);
        inspector.load(settings);
        viewport.load(settings);
        focusGameView = (settings.play as Optional<JsonObject>)?.focusGameView !== false;
        warnUnknownLanguage(settings, stored);
        unwatch = preferences.watch?.(() => void reload(preferences));
      }
      warnConflicts();
      pickTheme();
      redraw = () => world.resource(RedrawRequest)?.request();
      await Promise.all([dock.load(), hierarchy.load(), layouts.load(), assetBrowser.load()]);
      world.spawn(...uiHudCamera({ clear: "color", clearColor: [0, 0, 0, 1] }), [Transform, {}]);
      tree = new UiTree({ key: "shell" }, 0, 0, appearance.uiScale);
      tree.tooltipView = (tip) => tooltipView(tokens as DesignTokens, tip);
      runtime = world.resource(UiRuntime) as UiRuntime;
      const ui = new UiInteractionController("main", { now: runtime.clock });
      ui.keyRouting = {
        panel: (chord, _panel, e) => runShortcut(chord, true, e.repeat),
        global: (chord, e) => runShortcut(chord, false, e.repeat),
      };
      runtime.setWindowUi("main", tree, { controller: ui });
      if (notAProject !== undefined) projects?.failed(notAProject);
      rebuild();
      void projects?.load();
      if (!onStart()) void viewport.start();
      void sceneSession.start();
      void readWindow();
      void readHost();
      // Each Editor frame follows the edited App's Change Feed; the answer rebuilds the UI later.
      let polled = Number.NEGATIVE_INFINITY;
      onStep(() => {
        // The Start Screen has no main to follow.
        if (!onStart()) {
          void cache.pull().catch(() => {});
          // The status bar reads main at most 4 times a second.
          if (now() - polled >= 250) {
            polled = now();
            void feed.pull().catch(() => {});
            void assetBrowser.pull().catch(() => {});
          }
          sceneSession.frame(now());
        }
        // Runs on the Start Screen too: a Play App gone with its Project stops Play.
        play.frame(now());
        if (play.state !== "stopped")
          void playLog()
            .pull()
            .catch(() => {});
        if (logPanel.source === "editor")
          void editorLog()
            .pull()
            .catch(() => {});
        gameView.frame(now());
        // Ctrl pressed or let go mid-drag shows or hides the preview's `+` without a move.
        const ui = controller();
        if (ui?.state.drag && tree && dragCopies() !== previewCopies) ui.refreshDragPreview(tree);
        previewCopies = dragCopies();
        // A resize may be a maximize or restore the OS made.
        if (nativeWindow && tree?.width !== built.width) void readWindow();
        if (receiptPhase() !== built.phase || tree?.width !== built.width) rebuild();
      });
    },
    dispose() {
      unwatch?.();
      dock.dispose();
    },
  });
}
