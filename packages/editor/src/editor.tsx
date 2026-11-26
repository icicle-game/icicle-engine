/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import "virtual:dockview.css";
import "./theme/theme.css";
import { IcicleError } from "@icicle-engine/core/protocol-client";
import { type JSX, Portal, render } from "@solidjs/web";
import {
  createEffect,
  createMemo,
  createRoot,
  Errored,
  flush,
  getOwner,
  type Owner,
  onCleanup,
  runWithOwner,
  Show,
  untrack,
} from "solid-js";
import { appSessions, type Connect, type Session } from "./app-sessions.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { CommandPalette } from "./command-palette.tsx";
import { componentClipboard, focusedComponent } from "./component-clipboard.ts";
import { consoleLog } from "./console-log.ts";
import { ConsoleActions, ConsoleCounts, ConsolePanel } from "./console-panel.tsx";
import { createDock, type Dock } from "./dock.tsx";
import { presetCamera } from "./editor-camera.ts";
import { createEditorCommands, download, presetTitles } from "./editor-commands.ts";
import { GameActions } from "./game-panel.tsx";
import { defaultGameSettings, fitGame, gameView } from "./game-view.ts";
import type { GizmoAxes, GizmoMode } from "./gizmo.ts";
import { type LanguagePreference, locale, m } from "./i18n/i18n.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import { attachKeymap, followFocus, userKeymap } from "./keymap.ts";
import { KeymapActions, KeymapPanel } from "./keymap-panel.tsx";
import { editorPanels, type LayoutStore, type PanelDef, shownCells } from "./layout.ts";
import { focusedMaterialEditor } from "./material-panel.tsx";
import { CommandButton, type CommandUi, MenuBar } from "./menu.tsx";
import { namedLayouts } from "./named-layouts.ts";
import { profiler } from "./profiler.ts";
import { ProfilerActions, ProfilerPanel, type ProfilerTab } from "./profiler-panel.tsx";
import { renderHidingOf } from "./render-hiding.ts";
import { type PickScene, SceneName, ScenePrompts } from "./scene-bar.tsx";
import { activeSnap } from "./snap.ts";
import { state } from "./state.ts";
import { editorTheme, type Theme } from "./theme/choice.ts";
import {
  Gamepad2,
  Minus,
  Pause,
  Play,
  Plus,
  RotateCw,
  Search,
  Square,
  StepForward,
} from "./theme/icons.ts";
import { themeCss } from "./theme/tokens.ts";
import { timelineTarget } from "./timeline.ts";
import { TimelinePanel } from "./timeline-panel.tsx";
import { TreePanel } from "./tree-panel.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { QuickPick, type QuickPickSpec } from "./ui/quick-pick.tsx";
import { type UserFileStore, userFiles } from "./user-files.ts";
import { controlViewport, fitWindow, showSelection, viewModeTitles } from "./viewport.ts";
import { cellIndexes, cellWindow, viewportCells } from "./viewport-cells.ts";
import { ViewportHeaderActions, ViewportOverlay } from "./viewport-chrome.tsx";
import { viewportSettings } from "./viewport-settings.ts";
import { shownError, viewportState } from "./viewport-state.ts";
import { pollStats, type ViewportStats } from "./viewport-stats.ts";

export { type LoggedCall, logCalls } from "./call-log.ts";
export {
  type LanguagePreference,
  type Locale,
  matchLocale,
  parseLanguagePreference,
  setLocale,
} from "./i18n/i18n.ts";
export type { LayoutStore } from "./layout.ts";
export type { PickScene } from "./scene-bar.tsx";
export {
  type ProjectTemplate,
  projectTemplates,
  type RecentProject,
  type StartError,
  type StartProjects,
  type StartShell,
  showStartScreen,
} from "./start/start-screen.tsx";
export type { Theme } from "./theme/choice.ts";
export { type UserFileName, type UserFileStore, userFiles } from "./user-files.ts";

export interface EditorOptions {
  readonly connect: Connect;
  /** Where the Dock's Layout is kept. */
  readonly layout: LayoutStore;
  /** Where the user's own Editor files, kept for every Project, are. */
  readonly userFiles: UserFileStore;
  /**
   * The user's language preference, kept as `locale` in `settings.toml`, and the system's
   * languages in order, as `navigator.languages` gives them; without it the language commands are
   * hidden.
   */
  readonly language?:
    | { readonly preference: LanguagePreference; readonly system: readonly string[] }
    | undefined;
  /** Native file dialogs, where the Editor has them. */
  readonly pickScene?: PickScene | undefined;
  /** Picks a Project by its Project Manifest in a native dialog: its directory, none if cancelled. */
  readonly pickProject?:
    | ((text: { title: string; filterName: string }) => Promise<string | undefined>)
    | undefined;
  /** Switches this window to `dir`'s Project, or to the start screen without one. */
  readonly openProject?: ((dir: string | undefined) => Promise<void>) | undefined;
  /** Tells the Shell the theme, so that what it draws natively follows, where it does. */
  readonly setTheme?: ((theme: Theme) => void) | undefined;
  /** The Shell's developer tools, where the Editor has them. */
  readonly toggleDevTools?: (() => void) | undefined;
  /** Which platform's key chords the Editor takes and shows: ⌘ on macOS, Ctrl elsewhere. */
  readonly platform?: "mac" | "other" | undefined;
  /** The Scene file to open instead of the start Scene, as on a reload. */
  readonly scene?: string | undefined;
  /** Whether to open the Scene's recovery Scene, if it has one, as after a crash. */
  readonly recover?: boolean | ((recoveryPath: string) => Promise<boolean>) | undefined;
  /** Hears which Scene file is open, so a reload can open it again. */
  readonly sceneChanged?: ((path: string | undefined) => void) | undefined;
  /** Where the Dock's popped-out panel groups open their windows: an empty page of the page's origin. */
  readonly popoutUrl?: string | undefined;
}

export interface Viewport {
  /**
   * A new canvas, sized to where it shows, for the Host to give the App `appId` as its Window
   * `window`: the Edit App's Windows each in a cell of the viewport, another App's `viewport` over
   * the whole viewport and its `main` in the Game view; none for any other Window.
   */
  canvas(appId: string, window: string): HTMLCanvasElement | undefined;
}

const css = `
.icicle-editor {
  position: fixed; inset: 0; display: grid; gap: 1px; background: var(--bg-frame);
  grid-template-rows: var(--size-toolbar) auto minmax(0, 1fr) var(--size-statusbar);
}
.icicle-editor > [data-region=toolbar], .icicle-editor > [data-region=status] {
  overflow: hidden; padding: var(--space-4) var(--space-8);
}
/* What panels hold goes by the Dock's theme class, which a popout window's panels are under too. */
.dockview-theme-icicle h2 {
  margin: 0; font: var(--weight-medium) var(--font-sm) / var(--size-control) var(--font-ui);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.dockview-theme-icicle .icicle-panel {
  box-sizing: border-box; height: 100%; overflow: auto; padding: var(--space-4) var(--space-8);
  background: var(--bg-panel); outline: none;
}
.dockview-theme-icicle .icicle-panel:is([data-panel=viewport], [data-panel=game]) {
  padding: 0; overflow: hidden;
}
/* The frame is always 2px wide, so a change of mode never resizes the canvas inside it. */
.icicle-editor :is(.icicle-viewport, .icicle-game) {
  position: relative; box-sizing: border-box; height: 100%; border: 2px solid transparent;
}
.icicle-editor[data-mode=play] :is(.icicle-viewport, .icicle-game) { border-color: var(--play-fg); }
.icicle-editor[data-play-status=paused] :is(.icicle-viewport, .icicle-game) { border-style: dashed; }
/* A picture smaller than the panel is centred with the frame's color around it, a larger one scrolls. */
.icicle-editor .icicle-game { display: grid; overflow: auto; background: var(--bg-frame); }
.icicle-editor .icicle-game > canvas { display: block; margin: auto; }
.icicle-editor .icicle-game > canvas[hidden] { display: none; }
.icicle-editor .icicle-game-frame { position: relative; height: 100%; }
.icicle-editor .icicle-game-frame > .icicle-empty { position: absolute; inset: 0; }
.icicle-editor[data-mode=play] .icicle-tab[data-tab=viewport] .icicle-tab-title::before {
  content: ""; display: inline-block; width: 6px; height: 6px; margin-inline-end: var(--space-4);
  border-radius: 50%; background: var(--play-fg); vertical-align: middle;
}
.icicle-editor .frames {
  position: relative; display: grid; gap: 1px; width: 100%; height: 100%;
  grid-template: minmax(0, 1fr) / minmax(0, 1fr); background: var(--border-subtle);
}
.icicle-editor .frames[data-split="2"] { grid-template-columns: repeat(2, minmax(0, 1fr)); }
.icicle-editor .frames[data-split="4"] {
  grid-template: repeat(2, minmax(0, 1fr)) / repeat(2, minmax(0, 1fr));
}
.icicle-editor .frames .cell { position: relative; min-width: 0; min-height: 0; }
.icicle-editor .frames .cell[hidden] { display: none; }
.icicle-editor .frames .cell[data-focused]::after {
  content: ""; position: absolute; inset: 0; pointer-events: none;
  border: 1px solid var(--focus-ring);
}
.icicle-editor .frames canvas { display: block; width: 100%; height: 100%; }
.icicle-editor .frames .cell-label {
  position: absolute; inset-inline-start: var(--space-8); top: var(--space-4); pointer-events: none;
  font-size: 11px; color: var(--text-muted);
}
.icicle-editor .frames[data-split="1"] .cell-label { display: none; }
/* The Play App's viewport canvas lies over the cells, which hide while it shows. */
.icicle-editor .frames > canvas { position: absolute; inset: 0; }
.icicle-editor .frames canvas[hidden] { display: none; }
/* The run controls stay in the middle; the Scene name shortens before it reaches them. */
.icicle-editor [data-region=toolbar] {
  grid-row: 1; display: grid; grid-template-columns: minmax(0, 1fr) auto minmax(0, 1fr);
  gap: var(--space-8); align-items: center; background: var(--bg-header);
}
.icicle-editor .icicle-toolbar-start { display: flex; align-items: center; min-width: 0; }
.icicle-editor .icicle-toolbar-end { display: flex; justify-content: flex-end; }
.icicle-editor .icicle-run-controls { display: flex; gap: var(--space-2); }
.icicle-editor[data-mode=play] [data-region=toolbar] { box-shadow: inset 0 -2px var(--play-fg); }
.icicle-editor[data-mode=play] .icicle-run-controls [data-command="run.toggle"] {
  background: var(--play-bg); color: var(--play-fg);
}
.icicle-editor .icicle-scene-name {
  min-width: 0; padding: 0 var(--space-8); overflow: hidden; text-overflow: ellipsis;
  white-space: nowrap; color: var(--text-secondary);
}
.icicle-editor [data-region=prompts] { grid-row: 2; display: flex; flex-direction: column; gap: 1px; }
.icicle-editor [data-region=prompts] .icicle-banner { border-radius: 0; padding-block: var(--space-4); }
.icicle-editor .icicle-dock { grid-row: 3; min-height: 0; }
.icicle-editor [data-region=status] {
  grid-row: 4; display: flex; gap: var(--space-12); align-items: center; background: var(--bg-frame);
  color: var(--text-secondary); font-size: var(--font-xs); line-height: var(--line-xs);
}
.icicle-editor [data-region=status] [role=alert] { display: flex; min-width: 0; margin-inline-start: auto; }
.icicle-editor [data-region=status] [role=alert] > button {
  min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; border: 0;
  padding: 0 var(--space-4); border-radius: var(--radius-control); background: none;
  color: var(--error-fg); font: inherit;
}
.icicle-editor [data-region=status] [role=alert] > button:hover { background: var(--row-bg-hover); }
.icicle-editor .icicle-app-state { padding: 0 var(--space-8); border-radius: var(--radius-full); }
.icicle-editor[data-mode=play] .icicle-app-state { background: var(--play-bg); color: var(--play-fg); }
.icicle-editor [data-region=status] .icicle-warning { color: var(--warning-fg); }
.dockview-theme-icicle ul { list-style: none; margin: 0; padding-inline-start: var(--size-indent); }
.dockview-theme-icicle li > button {
  border: 0; background: none; padding: var(--space-2) var(--space-4); white-space: nowrap;
  border-radius: var(--radius-control); outline-offset: -2px;
}
.dockview-theme-icicle li > button:hover { background: var(--row-bg-hover); }
.dockview-theme-icicle li > button[aria-current=true] { background: var(--selection-bg-unfocused); }
.dockview-theme-icicle [data-panel]:focus-within li > button[aria-current=true] { background: var(--selection-bg-focused); }
.dockview-theme-icicle fieldset:not(.icicle-vector, .icicle-section) {
  border: 0; border-top: 1px solid var(--border-subtle); margin: var(--space-4) 0;
  padding: var(--space-4) 0; display: flex; flex-direction: column; gap: var(--space-2); min-width: 0;
}
.dockview-theme-icicle legend {
  display: flex; gap: var(--space-4); align-items: center; width: 100%; padding: 0;
  font-weight: var(--weight-medium);
}
.dockview-theme-icicle .items { display: flex; flex-wrap: wrap; gap: var(--space-2); flex: 1; min-width: 0; }
.dockview-theme-icicle .items > * { flex: 1 1 48px; min-width: 0; }
.dockview-theme-icicle .items > button { flex: 0 0 auto; }
.dockview-theme-icicle .icicle-property-field > div { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: var(--space-2); }
.dockview-theme-icicle code { word-break: break-all; color: var(--text-secondary); }
`;

/**
 * Lays out the Dock, then opens the Project's start Scene in an Edit App and shows the Editor in
 * `root`; the page gives the Host the Editor's `canvas` for each App it creates.
 */
export function startEditor(
  root: HTMLElement,
  {
    connect,
    layout,
    userFiles: userFileStore,
    setTheme,
    language,
    pickScene,
    pickProject,
    openProject,
    toggleDevTools,
    platform = "other",
    scene,
    recover = false,
    sceneChanged,
    popoutUrl,
  }: EditorOptions,
): Viewport {
  /** Why the Project did not open; none while it opens or once it has. */
  const openError = state<string | undefined>(undefined);
  const problem = state("");
  const log = consoleLog();
  const report = (e: Error) => {
    problem.set(e.message);
    log.push({ level: "error", source: "editor", message: e.message });
  };
  const prefs = userFiles(userFileStore, report);
  const theme = editorTheme(root.ownerDocument, prefs, setTheme);
  // Read while the page renders, and shown before the Dock lays out.
  const themeLoaded = theme.load();
  const settings = viewportSettings(prefs);
  void settings.load();
  const recovering = state(false);
  const apps = appSessions(connect, report, log);
  // It watches the shown App for as long as the page lasts.
  const profiling = createRoot(() => profiler(apps.session));
  const profilerTab = state<ProfilerTab>("timeline");
  const game = gameView(root.ownerDocument);
  const gameSettings = state(defaultGameSettings);
  /** The scale the Game view's Fit comes to, in percent. */
  const gamePercent = state(100);
  const cells = viewportCells(root.ownerDocument, game);
  let owner: Owner | undefined;
  let dockHost: HTMLDivElement | undefined;
  let panels: PanelDef[] = [];
  const dock = state<Dock | undefined>(undefined);
  /** Whether the viewport panel shows, as far as the Dock is laid out. */
  const viewportShown = () => dock.get()?.shown("viewport") ?? true;
  const axes = state<GizmoAxes>("world");
  const gizmo = state<GizmoMode>("translate");
  const stats = state(false);
  /** The shown App's statistics while they are on. */
  const shownStats = state<ViewportStats | undefined>(undefined);
  /**
   * The document the Command Palette, or another Quick Pick, is open in: the one the focus was last
   * in as it opened.
   */
  const paletteOpen = state<{ doc: Document; pick?: QuickPickSpec } | undefined>(undefined);
  const layouts = namedLayouts(prefs);
  void layouts.load();
  /** What a command last told the user it did, for a while. */
  const notice = state("");
  let noticeShown: ReturnType<typeof setTimeout> | undefined;
  const notify = (message: string) => {
    notice.set(message);
    clearTimeout(noticeShown);
    noticeShown = setTimeout(() => notice.set(""), 5000);
  };
  /** The document of the window the focus was last in: the page's or a popout window's. */
  let activeDocument = root.ownerDocument;
  const mac = platform === "mac";
  const keymap = userKeymap(prefs, mac, report);
  /** Whether Reset All of the Keyboard Shortcuts waits on the user's answer. */
  const confirmingKeys = state(false);
  const win = root.ownerDocument.defaultView as Window;
  const clipboard = componentClipboard(win.navigator.clipboard, (message) =>
    log.push({ level: "warn", source: "editor", message }),
  );
  const commands = createEditorCommands({
    apps,
    // The commands that work the Dock do nothing until it is laid out.
    dock: {
      showPanel: (id) => dock.get()?.showPanel(id),
      applyPreset: (preset) => dock.get()?.applyPreset(preset),
      layout: () => dock.get()?.layout(),
      restore: (text) => dock.get()?.restore(text) ?? false,
      toggleMaximize: () => dock.get()?.toggleMaximize(),
      maximized: () => dock.get()?.maximized() ?? false,
      hasActiveGroup: () => dock.get()?.hasActiveGroup() ?? false,
      togglePopout: () => dock.get()?.togglePopout(),
      popped: () => dock.get()?.popped() ?? false,
      canPopOut: () => dock.get()?.canPopOut() ?? false,
    },
    axes,
    gizmo,
    stats,
    viewMode: cells.viewMode,
    viewportLayout: cells.layout,
    viewport: cells.control,
    console: log,
    profiler: profiling,
    palette: { open: () => paletteOpen.set({ doc: activeDocument }) },
    quickPick: { open: (pick) => paletteOpen.set({ doc: activeDocument, pick }) },
    layouts,
    notify,
    saveFile: (name, data) => download(root.ownerDocument, name, data),
    menuBar: {
      focus: () => root.querySelector<HTMLElement>("[role=menubar] > [role=menuitem]")?.focus(),
    },
    theme,
    viewportSettings: settings,
    language: language && {
      ...language,
      save: (preference: LanguagePreference) =>
        prefs.update("settings.toml", (doc) => {
          doc.locale = preference;
        }),
    },
    pickScene,
    shell:
      toggleDevTools || pickProject || openProject
        ? { toggleDevTools, pickProject, openProject }
        : undefined,
    mac,
    keyOverrides: keymap.overrides,
    clipboard,
    focusedComponent: () => focusedComponent(activeDocument),
    focusedMaterial: () => focusedMaterialEditor(activeDocument),
    report,
  });
  const ui: CommandUi = { commands, mac };
  /** Takes the key chords pressed in `doc`, and follows the focus into it; the result stops both. */
  const follow = (doc: Document) => {
    const unfollow = followFocus(doc, () => {
      activeDocument = doc;
    });
    const detach = attachKeymap(doc, commands, ui.mac);
    return () => {
      detach();
      unfollow();
      if (activeDocument === doc) activeDocument = root.ownerDocument;
    };
  };
  follow(root.ownerDocument);

  function Editor(): JSX.Element {
    owner = getOwner() ?? undefined;
    const error = (e: unknown) => report(e as Error);
    // Changes only when the Edit App's Session does, not with every other App's.
    const edit = createMemo(apps.edit);
    /** Material edits are written by the Edit App and previewed in the Play App too. */
    const materials = {
      edit: apps.edit,
      others: () => {
        const shown = apps.session();
        return shown && shown !== apps.edit() ? [shown] : [];
      },
    };
    const session = createMemo(apps.session);
    const shown = createMemo(() => apps.apps().find((a) => a.appId === apps.shown()));
    const play = createMemo(() => apps.apps().find((a) => a.appId === "play"));
    const playing = createMemo(() => play() !== undefined);
    /** Whether the Edit App has been listed yet: once it is, its leaving the list means it is gone. */
    let listed = false;
    const shownState = createMemo(() => {
      const list = apps.apps();
      listed ||= list.some((a) => a.appId === "edit");
      const failed = openError.get();
      const opening = failed !== undefined ? { failed } : listed ? "opened" : "opening";
      return viewportState(opening, list, apps.shown());
    });
    const playStatus = () => {
      const s = shownState();
      return s.kind === "play" ? s.status : undefined;
    };
    const showConsole = () => commands.execute("view.showPanel.console");
    createEffect(locale, (lang) => {
      const html = root.ownerDocument.documentElement;
      html.lang = lang;
      html.dir = "ltr";
    });
    createEffect(
      () => {
        const scene = edit()?.scene;
        if (!scene) return;
        const name = scene.path()?.split("/").pop() ?? m().shell.untitled;
        return m().shell.windowTitle({ scene: name, unsaved: scene.unsaved() });
      },
      {
        effect: (title) => {
          if (title) root.ownerDocument.title = title;
        },
        error,
      },
    );
    createEffect(
      () => {
        const scene = edit()?.scene;
        return scene && { path: scene.path() };
      },
      {
        effect: (opened) => {
          if (opened) sceneChanged?.(opened.path);
        },
        error,
      },
    );
    // The viewport shows the canvases of the App shown, the Edit App's in the cells the split
    // shows; a rebuild replaces an App's canvases by copies.
    createEffect(() => [apps.apps(), apps.shown(), cells.layout.get()] as const, {
      effect: ([listed, shown]) => {
        cells.show(listed.some((a) => a.appId === shown) ? shown : undefined);
      },
      error,
    });
    /** The Edit App's Session each cell's Window was last added in; `main` it always has. */
    const added = cellIndexes.map(() => state<Session | undefined>(undefined));
    // A cell's Window, added once it first shows and kept, disabled while the cell is hidden, for
    // as long as the Edit App lasts; a rebuild carries it over, and adding it again does nothing.
    createEffect(
      () => {
        const session = edit();
        return session && apps.shown() === "edit"
          ? { session, shown: shownCells(cells.layout.get()) }
          : undefined;
      },
      {
        effect: (cellsShown) => {
          if (!cellsShown) return;
          const { session, shown } = cellsShown;
          for (const i of shown) {
            if (i === 0 || added[i]?.get() === session) continue;
            apps.addWindow("edit", cellWindow(i)).then(
              () => added[i]?.set(session),
              (e) => {
                // A rebuild still under way after the retries: its new Session adds the Window.
                if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) report(e);
              },
            );
          }
        },
        error,
      },
    );
    createMemo(() => {
      const session = edit();
      if (session) showSelection(session);
    });
    // The timeline targets the selected Scene Instance, or the one the selected Entity is in, while
    // one Entity is selected alone. Each its own memo, so the preview is retargeted only when one of
    // them changes.
    const target = createMemo(() => {
      const s = edit();
      const alone = s?.inspect.selection().length === 1 ? s.inspect.selected() : undefined;
      return s && timelineTarget(alone, s.inspect.components(), s.tree.entities());
    });
    const targetEntity = createMemo(() => target()?.entity);
    const targetScene = createMemo(() => target()?.scene);
    createEffect(() => [edit(), targetEntity(), targetScene()] as const, {
      effect: ([session, entity, scene]) => {
        session?.timeline?.target(entity, scene).catch(report);
      },
      error,
    });
    // Each cell's Viewport, set up again on each build of the Edit App: the old App took its
    // render-side state (editor camera, Gizmo, Window size) with it, and its canvas is a new copy.
    // What a build's Viewport watches stops when the next one is set up.
    for (const i of cellIndexes) {
      createMemo(() => {
        const session = edit();
        if (!session || (i > 0 && added[i]?.get() !== session)) return;
        const canvas = cells.canvasOf(i);
        if (!canvas) return;
        const window = cellWindow(i);
        const preset = () => cells.layout.get().presets[i] ?? "perspective";
        // A new cell starts at the first one's pivot, through its own preset.
        const first = cells.controls[0]?.looking();
        const carried =
          cells.controls[i]?.camera() ?? (first && presetCamera(first, untrack(preset)));
        const control = controlViewport(session, canvas, {
          window,
          axes: axes.get,
          mode: gizmo.get,
          preset,
          viewMode: () => cells.viewModes[i]?.get() ?? "lit",
          snap: (keys) => activeSnap(settings.snap(), settings.steps(), keys, mac),
          grid: settings.grid,
          carried,
          perspective: cells.controls[i]?.perspective(),
          mac: platform === "mac",
        });
        cells.controls[i] = control;
        fitWindow(session.client, canvas, window, report, control.resized);
      });
    }
    createEffect(
      () =>
        cellIndexes.map((i) =>
          m().viewport.cellLabel({
            camera: presetTitles[cells.layout.get().presets[i] ?? "perspective"](m()),
            mode: viewModeTitles[cells.viewModes[i]?.get() ?? "lit"](m()),
          }),
        ),
      { effect: cells.label, error },
    );
    // A Window renders only while its cell and the viewport panel show.
    createEffect(
      () => {
        const session = edit();
        if (!session) return;
        const shown = shownCells(cells.layout.get());
        const panel = viewportShown();
        const windows = cellIndexes
          .filter((i) => i === 0 || added[i]?.get() === session)
          .map((i) => ({ window: cellWindow(i), enabled: panel && shown.includes(i) }));
        return { session, windows };
      },
      {
        effect: (enabled) => {
          for (const params of enabled?.windows ?? []) {
            enabled?.session.client.call("render.set_enabled", params).catch(report);
          }
        },
        error,
      },
    );
    // The statistics follow the App shown: a new Session, as Play starts or the App rebuilds,
    // stops the old polling and starts anew.
    createEffect(() => (stats.get() ? session() : undefined), {
      effect: (s) => {
        shownStats.set(s && {});
        return s && pollStats(s.client, shownStats.set);
      },
      error,
    });
    // During Play the Game view shows the Play App's `main` Window, and the viewport its
    // `viewport` Window through an editor camera.
    const playSession = createMemo(() => (apps.shown() === "play" ? apps.session() : undefined));
    /** The Play App's Session its `viewport` Window was last added in. */
    const playAdded = state<Session | undefined>(undefined);
    createEffect(playSession, {
      effect: (session) => {
        if (!session) return;
        apps.addWindow("play", "viewport").then(
          () => playAdded.set(session),
          (e) => {
            // A Play App stopped or rebuilt meanwhile: its next Session adds the Window.
            if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) report(e);
          },
        );
      },
      error,
    });
    createMemo(() => {
      const session = playSession();
      if (session && playAdded.get() === session) showSelection(session, ["viewport"]);
    });
    createMemo(() => {
      const session = playSession();
      const canvas = game.querySelector<HTMLCanvasElement>('canvas[data-app="play"]');
      if (session && canvas) {
        fitGame(session.client, game, canvas, gameSettings.get, report, gamePercent.set);
      }
    });
    // The Play App's Viewport, set up again on each of its builds; it starts from the camera of
    // the cell focused as Play starts, and goes with the Play App.
    createMemo(() => {
      const session = playSession();
      if (!session) cells.play = undefined;
      if (!session || playAdded.get() !== session) return;
      const canvas = cells.element.querySelector<HTMLCanvasElement>(
        'canvas[data-app="play"][data-window="viewport"]',
      );
      if (!canvas) return;
      const focused = () => cells.layout.get().focused;
      const cell = untrack(() => cells.controls[focused()]);
      const control = controlViewport(session, canvas, {
        window: "viewport",
        axes: axes.get,
        mode: gizmo.get,
        preset: () => cells.layout.get().presets[focused()] ?? "perspective",
        viewMode: () => cells.viewModes[focused()]?.get() ?? "lit",
        snap: (keys) => activeSnap(settings.snap(), settings.steps(), keys, mac),
        grid: settings.grid,
        carried: cells.play?.camera() ?? cell?.looking(),
        perspective: cells.play?.perspective() ?? cell?.perspective(),
        mac: platform === "mac",
      });
      cells.play = control;
      fitWindow(session.client, canvas, "viewport", report, control.resized);
    });
    // Each Play Window renders only while its panel shows.
    createEffect(
      () => {
        const session = playSession();
        if (!session) return;
        const windows = [{ window: "main", enabled: dock.get()?.shown("game") ?? true }];
        if (playAdded.get() === session) {
          windows.push({ window: "viewport", enabled: viewportShown() });
        }
        return { session, windows };
      },
      {
        effect: (play) => {
          for (const params of play?.windows ?? []) {
            play?.session.client.call("render.set_enabled", params).catch(report);
          }
        },
        error,
      },
    );
    // Run brings the Game view forward; Stop puts the viewport back where the Game view hid it.
    let wasPlaying = false;
    createEffect(() => [dock.get(), playing()] as const, {
      effect: ([d, now]) => {
        if (!d || now === wasPlaying) return;
        wasPlaying = now;
        if (now) return d.showPanel("game");
        const gamePanel = d.api.getPanel("game");
        if (
          gamePanel &&
          gamePanel.group.activePanel === gamePanel &&
          d.api.getPanel("viewport")?.group === gamePanel.group
        ) {
          d.showPanel("viewport");
        }
      },
      error,
    });
    panels = editorPanels({
      tree: () => (
        <Show when={session()} keyed>
          {(s) => (
            <TreePanel
              session={s}
              ui={ui}
              hiding={s === edit() ? renderHidingOf(s.undo) : undefined}
            />
          )}
        </Show>
      ),
      viewport: () => (
        <div class="icicle-viewport">
          {cells.element}
          {/* A failed rebuild's error, or the Game's own at run time; a good rebuild clears it. */}
          <ViewportOverlay
            state={shownState()}
            error={shownError(apps.apps(), apps.shown())}
            stats={shownStats.get()}
            onShowConsole={showConsole}
          />
        </div>
      ),
      treeActions: () => (
        <>
          <CommandButton ui={ui} id="entity.spawn">
            <Plus />
          </CommandButton>
          <CommandButton ui={ui} id="entity.despawn">
            <Minus />
          </CommandButton>
        </>
      ),
      viewportActions: () => <ViewportHeaderActions ui={ui} />,
      gameActions: () => <GameActions settings={gameSettings} percent={gamePercent.get} />,
      game: () => (
        <div class="icicle-game-frame">
          {game}
          {/* Over the Game's frame, which stays in the page for the next Play's canvas. */}
          <Show when={!playing()}>
            <EmptyState icon={<Gamepad2 />} title={m().game.empty}>
              <CommandButton ui={ui} id="run.toggle">
                <Play />
              </CommandButton>
            </EmptyState>
          </Show>
        </div>
      ),
      inspector: () => (
        <Show when={session()} keyed>
          {(s) => <InspectorPanel session={s} ui={ui} clipboard={clipboard} />}
        </Show>
      ),
      assets: () => (
        <Show when={session()} keyed>
          {(s) => (
            <AssetsPanel
              session={s}
              ui={ui}
              notify={notify}
              filesChangeable={() => apps.shown() === "edit"}
              materials={materials}
            />
          )}
        </Show>
      ),
      assetsActions: () => (
        <CommandButton ui={ui} id="assets.refresh">
          <RotateCw />
        </CommandButton>
      ),
      console: () => <ConsolePanel log={log} />,
      consoleActions: () => <ConsoleActions log={log} ui={ui} />,
      profiler: () => <ProfilerPanel profiler={profiling} ui={ui} tab={profilerTab} />,
      profilerActions: () => (
        <ProfilerActions
          profiler={profiling}
          ui={ui}
          app={session() ? (apps.shown() === "play" ? "play" : "edit") : undefined}
        />
      ),
      timeline: () => (
        <Show when={session()} keyed>
          {(s) => <TimelinePanel session={s} timeline={edit()?.timeline} ui={ui} />}
        </Show>
      ),
      keymap: () => <KeymapPanel ui={ui} keymap={keymap} confirming={confirmingKeys} />,
      keymapActions: () => <KeymapActions confirming={confirmingKeys} />,
    });
    return (
      <div
        class="icicle-editor"
        data-mode={shownState().kind === "play" ? "play" : "edit"}
        data-play-status={playStatus()}
      >
        <style>
          {themeCss()}
          {css}
        </style>
        <div data-region="toolbar">
          <div class="icicle-toolbar-start">
            <MenuBar ui={ui} />
            {/* The Scene file commands act on the Edit App's, during Play too. */}
            <Show when={edit()} keyed>
              {(s) => <SceneName session={s} />}
            </Show>
          </div>
          <div role="toolbar" class="icicle-run-controls" aria-label={m().shell.runControlsLabel}>
            <CommandButton ui={ui} id="run.toggle">
              {play() ? <Square /> : <Play />}
            </CommandButton>
            <CommandButton ui={ui} id="run.togglePause">
              {play()?.status === "paused" ? <Play /> : <Pause />}
            </CommandButton>
            <CommandButton ui={ui} id="run.step">
              <StepForward />
            </CommandButton>
          </div>
          <div class="icicle-toolbar-end">
            <CommandButton ui={ui} id="palette.open">
              <Search />
            </CommandButton>
          </div>
        </div>
        <Show when={paletteOpen.get()} keyed>
          {({ doc, pick }) => {
            const close = () => paletteOpen.set(undefined);
            const palette = () =>
              pick ? (
                <QuickPick {...pick} onClose={close} />
              ) : (
                <CommandPalette ui={ui} onClose={close} />
              );
            // In a popout window, its own: the focus stays in that window.
            return doc === root.ownerDocument ? (
              palette()
            ) : (
              <Portal mount={doc.body}>{palette()}</Portal>
            );
          }}
        </Show>
        <div data-region="prompts">
          <ScenePrompts apps={apps} recovering={recovering} />
        </div>
        <div class="icicle-dock" ref={dockHost} />
        <footer
          data-region="status"
          data-app-mode={shown()?.mode}
          data-app-status={shown()?.status}
        >
          <Show
            when={shown()}
            fallback={
              <span>
                {openError.get() === undefined
                  ? m().shell.opening
                  : m().shell.openFailed({ error: openError.get() ?? "" })}
              </span>
            }
          >
            {(app) => (
              <span class="icicle-app-state">
                {m().shell.appState({
                  play: app().mode === "play",
                  paused: app().status === "paused",
                })}
              </span>
            )}
          </Show>
          <Show when={apps.playOutdated()}>
            <span class="icicle-warning">{m().shell.playOutdated}</span>
          </Show>
          <span role="status">{notice.get()}</span>
          {/* Mostly the engine's own errors, which are data. */}
          <span role="alert" translate="no">
            <Show when={problem.get()}>
              {(message) => (
                <button type="button" title={message()} onClick={showConsole}>
                  {message()}
                </button>
              )}
            </Show>
          </span>
          <ConsoleCounts log={log} onOpen={showConsole} />
        </footer>
      </div>
    );
  }

  // An error no effect handles would otherwise stop every update on the page.
  render(
    () => (
      <Errored
        fallback={(error) => {
          createEffect(error, (e) => report(e as Error));
          return (
            <pre role="alert" translate="no">
              {String(error())}
            </pre>
          );
        }}
      >
        <Editor />
      </Errored>
    ),
    root,
  );
  // The Dock lays out in the page, so the first canvas is made at the viewport's size.
  flush();
  (async () => {
    await themeLoaded;
    const created = await createDock(dockHost as HTMLDivElement, owner as Owner, {
      panels,
      store: layout,
      viewport: cells.layout,
      console: log.prefs,
      game: gameSettings,
      report,
      popoutUrl,
      popout: follow,
    });
    dock.set(created);
    runWithOwner(owner as Owner, () => onCleanup(() => created.dispose()));
    recovering.set(await apps.open({ path: scene, recover }));
  })().catch((e: Error) => {
    openError.set(e.message);
    log.push({ level: "error", source: "editor", message: e.message });
  });
  return { canvas: cells.canvas };
}
