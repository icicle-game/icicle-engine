import {
  defineMethod,
  definePlugin,
  defineSystem,
  type HostInputEvent,
  IcicleError,
  type InspectionMethods,
  type JsonObject,
  type JsonValue,
  logger,
  type Optional,
  type Plugin,
  RedrawRequest,
  res,
  type SchemaValue,
  type Send,
  schema,
  Time,
  Transform,
  Update,
} from "@icicle-engine/core";
import {
  type Density,
  type DesignTokens,
  describeUiTree,
  layoutUiText,
  resolveDesignTokens,
  type UiBuildContext,
  type UiNode,
  UiPlugin,
  UiRuntime,
  type UiSurface,
  type UiText,
  UiTree,
  uiHudCamera,
} from "@icicle-engine/ui";
import { type AppSession, createAppSession } from "./app-session.ts";
import { createAppearance } from "./appearance.ts";
import { createAssetBrowser } from "./assets/assets.ts";
import { createAssetCatalogue } from "./assets/catalogue.ts";
import type { BuildContext } from "./build-context.ts";
import { createGameCode } from "./code.ts";
import { commandCategory, createCommandRegistry, type Toast } from "./commands/registry.ts";
import { createShortcuts } from "./commands/shortcuts.ts";
import { registerUndoCommands } from "./commands/undo.ts";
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
import { enUS, type Messages } from "./i18n/en-US/index.ts";
import { type Formatters, formatters } from "./i18n/format.ts";
import { catalog, type Locale } from "./i18n/locale.ts";
import { entityIcon } from "./icons.ts";
import { createInspector } from "./inspector/inspector.ts";
import { mainMenu } from "./menus/main-menu.ts";
import { createMenus } from "./menus/menu.ts";
import { createPalette, PALETTE_LIST } from "./palette/palette.ts";
import { EDITED_APP, PANELS, type Panel, type PanelId } from "./panels.ts";
import { baseName } from "./paths.ts";
import { createPlay, PLAY_APP } from "./play.ts";
import type { Appearance, PreferenceFile, UserPreferenceStore } from "./preferences.ts";
import { createProfiler } from "./profiler/profiler.ts";
import { createProjects, type OpenedProject, type ProjectSession } from "./project.ts";
import type { EditorCommandInfo, EditorState, EditorThemeInfo, EditorUiTree } from "./protocol.ts";
import { createSceneSession, type RecoveryStore } from "./scene.ts";
import { idIn } from "./selection/entities.ts";
import { entityNumber } from "./selection/ids.ts";
import { createSelectionModel } from "./selection/model.ts";
import { NO_SELECTION, type Selection, withRemoved, withRenamed } from "./selection/selection.ts";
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
import { themeInfo } from "./themes.ts";
import { createTimeline } from "./timeline/timeline.ts";
import { commandTooltip, tooltipView } from "./tooltip.ts";
import { createKeyBursts, type UndoStack } from "./undo.ts";
import { createVfxGraph } from "./vfx/vfx-graph.ts";
import { createViewport, WINDOWS } from "./viewport/viewport.ts";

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
type UpscalingRequest = InspectionMethods["render.set_upscaling"]["params"];
/** The header's Main Menu button, which the Main Menu opens below. */
const MAIN_MENU_BUTTON = "shell/header/main-menu";
/** The Project button's menu, after Recent Projects ▸. */
const PROJECT_MENU = [
  "project.open",
  "project.new",
  "project.publish",
  "project.reveal",
  "project.close",
];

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
  systemLanguages,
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
  let toldNotSaved = false;
  /** Writes a setting; tells, once a session, that the preferences cannot be saved. */
  const save: UserPreferenceStore["writeSetting"] = async (...setting) => {
    const saved = await preferences?.writeSetting(...setting);
    if (saved === false && !toldNotSaved) {
      toldNotSaved = true;
      toast({ kind: "error", text: (m) => m.settings.notSaved });
    }
    return saved === true;
  };
  const appearance = createAppearance({
    preferences,
    save,
    overrides,
    locale: sessionLocale,
    systemLanguages,
    toast: (given) => toast(given),
    changed() {
      ui?.tree.motion.snapAll();
      ui?.tree.setScale(appearance.current.uiScale);
      rebuild();
    },
  });
  /** The Editor's UI, once started. */
  let ui: Optional<UiSurface>;
  const surface = () => ui;
  let redraw: Optional<() => void>;
  let runtime: Optional<UiRuntime>;
  /** Whether a drag of Entities drops copies: Ctrl is held, which its preview shows with a `+`. */
  const dragCopies = () => {
    const keys = ui?.state.pressedKeys;
    return keys?.has("ControlLeft") === true || keys?.has("ControlRight") === true;
  };
  let previewCopies = false;
  const fmts: Partial<Record<Locale, Formatters>> = {};
  /** The App whose World the Panels show and edit: main, or the Play App while playing. */
  const world = (): AppSession => (play.state === "stopped" ? main : game);
  const selection = createSelectionModel({
    index: () => world().index(),
    changed: () => {
      assetsLast = false;
      rebuild();
    },
    shown: () => hierarchy.shown(),
  });
  /** main's Selection while playing, which Stop gives back. */
  let mainSelection: Selection = NO_SELECTION;
  /** The Selection ids in `s` that name another Entity, if any, in another App. */
  const numbered = (s: Selection) => s.ids.filter((id) => entityNumber(id) !== undefined);
  /** What `app` holds changed, as its cache tells it. */
  const changed = (
    app: AppSession,
    gone: readonly string[],
    components: Optional<ReadonlySet<string>>,
  ) => {
    if (app === main) timeline.changed(components);
    if (app === world()) {
      // Read before the Inspector reads its targets again, so it has the ids of what was renamed.
      void app.index().catch(() => {});
      selection.prune(gone);
      inspector.stale();
      viewport.stale();
    } else if (app === main) mainSelection = withRemoved(mainSelection, gone);
    // A Panel that shows Component values is built again once it has read them.
    if (components) rebuildConsole();
    else rebuild();
  };
  /** What is selected and locked on in `app` keeps its Entities, under the ids `follow` gives them. */
  const renamed = (app: AppSession, follow: (s: Selection) => Selection) => {
    inspector.renamed(app, follow);
    if (app === world()) {
      const { current } = selection.store;
      const next = follow(current);
      const wasAsset = assetsLast;
      if (next !== current) selection.store.set(next);
      // It is the same Selection, so an Asset the Inspector shows stays.
      assetsLast = wasAsset;
    } else if (app === main) mainSelection = follow(mainSelection);
  };
  const rebuildConsole = panelRebuild("console");
  const rebuildViewport = panelRebuild("viewport");
  const appSession = (id: string, files?: UndoStack): AppSession => {
    const app = createAppSession({
      id,
      connect,
      selection: selection.store,
      now: () => now(),
      files,
      changed: (gone, components) => changed(app, gone, components),
      indexed(from, to) {
        if (from) renamed(app, (s) => withRenamed(s, (id) => idIn(id, from, to)));
        rebuild();
      },
    });
    app.onReplaced(() => {
      void cancelGestures();
      inspector.replaced(app);
      // Scene Ids hold across Apps; the number of an Entity without one is another Entity's now.
      changed(app, numbered(app === world() ? selection.store.current : mainSelection), undefined);
    });
    return app;
  };
  /** The App the Editor edits. */
  const main = appSession(edited);
  const { undo } = main;
  const assets = createAssetCatalogue(main);
  // Names and types of Assets show everywhere.
  assets.onChanged(() => rebuild());
  /**
   * The Play App while playing. Only a cancel takes an edit of it back; asset files are main's, so
   * their writes go on main's Undo even then.
   */
  const game = appSession(PLAY_APP, undo);
  /** The Editor App itself, whose log the Console reads as any client would. */
  const self = appSession(EDITOR_APP);
  const apps = new Map([main, game, self].map((app) => [app.id, app]));
  const feed = createStatusFeed(main, rebuildViewport);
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
  /** Count the changes of what any Panel may show, and of what only one does. */
  let shared = 0;
  const own = new Map<PanelId, number>();
  /** Builds the UI again from the current state before the next frame is drawn. */
  function rebuild() {
    shared++;
    rebuildShell();
  }
  /** Builds what is around the Panels and over them, and of the Panels those that changed. */
  function rebuildShell() {
    ui?.tree.invalidate();
  }
  /** What builds the Panels `ids` again, whose own state no other Panel shows. */
  function panelRebuild(...ids: readonly PanelId[]): () => void {
    return () => {
      for (const id of ids) own.set(id, (own.get(id) ?? 0) + 1);
      rebuildShell();
    };
  }
  /** The build under way, for the Panels' Build Boundaries. */
  let building: Optional<UiBuildContext>;
  /** Panel `id` as a Build Boundary of what Panels share, its own state and its place. */
  function boundary(id: PanelId, panel: Panel): Panel {
    return {
      ...panel,
      build(ctx) {
        const { tree, state } = ui as UiSurface;
        const at = tree.findKey(`body-${id}`);
        const deps = [
          ctx.t,
          shared,
          own.get(id),
          play.state,
          ui?.focusedPanel() === id,
          state.drag?.targetId,
          at?.width,
          at?.height,
        ];
        return (building as UiBuildContext).memo(`panel:${id}`, deps, () => panel.build(ctx));
      },
    };
  }
  /** The tokens of the Theme and preferences in use, the same until one changes. */
  function resolveTokens(): DesignTokens {
    const theme = themeEditor.shown();
    const { density, reduceMotion } = appearance.current;
    if (
      tokens?.theme !== theme ||
      tokens.density !== density ||
      tokens.reduceMotion !== reduceMotion
    )
      tokens = resolveDesignTokens({ theme, density, reduceMotion });
    return tokens;
  }
  function build(ui: UiSurface, build: UiBuildContext): UiNode {
    building = build;
    const { tree } = ui;
    const t = resolveTokens();
    chrome = t.size.header + t.size.statusBar + t.size.island.gap;
    const { locale } = appearance;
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
        return commandTooltip(
          command,
          msg,
          shortcuts.keysOf(command),
          registry.context("button", false),
        );
      },
    };
    ui.dragPreview = (payload) =>
      dragPreview(ctx, payload, assets, payload.kind === "entities" && dragCopies());
    ui.refreshDragPreview();
    const phase = receiptPhase();
    built = { phase, width: tree.width };
    const shown = feedback.receipt;
    const view: StatusBarView = {
      play: play.state,
      receipt: shown && { id: receiptId, text: shown, leaving: phase === "leaving" },
      feed,
      selected: selection.store.current.ids.length,
      entities: world().cache.hierarchy.length,
      uiScale: appearance.current.uiScale,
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
        rebuild: rebuildShell,
        fade: (id) => void ui?.tree.motion.presence(id, false),
      }),
    ].filter((p) => p !== undefined);
    const edges =
      nativeWindow && !nativeWindow.maximized && !nativeWindow.fullscreen
        ? windowEdges(windowControl)
        : [];
    return {
      ...base,
      drop: drops.files,
      children: [...(base.children ?? []), ...edges, ...portals],
    };
  }
  let unwatch: Optional<() => void>;
  /** Reads the user's preferences again after an edit of them. */
  async function reload(from: UserPreferenceStore) {
    const [settings] = await Promise.all([
      from.readSettings().catch((): JsonObject => ({})),
      shortcuts.load(),
      layouts.load(),
    ]);
    // shortcut: a file that does not parse reads as empty, so an empty read changes nothing; a
    // deleted file keeps its settings until the next start.
    const read = Object.keys(settings).length > 0;
    if (read) configure(settings);
    await appearance.load(read ? settings : undefined);
  }
  /** Gives what reads `settings.toml` beside the appearance its part. */
  function configure(settings: JsonObject) {
    play.configure(settings);
    for (const panel of Object.values(panels)) panel.configure?.(settings);
  }

  /** Whether a field's commit is running, whose own commands commit nothing more. */
  let committing = false;
  /** Commits the field being edited, as Enter does, before a command runs. */
  function commitField() {
    if (committing || !ui) return;
    committing = true;
    try {
      ui.submitText();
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
    keysOf: (command) => shortcuts.keysOf(command),
    recent: () => recent,
    run(id) {
      recent = [id, ...recent.filter((r) => r !== id)].slice(0, 50);
      void preferences?.writeSetting("palette", "recent", [...recent], "history");
      void registry.run(id, undefined, "palette", true);
    },
    rebuild: rebuildShell,
    reveal: (index) => ui?.tree.scrollToIndex(PALETTE_LIST, index),
    widthOf: (id) => ui?.tree.findLayout(id)?.width,
    focus(id) {
      if (ui?.tree.findLayout(id)) ui.focus(id, ui.state.modality);
    },
    prefixed(prefix) {
      const run = (id: string, args?: JsonObject) => registry.run(id, args, "palette", true);
      if (prefix === "#") {
        return assets.items().map((item) => ({
          ...item,
          value: () => void run("assets.quick-open", item.value),
        }));
      }
      const index = world().lastIndex;
      if (!index) return [];
      return index.selectable.map((sceneId) => ({
        id: sceneId,
        label: sceneId,
        icon: entityIcon(index.componentsOf(index.entityOf(sceneId) as number)),
        async value() {
          await run("selection.set", { entities: [sceneId] });
          if (!onStart()) void run("viewport.frame-selection");
        },
      }));
    },
  });
  const defaults = resolveDesignTokens({
    theme: appearance.theme,
    density: "default",
    reduceMotion: false,
  });
  const feedback = createFeedback(
    () => runtime?.clock() ?? 0,
    defaults.motion.delay,
    defaults.motion.exit.durationMs,
  );
  const menus = createMenus({
    get registry() {
      return registry;
    },
    keysOf: (command) => shortcuts.keysOf(command),
    rebuild: rebuildShell,
    focus(id) {
      ui?.focus(id, "pointer");
    },
    pick: (x, y) => ui?.pick(x, y)?.id,
    now: () => runtime?.clock() ?? 0,
    fade: (id, open) => void ui?.tree.motion.presence(id, open),
  });
  const settings = createSettings({
    get registry() {
      return registry;
    },
    menus,
    appearance,
    surface,
    keysOf: (command) => shortcuts.keysOf(command),
    rebound: (id) => shortcuts.rebound(id),
    viewport: () => viewport.state(),
    focusGameView: () => play.focusGameView,
    feed,
    upscalingError: () => upscalingError,
    rebuild: rebuildShell,
  });
  /** Toasts not yet written to the Editor App's log, which keeps each one after it closes. */
  const toLog: Toast[] = [];
  const toast = (given: Toast) => {
    feedback.toast(given);
    toLog.push(given);
    rebuildShell();
  };
  /** The Main Menu as the header's button and `menu.open` open it. */
  const mainMenuEntries = () =>
    mainMenu(hierarchy.createMenu(), appearance.languages(), layouts.menu(), projects?.menu());
  const mainMenuButton = menus.button(mainMenuEntries);
  const projectMenuButton = menus.button(() => [
    {
      submenu: "recent-projects",
      title: (m: Messages) => m.menus.recentProjects,
      items: projects?.menu() ?? [],
    },
    "-",
    ...PROJECT_MENU.map((command) => ({ command })),
  ]);
  /** The Host Methods the edited App's Host answers, as its rpc.discover lists them. */
  let hostCan = new Set<string>();
  const readHost = () =>
    main
      .call("rpc.discover")
      .then(({ methods }) => {
        hostCan = new Set(methods.map((m) => m.name).filter((n) => n.startsWith("host.")));
        rebuild();
      })
      .catch(() => {});
  /** The native window, while the Host has one; read again as the Editor's window changes. */
  let nativeWindow: Optional<{ readonly maximized: boolean; readonly fullscreen: boolean }>;
  const readWindow = () =>
    main
      .call("host.window", {})
      .then(({ maximized, fullscreen }) => {
        nativeWindow = { maximized, fullscreen };
        rebuildShell();
      })
      .catch(() => {});
  // The controls show only while the Host answers host.window, so it has host.window_control too.
  // Close quits as app.quit does, asking first about a Scene with unsaved changes.
  const windowControl = (action: WindowAction, edge?: WindowEdge) =>
    action === "close"
      ? void registry.run("app.quit", undefined, "button", true)
      : void main
          .call("host.window_control", { action, ...(edge && { edge }) })
          .then(readWindow)
          .catch(() => {});
  const status = (given: (m: Messages) => string) => {
    feedback.status(given);
    receiptId++;
    receiptAt = now();
    rebuildShell();
  };
  /** The Asset Selection's Active Asset Path, and whether it changed after the Selection did. */
  let activeAsset: Optional<string>;
  let assetsLast = false;
  /** The Active Asset of a press still held: the Inspector keeps what it shows, for a drag onto its fields. */
  let pressedAsset: Optional<{ readonly active: Optional<string> }>;
  const registry = createCommandRegistry({
    services: () => {
      const target = world();
      return {
        selection: selection.store,
        world: target.id,
        async call(appId, method, ...params) {
          const app = apps.get(appId);
          if (!app) throw new Error(`The Editor has no App "${appId}".`);
          return app.call(method, ...params);
        },
        quickPick: (spec) => palette.quickPick(spec),
        inputBox: (spec) => palette.inputBox(spec),
        status,
        toast,
      };
    },
    undo: () => world().undo,
    beforeRun: commitField,
    joinOf: createKeyBursts(now, () => defaults.motion.delay.keyBurst),
  });
  /** Warnings for the Editor's log that are not Toasts, such as Shortcut conflicts. */
  const toWarn: ((m: Messages) => string)[] = [];
  const shortcuts = createShortcuts({
    registry,
    preferences,
    save,
    contextKeys: () => contextKeys(),
    toast,
    warn: (text) => toWarn.push(text),
    rebuild: () => rebuild(),
  });
  const sceneSession = createSceneSession({
    get project() {
      return opened?.path;
    },
    startedFrom: () => startedFrom,
    recovery: projectRecovery,
    call: main.call,
    assets,
    undo,
    cancelGestures: () => cancelGestures(),
    selection: selection.store,
    toast,
    rebuild: () => rebuild(),
  });
  sceneSession.register(registry);
  /**
   * Cancels every gesture under way, on main and on the Play App, as what it edits is gone,
   * replaced or no longer shown; resolves once its values are written back.
   */
  const cancelGestures = async (): Promise<void> => {
    ui?.cancelGesture();
    await Promise.all([undo.cancel(), game.undo.cancel()]);
  };
  const code = createGameCode({
    main,
    ready: () => play.state === "stopped" && !moving && !gesture(),
    refused: () =>
      onStart()
        ? (m) => m.commands.requiresProject
        : play.state === "stopped"
          ? undefined
          : (m) => m.commands.availableWhileNotPlaying,
    cancelGestures,
    status,
    toast,
    dismiss(key) {
      const shown = feedback.toasts.find((t) => t.toast.key === key);
      if (shown) feedback.dismiss(shown.id);
    },
  });
  code.register(registry);
  /** Whether Play brought Game to the front of the Viewport's group, which Stop then undoes. */
  let broughtGame = false;
  const sharedGroup = () => {
    const layout = dock.layout;
    const g = layout && groupOf(layout, "game");
    return g && g === groupOf(layout, "viewport") ? g : undefined;
  };
  const play = createPlay({
    main,
    game,
    save,
    changed: rebuildShell,
    async leaving() {
      await cancelGestures();
      await code.current();
    },
    started() {
      void cancelGestures();
      mainSelection = selection.store.current;
      selection.prune(numbered(mainSelection));
      inspector.stale();
      const g = sharedGroup();
      if (!play.focusGameView || !g || g.active === "game") return;
      dock.show("game");
      broughtGame = true;
    },
    stopped() {
      void cancelGestures();
      // What the Play App held is gone with it: its Entities never show in the next one.
      game.forget();
      selection.store.set(mainSelection);
      inspector.stale();
      if (broughtGame && sharedGroup()?.active === "game") dock.show("viewport");
      broughtGame = false;
    },
  });
  const gameView = createGameView({
    play: () => play.state,
    main,
    game,
    surface,
    rebuild: panelRebuild("game"),
  });
  const logPanel = createConsole({
    cache: (source) => ({ game: main, play: game, editor: self })[source].cache,
    playing: () => play.state !== "stopped",
    surface,
    menus,
    rebuild: rebuildConsole,
    requestFrame: () => redraw?.(),
  });
  const hierarchy = createHierarchy({
    selection: selection.store,
    main,
    game,
    world,
    store: projectHierarchy,
    surface,
    menus,
    addPoint: () => viewport.addPoint(),
    rebuild: panelRebuild("hierarchy"),
    requestFrame: () => redraw?.(),
  });
  const assetBrowser = createAssetBrowser({
    main,
    assets,
    messages: () => catalog(appearance.locale),
    surface,
    menus,
    rebuild: panelRebuild("assets"),
    requestFrame: () => redraw?.(),
    changed(next) {
      const active = next.active ?? undefined;
      if (ui && (ui.state.activeId !== null || ui.state.drag)) {
        pressedAsset = { active };
        return;
      }
      activeAsset = active;
      assetsLast = true;
      rebuild();
    },
    can: (method) => hostCan.has(method),
    projectName: () => (opened?.path === undefined ? undefined : baseName(opened.path)),
    importFiles: (paths, folder) => drops.importFiles(paths, folder),
    store: projectAssets,
  });
  const drops = createDrops({
    call: main.call,
    assets,
    run: (id, args) => registry.run(id, args, "drop", false),
    group: (label, body) => registry.group(label, "drop", body),
    status,
    toast,
    folder: () => assetBrowser.folder(),
    surface,
    tokens: () => tokens,
  });
  const viewport = createViewport({
    main,
    game,
    selection: () => selection.store.current,
    surface,
    rebuild: rebuildViewport,
    requestFrame: () => redraw?.(),
    feed,
    drop: (i) =>
      drops.viewport(
        i,
        (x, y) => viewport.dropPoint(i, x, y),
        () => {
          const cell = ui?.tree.findKey(`viewport-cell-${i}`);
          if (cell) ui?.focus(cell.id, "pointer");
        },
      ),
    play: () => play.state,
    preferences,
  });
  const fields = createFields({
    rebuild: panelRebuild("inspector", "field-gallery"),
    surface,
    reverted: (field) => status((m) => m.inspector.reverted({ field })),
  });
  const gallery = createFieldGallery(fields, panelRebuild("field-gallery"));
  const inspector = createInspector({
    main,
    assets,
    world,
    selection: () => selection.store.current,
    asset: () => (assetsLast ? activeAsset : undefined),
    fields,
    menus,
    surface,
    rebuild: panelRebuild("inspector"),
    now,
    preferences,
    sceneName: (msg) => sceneSession.name(msg),
  });
  const timeline = createTimeline({
    main,
    assets,
    game,
    selection: () => selection.store.current,
    playing: () => play.state !== "stopped",
    surface,
    toast,
    rebuild: panelRebuild("timeline"),
    requestFrame: () => redraw?.(),
  });
  const themeEditor = createThemeEditor({
    fields: createFields({ rebuild: panelRebuild("theme-editor"), surface }),
    theme: () => appearance.theme,
    path: () => appearance.find(appearance.theme.id)?.path,
    isOpen: () => !dock.layout || groupOf(dock.layout, "theme-editor") !== undefined,
    run: (id, args) => registry.run(id, args, "button", false),
    inputBox: (spec) => palette.inputBox(spec),
    quickPick: (spec) => palette.quickPick(spec),
    validateId: appearance.newThemeReason,
    toast,
    rebuild: panelRebuild("theme-editor"),
  });
  const vfxGraph = createVfxGraph({
    main,
    assets,
    fields: createFields({
      rebuild: panelRebuild("vfx-graph"),
      surface,
      reverted: (field) => status((m) => m.inspector.reverted({ field })),
    }),
    menus,
    surface,
    run: (id, source) => void registry.run(id, undefined, source, true),
    status,
    toast,
    rebuild: panelRebuild("vfx-graph"),
    now,
    store: projectVfxGraph,
  });
  const profiler = createProfiler({
    world,
    sessions: [main, game],
    isOpen: () => {
      const layout = dock.layout;
      if (!layout) return false;
      const g = groupOf(layout, "profiler");
      return (
        g !== undefined &&
        g.active === "profiler" &&
        (layout.maximized === null || layout.maximized === g.id)
      );
    },
    rebuild: panelRebuild("profiler"),
  });
  const panels: Readonly<Record<PanelId, Panel>> = {
    console: logPanel,
    hierarchy,
    inspector,
    assets: assetBrowser,
    "vfx-graph": vfxGraph,
    profiler,
    viewport,
    timeline,
    game: gameView,
    "theme-editor": themeEditor,
    "field-gallery": gallery,
  };
  const dock = createDock({
    panels: PANELS.map((p) => ({ ...p, content: boundary(p.id, panels[p.id]) })),
    play: () => play.state,
    store: projectLayout,
    surface,
    rebuild: rebuildShell,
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
  for (const panel of Object.values(panels)) panel.register?.(registry);
  selection.register(registry);
  registerDndCommands(registry, { main, assets, index: () => world().current() });
  /** Has every Panel drop the last Project and read what the one open keeps for it. */
  const opening = () => Promise.all(Object.values(panels).map((panel) => panel.opened?.()));
  /** While the Host puts another Project's App in main's place. */
  let moving = false;
  /**
   * Has `swap` put another Project's App in main's place, or none for the Start Screen, and moves
   * the Editor's per-Project state there; a `swap` that fails leaves the Editor where it was.
   */
  async function moveTo(swap: () => Promise<Optional<OpenedProject>>): Promise<void> {
    await cancelGestures();
    moving = true;
    try {
      opened = await swap();
    } finally {
      moving = false;
    }
    // Another Project's main starts from its own start Scene.
    startedFrom = undefined;
    menus.close();
    selection.store.set(NO_SELECTION);
    mainSelection = NO_SELECTION;
    upscaling = undefined;
    upscalingError = undefined;
    assets.reset();
    const loading = [dock.load(), opening()];
    main.forget();
    await Promise.all(loading);
    await sceneSession.start();
    rebuild();
  }
  const projects =
    projectSession &&
    createProjects({
      session: projectSession,
      preferences,
      current: () => opened?.path,
      moveTo,
      goOn: (ctx) => sceneSession.confirm(ctx),
      keys(id) {
        const command = registry.get(id);
        return command && shortcuts.keysOf(command)[0];
      },
      run: (id, args) => void registry.run(id, args, "button", true),
      rebuild: rebuildShell,
      nativeFolder: () =>
        hostCan.has("host.pick_files")
          ? main.call("host.pick_files", { folder: true }).then(({ paths }) => paths[0])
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
      await main.call("host.window_control", { action: "close" });
    },
  });
  registry.register({
    id: "window.toggle-fullscreen",
    title: (m) => m.commands.windowToggleFullscreen,
    enabled: () => (nativeWindow ? undefined : (m) => m.commands.requiresNativeWindow),
    checked: () => nativeWindow?.fullscreen === true,
    async run(ctx) {
      const { fullscreen } = await ctx.call(edited, "host.window", {});
      const action = fullscreen ? "restore" : "fullscreen";
      await ctx.call(edited, "host.window_control", { action });
      await readWindow();
    },
  });
  registerUndoCommands(registry, {
    undo,
    playing: () => play.state !== "stopped",
    done: () => inspector.stale(),
  });
  appearance.register(registry);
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
      menus.open({
        entries: mainMenuEntries(),
        anchor: MAIN_MENU_BUTTON,
        keyboard: true,
        source: "menu",
        path,
      });
    },
  });
  play.register(registry);
  /** Why main last refused an upscaling request; it never falls back to another upscaler. */
  let upscalingError: Optional<string>;
  /** The upscaling last asked of main, which an App that takes its place gets too. */
  let upscaling: Optional<UpscalingRequest>;
  main.onReplaced(() => {
    if (upscaling) void main.call("render.set_upscaling", upscaling).catch(() => {});
  });
  const upscalingArgs = schema.object({
    enabled: schema.optional(schema.boolean()),
    backend: schema.optional(schema.enum(...UPSCALER_CHOICES)),
    quality: schema.optional(schema.enum(...UPSCALE_QUALITIES)),
  });
  registry.register({
    id: "viewport.upscaling",
    title: (m) => m.commands.viewportUpscaling,
    palette: false,
    params: upscalingArgs,
    async run(ctx, args: SchemaValue<typeof upscalingArgs>) {
      const now = feed.upscaling;
      const asked: UpscalingRequest = {
        window: "main",
        enabled: args.enabled ?? now?.enabled ?? true,
        backend: args.backend ?? now?.backend ?? "auto",
        quality: args.quality ?? now?.quality ?? "quality",
      };
      try {
        await ctx.call(edited, "render.set_upscaling", asked);
        upscaling = asked;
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
  shortcuts.register();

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
    ...appearance.state(),
    focus: {
      panel: openedOver() ?? ui?.focusedPanel() ?? null,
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
        keys: shortcuts.keysOf(command),
        ...(command.when !== undefined && { when: command.when }),
        enabled: disabled === undefined,
        ...(disabled && { disabledReason: disabled(enUS) }),
        ...(checked !== undefined && { checked }),
        ...(command.params && { params: command.params.json }),
      };
    });
  };

  /** The Context Keys When Clauses read, as the Editor is now. */
  const gesture = () => ui?.state.capturedId != null || ui?.state.drag != null;
  const contextKeys = (): ContextKeys => {
    const input = ui?.state;
    const focused = input?.focusedId == null ? undefined : ui?.tree.findNode(input.focusedId);
    const role = focused?.role;
    const shown = world().undo;
    return {
      focusedPanel: openedOver() ?? ui?.focusedPanel() ?? "none",
      textInputFocus: focused?.textInput !== undefined,
      listFocus: ["list", "listitem", "tree", "treeitem", "grid", "gridcell"].includes(role ?? ""),
      popupOpen: palette.popup !== null || menus.popup !== null,
      modalOpen: settings.isOpen,
      gesture: gesture(),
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
          for (const panel of Object.values(panels)) panel.frame?.(time.dt, now());
          drops.frame(
            (i) => WINDOWS[i] as string,
            (i, x, y) => viewport.dropPoint(i, x, y),
            async (i, x, y) => {
              const entity = (await viewport.pickAt(i, x, y))?.entity ?? undefined;
              if (entity === undefined) return undefined;
              return { entity, derived: (await world().index()).promoted(entity) !== entity };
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
          if (feedback.tick()) rebuildShell();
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
        handle({ id = appearance.theme.id }) {
          const entry = appearance.find(id);
          // The draft the Theme Editor shows, unless another Theme is asked for.
          const draft = themeEditor.shown();
          if (entry && id === draft.id && themeEditor.unsaved) {
            return {
              ...themeInfo({ ...entry, name: draft.name, definition: draft }),
              unsaved: true as const,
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
          if (!ui || !runtime)
            throw new IcicleError("icicle.bad_state", "The Editor has not started.");
          ui.tree.layout(runtime.atlas.engine);
          const nodes = describeUiTree(ui, {
            ...(root !== undefined && { root }),
            ...(depth !== undefined && { depth }),
          });
          if (nodes === null) {
            throw new IcicleError(
              "icicle.not_found",
              `No UI node "${root}"; editor.ui_tree lists them.`,
            );
          }
          return { scale: ui.tree.scale, nodes };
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
          return { queued: runtime.queueInput(events.map(hostEvent)) };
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
      // Preferences that cannot be read leave the Editor on its defaults, never unable to start.
      const read = (file?: PreferenceFile) =>
        preferences?.readSettings(file).catch((): JsonObject => ({}));
      const [settings, history] = await Promise.all([read(), read("history"), shortcuts.load()]);
      const ids = (history?.palette as Optional<JsonObject>)?.recent;
      if (Array.isArray(ids)) recent = ids.filter((id) => typeof id === "string");
      if (settings) configure(settings);
      redraw = () => world.resource(RedrawRequest)?.request();
      await Promise.all([appearance.load(settings), dock.load(), layouts.load(), opening()]);
      unwatch = preferences?.watch?.(() => void reload(preferences));
      world.spawn(...uiHudCamera({ clear: "color", clearColor: [0, 0, 0, 1] }), [Transform, {}]);
      const tree: UiTree = new UiTree(
        (ctx) => (ui ? build(ui, ctx) : { key: "shell" }),
        0,
        0,
        appearance.current.uiScale,
      );
      tree.tooltipView = (tip) => tooltipView(tokens as DesignTokens, tip);
      runtime = world.resource(UiRuntime) as UiRuntime;
      ui = runtime.setWindowUi("main", tree);
      ui.keyRouting = {
        panel: (chord, _panel, e) => shortcuts.run(chord, true, e.repeat),
        global: (chord, e) => shortcuts.run(chord, false, e.repeat),
      };
      if (notAProject !== undefined) projects?.failed(notAProject);
      rebuild();
      tree.build();
      void projects?.load();
      void sceneSession.start();
      void readWindow();
      void readHost();
      // Each Editor frame follows the edited App's Change Feed; the answer rebuilds the UI later.
      let polled = Number.NEGATIVE_INFINITY;
      onStep(() => {
        // The Start Screen has no main to follow; the next Project's is met once the Editor is there.
        if (!onStart() && !moving) {
          void main.cache.pull().catch(() => {});
          // The status bar reads main at most 4 times a second.
          if (now() - polled >= 250) {
            polled = now();
            void feed.pull().catch(() => {});
            void assets.pull().catch(() => {});
          }
          sceneSession.frame(now());
          code.frame(now());
        }
        // Runs on the Start Screen too: a Play App gone with its Project stops Play.
        play.frame(now());
        if (play.state !== "stopped") void game.cache.pull().catch(() => {});
        if (logPanel.source === "editor") void self.cache.pull().catch(() => {});
        // Let go without a drag, the press turns the Inspector to its Asset.
        if (pressedAsset && (ui?.state.drag || ui?.state.activeId === null)) {
          if (!ui.state.drag) {
            activeAsset = pressedAsset.active;
            assetsLast = true;
            rebuild();
          }
          pressedAsset = undefined;
        }
        // Ctrl pressed or let go mid-drag shows or hides the preview's `+` without a move.
        if (ui?.state.drag && dragCopies() !== previewCopies) ui.refreshDragPreview();
        previewCopies = dragCopies();
        // A resize may be a maximize or restore the OS made.
        if (nativeWindow && tree.width !== built.width) void readWindow();
        if (receiptPhase() !== built.phase || tree.width !== built.width) rebuildShell();
      });
    },
    dispose() {
      unwatch?.();
      dock.dispose();
    },
  });
}
