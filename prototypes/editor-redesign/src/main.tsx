// PROTOTYPE entry: one render() of the frame, then the Dock is built into it outside any owned scope.
import "@fontsource-variable/inter/wght.css";
import "@fontsource-variable/jetbrains-mono/wght.css";
import "virtual:dockview.css";
import "./styles.css";
import { render } from "@solidjs/web";
import { createEffect, createSignal, flush, getOwner, Show } from "solid-js";
import { createDock, type Dock, type PanelDef, stats } from "./dock.tsx";
import { AssetsActions, AssetsPanel } from "./panels/assets.tsx";
import { ConsoleActions, ConsolePanel } from "./panels/console.tsx";
import { InspectorPanel } from "./panels/inspector.tsx";
import { TreeActions, TreePanel } from "./panels/tree.tsx";
import { ViewportPanel } from "./panels/viewport.tsx";
import { Prompts, StatusBar, Toolbar } from "./shell.tsx";
import { mode, paused, selection } from "./state.ts";
import { themeCss } from "./tokens.ts";
import { createViewportCanvas } from "./viewport-canvas.ts";

const style = document.createElement("style");
style.textContent = themeCss();
document.head.prepend(style);

const canvas = createViewportCanvas();

const panels: PanelDef[] = [
  {
    id: "viewport",
    title: (msg) => msg.viewport.title,
    view: () => <ViewportPanel canvas={canvas} />,
    closable: false,
    renderer: "always",
    minWidth: 320,
    minHeight: 200,
    home: { near: [], direction: "right" },
  },
  {
    id: "assets",
    title: (msg) => msg.assets.title,
    view: () => <AssetsPanel />,
    actions: () => <AssetsActions />,
    closable: true,
    minWidth: 160,
    minHeight: 120,
    home: { near: ["viewport"], direction: "below", size: 232 },
  },
  {
    id: "console",
    title: (msg) => msg.console.title,
    view: () => <ConsolePanel />,
    actions: () => <ConsoleActions />,
    closable: true,
    minWidth: 160,
    minHeight: 120,
    home: { near: ["assets", "viewport"], direction: "within" },
  },
  {
    id: "tree",
    title: (msg) => msg.tree.title,
    view: () => <TreePanel />,
    actions: () => <TreeActions />,
    closable: true,
    minWidth: 160,
    minHeight: 96,
    home: { near: ["viewport"], direction: "left", size: 240 },
  },
  {
    id: "inspector",
    title: (msg) => msg.inspector.title,
    view: () => <InspectorPanel />,
    closable: true,
    minWidth: 260,
    minHeight: 96,
    home: { near: [], direction: "right", size: 320 },
  },
];

let owner: ReturnType<typeof getOwner> = null;
let dockEl!: HTMLDivElement;
const [dock, setDock] = createSignal<Dock>();

function App() {
  owner = getOwner();
  createEffect(
    () => ({ playing: mode() === "play", paused: paused(), selected: selection() }),
    (s) => canvas.setState(s),
  );
  return (
    <div class="app" data-mode={mode()}>
      <Show when={dock()}>{(d) => <Toolbar dock={d()} />}</Show>
      <Prompts />
      <div class="dock" ref={dockEl} />
      <Show when={dock()}>{(d) => <StatusBar dock={d()} />}</Show>
    </div>
  );
}

render(() => <App />, document.getElementById("root")!);
// Solid 2 attaches the rendered tree on flush; the Dock must measure a laid-out element.
flush();
const d = createDock(dockEl, owner, panels);
setDock(d);
Object.assign(window, { __proto: { dock: d, stats, frames: () => canvas.frameCount() } });
