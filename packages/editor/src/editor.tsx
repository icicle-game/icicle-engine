/** The Editor: a client of the Inspection Protocol like any agent, with a window onto the Project. */

import { createInspectionClient, type Send } from "@icicle-engine/core/protocol-client";
import { type Signal, signal } from "@preact/signals";
import { render } from "preact";
import { useLayoutEffect, useRef } from "preact/hooks";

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
`;

/** Opens the Project's start Scene in an Edit App and shows the Editor in `root`. */
export function startEditor(root: HTMLElement, { connect, viewport }: EditorOptions): void {
  const status = signal("opening…");
  render(<Editor viewport={viewport} status={status} />, root);
  open().catch((e: Error) => {
    status.value = `Opening the Project failed: ${e.message}`;
  });

  async function open(): Promise<void> {
    const host = createInspectionClient(connect());
    const { startScene } = await host.call("host.project");
    await host.call("host.create_app", { appId: "edit", mode: "edit", scene: startScene });
    // Every change to the Apps, a pause or a rebuild among them, may change what app.info says.
    const edit = createInspectionClient(connect("edit", { notify: () => void refresh() }));
    const refresh = async () => {
      const { mode, paused } = await edit.call("app.info");
      status.value = `${mode} · ${paused ? "paused" : "running"}`;
    };
    await refresh();
  }
}

function Editor({ viewport, status }: { viewport: HTMLCanvasElement; status: Signal<string> }) {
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
      <div data-panel="toolbar" style={{ gridArea: "toolbar" }} />
      <section data-panel="tree" style={{ gridArea: "tree" }}>
        <h2>Entities</h2>
      </section>
      <div data-panel="viewport" style={{ gridArea: "viewport" }} ref={slot} />
      <section data-panel="inspector" style={{ gridArea: "inspector" }}>
        <h2>Inspector</h2>
      </section>
      <section data-panel="assets" style={{ gridArea: "assets" }}>
        <h2>Assets</h2>
      </section>
      <footer data-panel="status" style={{ gridArea: "status" }}>
        {status.value}
      </footer>
    </div>
  );
}
