/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import {
  type Changes,
  createInspectionClient,
  type Send,
} from "@icicle-engine/core/protocol-client";
import { effect, type Signal, signal } from "@preact/signals";
import { type JSX, render } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";
import { AssetsPanel } from "./asset-panel.tsx";
import { entityTree } from "./entity-tree.ts";
import { inspector } from "./inspector.ts";
import { InspectorPanel, type Session, TreePanel } from "./panels.tsx";
import { type PickScene, SceneBar } from "./scene-bar.tsx";
import { recoveryPath, sceneFile } from "./scene-file.ts";
import { undoStack } from "./undo-stack.ts";
import { controlViewport } from "./viewport.ts";

export type { PickScene } from "./scene-bar.tsx";

export interface EditorOptions {
  /**
   * Opens a client of the App `appId`, or of the Host alone without one, on the same endpoint
   * agents reach through the Relay; `notify` receives its notifications.
   */
  readonly connect: (
    appId?: string,
    options?: { readonly notify?: (message: string) => void },
  ) => Send;
  /** The canvas the Host gives the Edit App to present to. */
  readonly viewport: HTMLCanvasElement;
  /** Native file dialogs, where the Editor has them. */
  readonly pickScene?: PickScene | undefined;
  /** The Scene file to open instead of the start Scene, as on a reload. */
  readonly scene?: string | undefined;
  /** Whether to open the Scene's recovery Scene, if it has one, as after a crash. */
  readonly recover?: boolean | undefined;
  /** Hears which Scene file is open, so a reload can open it again. */
  readonly sceneChanged?: ((path: string | undefined) => void) | undefined;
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
.icicle-editor [data-panel=viewport] { padding: 0; }
.icicle-editor [data-panel=viewport] canvas { display: block; width: 100%; height: 100%; }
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
.icicle-editor input, .icicle-editor select, .icicle-editor button {
  font: inherit; color: var(--text); background: #1b1d21; border: 1px solid var(--border);
}
.icicle-editor code { word-break: break-all; color: var(--muted); }
`;

/** Opens the Project's start Scene in an Edit App and shows the Editor in `root`. */
export function startEditor(
  root: HTMLElement,
  { connect, viewport, pickScene, scene: reopen, recover = false, sceneChanged }: EditorOptions,
): void {
  const status = signal("opening…");
  const problem = signal("");
  const session = signal<Session | undefined>(undefined);
  const report = (e: Error) => {
    problem.value = e.message;
  };
  const recovering = signal(false);
  render(
    <Editor
      viewport={viewport}
      status={status}
      problem={problem}
      session={session}
      toolbar={(s) => <SceneBar session={s} pickScene={pickScene} recovering={recovering} />}
    />,
    root,
  );
  open().catch((e: Error) => {
    status.value = `Opening the Project failed: ${e.message}`;
  });

  async function open(): Promise<void> {
    const host = createInspectionClient(connect());
    const { startScene } = await host.call("host.project");
    const path = reopen ?? startScene;
    const create = (scene: string | undefined) =>
      host.call("host.create_app", { appId: "edit", mode: "edit", scene });
    // A new App, not a load into this one: that keeps the World Hash it had before the crash.
    recovering.value =
      recover &&
      (await create(recoveryPath(path)).then(
        () => true,
        () => false,
      ));
    if (!recovering.value) await create(path);
    const client = createInspectionClient(connect("edit", { notify }));
    const tree = entityTree(client);
    const inspect = inspector(client);
    const scene = await sceneFile(client, path, { report, recovered: recovering.value });
    /** What hears each subscription's results, by subscription. */
    const listeners = new Map<number, (result: unknown) => void>();
    function notify(message: string): void {
      const { method, params } = JSON.parse(message);
      // Every change to the Apps, a pause or a rebuild among them, may change what app.info says.
      if (method === "host.apps_changed") refresh().catch(report);
      if (method === "rpc.notify" && params.result)
        listeners.get(params.subscription)?.(params.result);
    }
    const subscribe: Session["subscribe"] = async (method, listener) => {
      const { subscription } = await client.call("rpc.subscribe", { method });
      listeners.set(subscription, listener as (result: unknown) => void);
    };
    const refresh = async () => {
      const { mode, paused } = await client.call("app.info");
      status.value = `${mode} · ${paused ? "paused" : "running"}`;
    };
    await refresh();
    const { components: schemas } = await client.call("registry.schema");
    // Subscribed before the first read, so no change falls between the two.
    await subscribe("world.changes", (changes: Changes) => {
      tree.apply(changes).catch(report);
      inspect.apply(changes).catch(report);
      scene.changed().catch(report);
    });
    await tree.load();
    effect(() => sceneChanged?.(scene.path.value));
    const undo = undoStack(client);
    session.value = { client, subscribe, tree, inspect, schemas, report, undo, scene };
    controlViewport(session.value, viewport);
  }
}

function Editor({
  viewport,
  status,
  problem,
  session,
  toolbar,
}: {
  viewport: HTMLCanvasElement;
  status: Signal<string>;
  problem: Signal<string>;
  session: Signal<Session | undefined>;
  toolbar: (session: Session) => JSX.Element;
}) {
  const slot = useRef<HTMLDivElement>(null);
  // Runs within render, so the canvas has its size before the Host hands it to the Edit App.
  useLayoutEffect(() => {
    const panel = slot.current;
    if (!panel) return;
    panel.append(viewport);
    viewport.width = Math.round(panel.clientWidth * devicePixelRatio);
    viewport.height = Math.round(panel.clientHeight * devicePixelRatio);
  }, [viewport]);
  return (
    <div class="icicle-editor">
      <style>{css}</style>
      <div data-panel="toolbar" style={{ gridArea: "toolbar" }}>
        {session.value && toolbar(session.value)}
      </div>
      <section data-panel="tree" style={{ gridArea: "tree" }}>
        {session.value ? <TreePanel session={session.value} /> : <h2>Entities</h2>}
      </section>
      <div data-panel="viewport" style={{ gridArea: "viewport" }} ref={slot} />
      <section data-panel="inspector" style={{ gridArea: "inspector" }}>
        {session.value ? <InspectorPanel session={session.value} /> : <h2>Inspector</h2>}
      </section>
      <section data-panel="assets" style={{ gridArea: "assets" }}>
        {session.value ? <AssetsPanel session={session.value} /> : <h2>Assets</h2>}
      </section>
      <footer data-panel="status" style={{ gridArea: "status" }}>
        {status.value}
        <span role="alert">{problem.value}</span>
      </footer>
    </div>
  );
}
