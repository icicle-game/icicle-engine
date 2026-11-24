/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import { computed, effect, type Signal, signal, untracked } from "@preact/signals";
import { type JSX, render } from "preact";
import { type AppSessions, appSessions, type Connect, type Session } from "./app-sessions.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import type { EditorCamera } from "./editor-camera.ts";
import { InspectorPanel, TreePanel } from "./panels.tsx";
import { RunControls } from "./run-controls.tsx";
import { type PickScene, SceneBar } from "./scene-bar.tsx";
import { controlViewport, type GizmoAxes } from "./viewport.ts";

export { type LoggedCall, logCalls } from "./call-log.ts";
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
  const status = signal("opening…");
  const problem = signal("");
  const report = (e: Error) => {
    problem.value = e.message;
  };
  const recovering = signal(false);
  const axes = signal<GizmoAxes>("world");
  const apps = appSessions(connect, report);
  render(
    <Editor
      apps={apps}
      status={status}
      problem={problem}
      report={report}
      axes={axes}
      toolbar={(s) => <SceneBar session={s} pickScene={pickScene} recovering={recovering} />}
    />,
    root,
  );
  apps.open({ path: scene, recover }).then(
    (recovered) => {
      recovering.value = recovered;
    },
    (e: Error) => {
      status.value = `Opening the Project failed: ${e.message}`;
    },
  );
  // Changes only when the Edit App's Session does, not with every other App's.
  const edit = computed(() => apps.edit());
  effect(() => {
    const scene = edit.value?.scene;
    if (scene) sceneChanged?.(scene.path());
  });
  // The viewport shows the canvas of the App shown; a rebuild replaces an App's canvas by a copy.
  effect(() => {
    const listed = apps.apps();
    const shown = apps.shown();
    for (const canvas of root.querySelectorAll<HTMLCanvasElement>("[data-app]")) {
      canvas.hidden = canvas.dataset.app !== shown || !listed.some((a) => a.appId === shown);
    }
  });
  // The Edit App's viewport, set up again on each of its builds: the old App took its render-side
  // state (editor camera, Highlight, Gizmo, window size) with it, and its canvas is a new copy.
  let camera: () => EditorCamera | undefined = () => undefined;
  effect(() => {
    const session = edit.value;
    const canvas = root.querySelector<HTMLCanvasElement>('canvas[data-app="edit"]');
    if (!session || !canvas) return;
    const carried = camera();
    camera = untracked(() => controlViewport(session, canvas, () => axes.value, carried));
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

function Editor({
  apps,
  status,
  problem,
  report,
  axes,
  toolbar,
}: {
  apps: AppSessions;
  status: Signal<string>;
  problem: Signal<string>;
  report: (error: Error) => void;
  axes: Signal<GizmoAxes>;
  toolbar: (session: Session) => JSX.Element;
}) {
  const session = apps.session();
  const shown = apps.apps().find((a) => a.appId === apps.shown());
  return (
    <div class="icicle-editor">
      <style>{css}</style>
      <div data-panel="toolbar" style={{ gridArea: "toolbar" }}>
        {session && toolbar(session)}
        <select
          aria-label="Gizmo axes"
          value={axes.value}
          onChange={(e) => {
            axes.value = e.currentTarget.value as GizmoAxes;
          }}
        >
          <option value="world">World axes</option>
          <option value="local">Local axes</option>
        </select>
        <RunControls apps={apps} report={report} />
      </div>
      <section data-panel="tree" style={{ gridArea: "tree" }}>
        {session ? <TreePanel session={session} /> : <h2>Entities</h2>}
      </section>
      <div data-panel="viewport" style={{ gridArea: "viewport" }}>
        {/* Holds the Apps' canvases, which Preact leaves alone. */}
        <div class="frames" />
        {/* A failed rebuild's, or the Game's own at run time; a good rebuild clears it. */}
        {shown?.lastError !== undefined && (
          <pre role="alert">
            The {shown.appId} App's last error:{"\n"}
            {shown.lastError}
          </pre>
        )}
      </div>
      <section data-panel="inspector" style={{ gridArea: "inspector" }}>
        {session ? <InspectorPanel session={session} /> : <h2>Inspector</h2>}
      </section>
      <section data-panel="assets" style={{ gridArea: "assets" }}>
        {session ? <AssetsPanel session={session} /> : <h2>Assets</h2>}
      </section>
      <footer
        data-panel="status"
        data-app-mode={shown?.mode}
        data-app-status={shown?.status}
        style={{ gridArea: "status" }}
      >
        {shown ? `${shown.mode} · ${shown.status}` : status.value}
        {apps.playOutdated() && " · the Game's code changed: Stop and Run again to play it"}
        <span role="alert">{problem.value}</span>
      </footer>
    </div>
  );
}
