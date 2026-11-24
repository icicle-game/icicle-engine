/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import { type JSX, render } from "@solidjs/web";
import { createEffect, createMemo, createSignal, Errored, Show } from "solid-js";
import { appSessions, type Connect } from "./app-sessions.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import type { EditorCamera } from "./editor-camera.ts";
import { locale, m } from "./i18n/i18n.ts";
import { InspectorPanel, TreePanel } from "./panels.tsx";
import { RunControls } from "./run-controls.tsx";
import { type PickScene, SceneBar } from "./scene-bar.tsx";
import { state } from "./state.ts";
import { controlViewport, type GizmoAxes } from "./viewport.ts";

export { type LoggedCall, logCalls } from "./call-log.ts";
export { type Locale, matchLocale, setLocale } from "./i18n/i18n.ts";
export type { PickScene } from "./scene-bar.tsx";

export interface EditorOptions {
  readonly connect: Connect;
  /** Native file dialogs, where the Editor has them. */
  readonly pickScene?: PickScene | undefined;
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
  --border: #3a3d44; --panel: #24262b; --text: #d7dae0; --muted: #8b909a;
  position: fixed; inset: 0; display: grid; color: var(--text); background: var(--panel);
  font: 13px system-ui, sans-serif; gap: 1px; background-color: var(--border);
  grid-template: "toolbar toolbar toolbar" 36px "tree viewport inspector" 1fr
    "assets assets assets" 180px "status status status" 24px / 240px 1fr 300px;
}
.icicle-editor > * { background: var(--panel); overflow: hidden; padding: 4px 8px; }
.icicle-editor h2 { margin: 0; font-size: 11px; text-transform: uppercase; color: var(--muted); }
.icicle-editor [data-panel=viewport] { padding: 0; position: relative; }
.icicle-editor .frames { width: 100%; height: 100%; }
.icicle-editor .frames canvas { display: block; width: 100%; height: 100%; }
.icicle-editor .frames canvas[hidden] { display: none; }
.icicle-editor [data-panel=viewport] [role=alert] {
  position: absolute; inset: auto 0 0; margin: 0; padding: 8px; max-height: 50%; overflow: auto;
  white-space: pre-wrap; color: #e87b7b; background: #1b1d21e0;
}
.icicle-editor [data-panel=toolbar] { display: flex; gap: 4px; align-items: center; }
.icicle-editor [data-panel=status] { color: var(--muted); }
.icicle-editor [data-panel=status] [role=alert] { color: #e87b7b; margin-left: 1em; }
.icicle-editor [data-panel=tree], .icicle-editor [data-panel=inspector] { overflow: auto; }
.icicle-editor header { display: flex; gap: 4px; align-items: center; }
.icicle-editor header h2 { flex: 1; }
.icicle-editor ul { list-style: none; margin: 0; padding-left: 12px; }
.icicle-editor .roots { padding: 0; min-height: 100%; }
.icicle-editor li > button { border: 0; background: none; padding: 1px 4px; white-space: nowrap; }
.icicle-editor li > button[aria-current=true] { background: #3d5a80; }
.icicle-editor fieldset { border: 0; border-top: 1px solid var(--border); margin: 4px 0; padding: 4px 0; }
.icicle-editor legend { display: flex; gap: 4px; width: 100%; padding: 0; }
.icicle-editor .field { display: grid; grid-template-columns: 80px 1fr; gap: 4px; margin: 2px 0; }
.icicle-editor .field > span { color: var(--muted); overflow: hidden; text-overflow: ellipsis; }
.icicle-editor .items { display: flex; flex-wrap: wrap; gap: 2px; }
.icicle-editor .items > * { flex: 1 1 48px; min-width: 0; }
.icicle-editor .items > button { flex: 0 0 auto; }
.icicle-editor input, .icicle-editor select, .icicle-editor button {
  font: inherit; color: var(--text); background: #1b1d21; border: 1px solid var(--border);
}
.icicle-editor code { word-break: break-all; color: var(--muted); }
`;

/**
 * Opens the Project's start Scene in an Edit App and shows the Editor in `root`; the page gives
 * the Host the Editor's `canvas` for each App it creates.
 */
export function startEditor(
  root: HTMLElement,
  { connect, pickScene, scene, recover = false, sceneChanged }: EditorOptions,
): Viewport {
  /** Why the Project did not open; none while it opens or once it has. */
  const openError = state<string | undefined>(undefined);
  const problem = state("");
  const report = (e: Error) => problem.set(e.message);
  const recovering = state(false);
  const apps = appSessions(connect, report);

  function Editor(): JSX.Element {
    const [axes, setAxes] = createSignal<GizmoAxes>("world");
    const error = (e: unknown) => report(e as Error);
    // Changes only when the Edit App's Session does, not with every other App's.
    const edit = createMemo(apps.edit);
    const session = createMemo(apps.session);
    const shown = createMemo(() => apps.apps().find((a) => a.appId === apps.shown()));
    createEffect(locale, (lang) => {
      const html = root.ownerDocument.documentElement;
      html.lang = lang;
      html.dir = "ltr";
    });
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
        for (const canvas of root.querySelectorAll<HTMLCanvasElement>("[data-app]")) {
          canvas.hidden = canvas.dataset.app !== shown || !listed.some((a) => a.appId === shown);
        }
      },
      error,
    });
    // The Edit App's viewport, set up again on each of its builds: the old App took its render-side
    // state (editor camera, Highlight, Gizmo, window size) with it, and its canvas is a new copy.
    // What a build's viewport watches stops when the next one is set up.
    let camera: () => EditorCamera | undefined = () => undefined;
    createMemo(() => {
      const session = edit();
      const canvas = root.querySelector<HTMLCanvasElement>('canvas[data-app="edit"]');
      if (!session || !canvas) return;
      camera = controlViewport(session, canvas, axes, camera());
    });
    return (
      <div class="icicle-editor">
        <style>{css}</style>
        <div data-panel="toolbar" style={{ "grid-area": "toolbar" }}>
          <Show when={session()} keyed>
            {(s) => <SceneBar session={s} pickScene={pickScene} recovering={recovering} />}
          </Show>
          <select
            aria-label={m().shell.gizmoAxesLabel}
            value={axes()}
            onChange={(e) => setAxes(e.currentTarget.value as GizmoAxes)}
          >
            <option value="world">{m().shell.worldAxes}</option>
            <option value="local">{m().shell.localAxes}</option>
          </select>
          <RunControls apps={apps} report={report} />
        </div>
        <section data-panel="tree" style={{ "grid-area": "tree" }}>
          <Show when={session()} keyed fallback={<h2>{m().tree.title}</h2>}>
            {(s) => <TreePanel session={s} />}
          </Show>
        </section>
        <div data-panel="viewport" style={{ "grid-area": "viewport" }}>
          {/* Holds the Apps' canvases, which Solid leaves alone. */}
          <div class="frames" />
          {/* A failed rebuild's, or the Game's own at run time; a good rebuild clears it. */}
          <Show when={shown()?.lastError !== undefined}>
            <pre role="alert">
              <span>{m().viewport.lastError({ appId: shown()?.appId ?? "" })}</span>
              {"\n"}
              <span translate="no">{shown()?.lastError}</span>
            </pre>
          </Show>
        </div>
        <section data-panel="inspector" style={{ "grid-area": "inspector" }}>
          <Show when={session()} keyed fallback={<h2>{m().inspector.title}</h2>}>
            {(s) => <InspectorPanel session={s} />}
          </Show>
        </section>
        <section data-panel="assets" style={{ "grid-area": "assets" }}>
          <Show when={session()} keyed fallback={<h2>{m().assets.title}</h2>}>
            {(s) => <AssetsPanel session={s} />}
          </Show>
        </section>
        <footer
          data-panel="status"
          data-app-mode={shown()?.mode}
          data-app-status={shown()?.status}
          style={{ "grid-area": "status" }}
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
            {(app) => <span translate="no">{`${app().mode} · ${app().status}`}</span>}
          </Show>
          <Show when={apps.playOutdated()}>
            {" · "}
            <span>{m().shell.playOutdated}</span>
          </Show>
          {/* Mostly the engine's own errors, which are data. */}
          <span role="alert" translate="no">
            {problem.get()}
          </span>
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
  apps.open({ path: scene, recover }).then(recovering.set, (e: Error) => {
    openError.set(e.message);
  });
  return {
    canvas(appId) {
      const frames = root.querySelector(".frames") as HTMLElement;
      // Left by an earlier App of that appId, now gone.
      for (const old of frames.querySelectorAll(`[data-app="${appId}"]`)) old.remove();
      const canvas = root.ownerDocument.createElement("canvas");
      canvas.dataset.app = appId;
      canvas.hidden = true;
      canvas.width = Math.round(frames.clientWidth * devicePixelRatio);
      canvas.height = Math.round(frames.clientHeight * devicePixelRatio);
      frames.append(canvas);
      return canvas;
    },
  };
}
