/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import "virtual:dockview.css";
import "./theme/theme.css";
import { type JSX, render } from "@solidjs/web";
import {
  createEffect,
  createMemo,
  Errored,
  flush,
  getOwner,
  type Owner,
  onCleanup,
  runWithOwner,
  Show,
} from "solid-js";
import { appSessions, type Connect } from "./app-sessions.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { CommandPalette } from "./command-palette.tsx";
import { consoleLog } from "./console-log.ts";
import { ConsoleActions, ConsoleCounts, ConsolePanel } from "./console-panel.tsx";
import { createDock, type Dock } from "./dock.tsx";
import { createEditorCommands } from "./editor-commands.ts";
import { locale, m } from "./i18n/i18n.ts";
import { InspectorPanel } from "./inspector-panel.tsx";
import { attachKeymap } from "./keymap.ts";
import { editorPanels, type LayoutStore, type PanelDef } from "./layout.ts";
import { CommandButton, type CommandUi, MenuBar } from "./menu.tsx";
import { type PickScene, SceneName, ScenePrompts } from "./scene-bar.tsx";
import { state } from "./state.ts";
import { Minus, Pause, Play, Plus, RotateCw, Search, Square, StepForward } from "./theme/icons.ts";
import { themeCss } from "./theme/tokens.ts";
import { TreePanel } from "./tree-panel.tsx";
import { viewHidingOf } from "./view-hiding.ts";
import {
  controlViewport,
  fitWindow,
  type GizmoAxes,
  type ViewMode,
  type ViewportControl,
} from "./viewport.ts";
import { ViewportHeaderActions, ViewportOverlay } from "./viewport-chrome.tsx";
import { shownError, viewportState } from "./viewport-state.ts";
import { pollStats, type ViewportStats } from "./viewport-stats.ts";

export { type LoggedCall, logCalls } from "./call-log.ts";
export { type Locale, matchLocale, setLocale } from "./i18n/i18n.ts";
export type { LayoutStore } from "./layout.ts";
export type { PickScene } from "./scene-bar.tsx";

export interface EditorOptions {
  readonly connect: Connect;
  /** Where the Dock's Layout is kept. */
  readonly layout: LayoutStore;
  /** Native file dialogs, where the Editor has them. */
  readonly pickScene?: PickScene | undefined;
  /** The Shell's developer tools, where the Editor has them. */
  readonly toggleDevTools?: (() => void) | undefined;
  /** Which platform's key chords the Editor takes and shows: ⌘ on macOS, Ctrl elsewhere. */
  readonly platform?: "mac" | "other" | undefined;
  /** The Scene file to open instead of the start Scene, as on a reload. */
  readonly scene?: string | undefined;
  /** Whether to open the Scene's recovery Scene, if it has one, as after a crash. */
  readonly recover?: boolean | undefined;
  /** Hears which Scene file is open, so a reload can open it again. */
  readonly sceneChanged?: ((path: string | undefined) => void) | undefined;
}

export interface Viewport {
  /** A new canvas in the viewport, sized to it, for the Host to give the App `appId`. */
  canvas(appId: string): HTMLCanvasElement;
}

const css = `
.icicle-editor {
  position: fixed; inset: 0; display: grid; gap: 1px; background: var(--bg-frame);
  grid-template-rows: var(--size-toolbar) auto minmax(0, 1fr) var(--size-statusbar);
}
.icicle-editor > [data-region=toolbar], .icicle-editor > [data-region=status] {
  overflow: hidden; padding: var(--space-4) var(--space-8);
}
.icicle-editor h2 {
  margin: 0; font: var(--weight-medium) var(--font-sm) / var(--size-control) var(--font-ui);
  overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.icicle-editor .icicle-panel {
  box-sizing: border-box; height: 100%; overflow: auto; padding: var(--space-4) var(--space-8);
  background: var(--bg-panel); outline: none;
}
.icicle-editor .icicle-panel[data-panel=viewport] { padding: 0; overflow: hidden; }
/* The frame is always 2px wide, so a change of mode never resizes the canvas inside it. */
.icicle-editor .icicle-viewport {
  position: relative; box-sizing: border-box; height: 100%; border: 2px solid transparent;
}
.icicle-editor[data-mode=play] .icicle-viewport { border-color: var(--play-fg); }
.icicle-editor[data-play-status=paused] .icicle-viewport { border-style: dashed; }
.icicle-editor[data-mode=play] .icicle-tab[data-tab=viewport] .icicle-tab-title::before {
  content: ""; display: inline-block; width: 6px; height: 6px; margin-inline-end: var(--space-4);
  border-radius: 50%; background: var(--play-fg); vertical-align: middle;
}
.icicle-editor .frames { width: 100%; height: 100%; }
.icicle-editor .frames canvas { display: block; width: 100%; height: 100%; }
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
.icicle-editor ul { list-style: none; margin: 0; padding-inline-start: var(--size-indent); }
.icicle-editor li > button {
  border: 0; background: none; padding: var(--space-2) var(--space-4); white-space: nowrap;
  border-radius: var(--radius-control); outline-offset: -2px;
}
.icicle-editor li > button:hover { background: var(--row-bg-hover); }
.icicle-editor li > button[aria-current=true] { background: var(--selection-bg-unfocused); }
.icicle-editor [data-panel]:focus-within li > button[aria-current=true] { background: var(--selection-bg-focused); }
.icicle-editor fieldset:not(.icicle-vector, .icicle-section) {
  border: 0; border-top: 1px solid var(--border-subtle); margin: var(--space-4) 0;
  padding: var(--space-4) 0; display: flex; flex-direction: column; gap: var(--space-2); min-width: 0;
}
.icicle-editor legend {
  display: flex; gap: var(--space-4); align-items: center; width: 100%; padding: 0;
  font-weight: var(--weight-medium);
}
.icicle-editor .items { display: flex; flex-wrap: wrap; gap: var(--space-2); flex: 1; min-width: 0; }
.icicle-editor .items > * { flex: 1 1 48px; min-width: 0; }
.icicle-editor .items > button { flex: 0 0 auto; }
.icicle-editor .icicle-property-field > div { flex: 1; min-width: 0; display: flex; flex-direction: column; gap: var(--space-2); }
.icicle-editor code { word-break: break-all; color: var(--text-secondary); }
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
    pickScene,
    toggleDevTools,
    platform = "other",
    scene,
    recover = false,
    sceneChanged,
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
  const recovering = state(false);
  const apps = appSessions(connect, report, log);
  // Holds the Apps' canvases. Neither Solid nor the Dock ever makes it again: the viewport panel
  // only shows it, and a canvas the Host has handed to an App cannot be made again.
  const frames = root.ownerDocument.createElement("div");
  frames.className = "frames";
  let owner: Owner | undefined;
  let dockHost: HTMLDivElement | undefined;
  let panels: PanelDef[] = [];
  let dock: Dock | undefined;
  let viewport: ViewportControl | undefined;
  const axes = state<GizmoAxes>("world");
  const stats = state(false);
  const viewMode = state<ViewMode>("lit");
  /** The shown App's statistics while they are on. */
  const shownStats = state<ViewportStats | undefined>(undefined);
  const paletteOpen = state(false);
  const commands = createEditorCommands({
    apps,
    // The commands that work the Dock do nothing until it is laid out.
    dock: {
      showPanel: (id) => dock?.showPanel(id),
      resetLayout: () => dock?.resetLayout(),
      toggleMaximize: () => dock?.toggleMaximize(),
      maximized: () => dock?.maximized() ?? false,
      hasActiveGroup: () => dock?.hasActiveGroup() ?? false,
    },
    axes,
    stats,
    viewMode,
    viewport: () => viewport,
    console: log,
    palette: { open: () => paletteOpen.set(true) },
    menuBar: {
      focus: () => root.querySelector<HTMLElement>("[role=menubar] > [role=menuitem]")?.focus(),
    },
    pickScene,
    shell: toggleDevTools && { toggleDevTools },
    report,
  });
  const ui: CommandUi = { commands, mac: platform === "mac" };
  attachKeymap(root.ownerDocument, commands, ui.mac, () =>
    apps.shown() === "play" ? "play" : "edit",
  );

  function Editor(): JSX.Element {
    owner = getOwner() ?? undefined;
    const error = (e: unknown) => report(e as Error);
    // Changes only when the Edit App's Session does, not with every other App's.
    const edit = createMemo(apps.edit);
    const session = createMemo(apps.session);
    const shown = createMemo(() => apps.apps().find((a) => a.appId === apps.shown()));
    const play = createMemo(() => apps.apps().find((a) => a.appId === "play"));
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
    // The viewport shows the canvas of the App shown; a rebuild replaces an App's canvas by a copy.
    createEffect(() => [apps.apps(), apps.shown()] as const, {
      effect: ([listed, shown]) => {
        for (const canvas of frames.querySelectorAll<HTMLCanvasElement>("[data-app]")) {
          canvas.hidden = canvas.dataset.app !== shown || !listed.some((a) => a.appId === shown);
        }
      },
      error,
    });
    // The Edit App's viewport, set up again on each of its builds: the old App took its render-side
    // state (editor camera, Highlight, Gizmo, window size) with it, and its canvas is a new copy.
    // What a build's viewport watches stops when the next one is set up.
    createMemo(() => {
      const session = edit();
      const canvas = frames.querySelector<HTMLCanvasElement>('canvas[data-app="edit"]');
      if (!session || !canvas) return;
      viewport = controlViewport(session, canvas, axes.get, viewMode.get, viewport?.camera());
      fitWindow(session.client, canvas, report, viewport.resized);
    });
    // The statistics follow the App shown: a new Session, as Play starts or the App rebuilds,
    // stops the old polling and starts anew.
    createEffect(() => (stats.get() ? session() : undefined), {
      effect: (s) => {
        shownStats.set(s && {});
        return s && pollStats(s.client, shownStats.set);
      },
      error,
    });
    // The Play App's window follows the viewport too.
    createMemo(() => {
      const session = apps.shown() === "play" ? apps.session() : undefined;
      const canvas = frames.querySelector<HTMLCanvasElement>('canvas[data-app="play"]');
      if (session && canvas) fitWindow(session.client, canvas, report);
    });
    panels = editorPanels({
      tree: () => (
        <Show when={session()} keyed>
          {(s) => (
            <TreePanel
              session={s}
              ui={ui}
              hiding={s === edit() ? viewHidingOf(s.undo) : undefined}
            />
          )}
        </Show>
      ),
      viewport: () => (
        <div class="icicle-viewport">
          {frames}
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
      inspector: () => (
        <Show when={session()} keyed>
          {(s) => <InspectorPanel session={s} ui={ui} />}
        </Show>
      ),
      assets: () => (
        <Show when={session()} keyed>
          {(s) => <AssetsPanel session={s} />}
        </Show>
      ),
      assetsActions: () => (
        <CommandButton ui={ui} id="assets.refresh">
          <RotateCw />
        </CommandButton>
      ),
      console: () => <ConsolePanel log={log} />,
      consoleActions: () => <ConsoleActions log={log} />,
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
        <Show when={paletteOpen.get()}>
          <CommandPalette ui={ui} onClose={() => paletteOpen.set(false)} />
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
    const created = await createDock(dockHost as HTMLDivElement, owner as Owner, {
      panels,
      store: layout,
      report,
    });
    dock = created;
    runWithOwner(owner as Owner, () => onCleanup(() => created.dispose()));
    recovering.set(await apps.open({ path: scene, recover }));
  })().catch((e: Error) => {
    openError.set(e.message);
    log.push({ level: "error", source: "editor", message: e.message });
  });
  return {
    canvas(appId) {
      // Left by an earlier App of that appId, now gone.
      for (const old of frames.querySelectorAll(`[data-app="${appId}"]`)) old.remove();
      const canvas = root.ownerDocument.createElement("canvas");
      canvas.dataset.app = appId;
      canvas.hidden = true;
      const dpr = root.ownerDocument.defaultView?.devicePixelRatio ?? 1;
      canvas.width = Math.round(frames.clientWidth * dpr);
      canvas.height = Math.round(frames.clientHeight * dpr);
      frames.append(canvas);
      return canvas;
    },
  };
}
