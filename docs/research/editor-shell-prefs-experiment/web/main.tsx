// Experiment: a dockview-core 8.9.1 popout group holding Solid 2 components, in Electron 45.
import "virtual:dockview.css";
import "./vite-css.css";
import { createDockview, type DockviewApi } from "dockview-core";
import { insert, Portal, registerDelegatedRoot, render } from "@solidjs/web";
import { createRoot, createSignal, getOwner, onCleanup, type Owner, runWithOwner, Show } from "solid-js";

const log: string[] = [];
const counters: Record<string, number> = {};
const bump = (k: string) => {
  counters[k] = (counters[k] ?? 0) + 1;
};
const [tick, setTick] = createSignal(0);
const [theme, setTheme] = createSignal<"dark" | "light">("dark");
const [showPortal, setShowPortal] = createSignal(false);
const realm: Record<string, unknown> = {};

const themeCss = () =>
  theme() === "dark"
    ? ":root{--text: rgb(230, 230, 230); --bg: rgb(28, 28, 28);} .probe{color:var(--text);background:var(--bg)}"
    : ":root{--text: rgb(20, 20, 20); --bg: rgb(250, 250, 250);} .probe{color:var(--text);background:var(--bg)}";

function Probe(props: { id: string }) {
  const [count, setCount] = createSignal(0);
  const [typed, setTyped] = createSignal("");
  onCleanup(() => log.push(`cleanup ${props.id}`));
  let native!: HTMLButtonElement;
  return (
    <div class="probe" style={{ height: "100%" }}>
      <button
        id={`btn-${props.id}`}
        ref={(el) => {
          native = el;
          el.addEventListener("click", () => bump(`native-click-${props.id}`));
        }}
        onClick={(e) => {
          setCount((c) => c + 1);
          bump(`solid-click-${props.id}`);
          realm.clickEventIsMainMouseEvent = e instanceof MouseEvent;
          realm.clickTargetIsMainHTMLElement = e.target instanceof HTMLElement;
        }}
        style={{ width: "120px", height: "40px" }}
      >
        clicks {count()}
      </button>
      <input
        id={`in-${props.id}`}
        onInput={(e) => {
          setTyped(e.currentTarget.value);
          bump(`solid-input-${props.id}`);
        }}
        onKeyDown={(e) => {
          bump(`solid-keydown-${props.id}`);
          realm.keyEventIsMainKeyboardEvent = e instanceof KeyboardEvent;
        }}
        style={{ width: "120px", height: "30px" }}
      />
      <span class="typed">{typed()}</span>
      <span class="tick">tick {tick()}</span>
      <span class="vite-styled">vite</span>
      <button
        id={`portal-${props.id}`}
        onClick={() => setShowPortal((v) => !v)}
        style={{ width: "120px", height: "40px" }}
      >
        portal
      </button>
      <Show when={showPortal()}>
        <Portal>
          <div class="portal-probe">portal content</div>
        </Portal>
      </Show>
      {props.id === "canvas" ? <CanvasProbe /> : null}
      <span class="native-ref" data-n={native ? 1 : 0} />
    </div>
  );
}

function CanvasProbe() {
  return (<>
    <canvas id="plain" width="100" height="100" style={{ width: "100px", height: "100px", display: "block" }}
      ref={(c) => { const g = c.getContext("2d") as CanvasRenderingContext2D; g.fillStyle = "rgb(255, 0, 0)"; g.fillRect(0, 0, 100, 100); }} />
    <canvas
      id="offscreen"
      width="100"
      height="100"
      style={{ width: "100px", height: "100px", display: "block" }}
      ref={(c) => {
        const off = c.transferControlToOffscreen();
        const w = new Worker(new URL("./worker.js", import.meta.url));
        w.onmessage = (e) => {
          realm.workerFrames = e.data;
        };
        w.postMessage({ canvas: off }, [off]);
      }}
    />
  </>);
}

let owner!: Owner;
function App() {
  owner = getOwner() as Owner;
  return (
    <>
      <style>{themeCss()}</style>
      <div id="dock" style={{ position: "absolute", inset: "0" }} />
    </>
  );
}
const root = document.getElementById("root") as HTMLElement;
render(() => <App />, root);

// The keymap's listener on the main document, as attachKeymap does.
document.addEventListener("keydown", () => bump("main-doc-keydown"));

const mount = (el: HTMLElement, view: () => unknown) =>
  runWithOwner(owner, () =>
    createRoot((d) => {
      insert(el, view as never);
      return d;
    }),
  );

const dockEl = document.getElementById("dock") as HTMLElement;
const api: DockviewApi = createDockview(dockEl, {
  theme: { name: "x", className: "dockview-theme-x", colorScheme: "dark" },
  popoutUrl: "/popout.html",
  createComponent({ id }) {
    const content = document.createElement("div");
    content.dataset.panel = id;
    content.style.height = "100%";
    let dispose: (() => void) | undefined;
    return {
      element: content,
      init: () => {
        dispose = mount(content, () => <Probe id={id} />);
      },
      dispose: () => dispose?.(),
    };
  },
});
api.layout(1000, 700);
api.addPanel({ id: "a", component: "a", title: "A" });
api.addPanel({ id: "b", component: "b", title: "B", position: { direction: "right" } });
api.addPanel({ id: "canvas", component: "canvas", title: "Canvas", position: { direction: "below" } });

const failures: unknown[] = [];
api.onDidOpenPopoutWindowFail((f) => failures.push({ reason: f.reason, error: f.error?.message }));
const popoutEvents: string[] = [];
api.onDidAddPopoutGroup((p) => popoutEvents.push(`add ${p.id}`));
api.onDidRemovePopoutGroup((p) => popoutEvents.push(`remove ${p.id}`));
api.onWillClosePopoutWindow((p) => popoutEvents.push(`willClose ${p.id}`));

/** Per-popout fixes: Solid delegation on the popout body, the keymap on its document. */
const fixes = new Map<Window, () => void>();
let mainRealmRO = 0;
let popoutRealmRO = 0;

const popoutWindow = (id: string) => api.getPanel(id)?.group.api.location;

Object.assign(window, {
  exp: {
    ready: true,
    api,
    log,
    counters,
    realm,
    failures,
    popoutEvents,
    tick: () => setTick((t) => t + 1),
    setTheme,
    async popout(id: string) {
      const panel = api.getPanel(id);
      if (!panel) throw new Error(id);
      return api.addPopoutGroup(panel);
    },
    popouts: () => api.getPopouts().map((p) => p.id),
    location: (id: string) => popoutWindow(id)?.type,
    contentDoc: (id: string) => {
      const el = document.querySelector(`[data-panel="${id}"]`) ?? findInPopouts(`[data-panel="${id}"]`);
      return el ? (el.ownerDocument === document ? "main" : "popout") : "none";
    },
    win(id: string): Window | undefined {
      const loc = popoutWindow(id);
      return loc?.type === "popout" ? loc.getWindow() : undefined;
    },
    fix(id: string) {
      const w = (window as any).exp.win(id) as Window;
      const body = w.document.body;
      registerDelegatedRoot(body);
      const onKey = () => bump("popout-doc-keydown");
      w.document.addEventListener("keydown", onKey);
      fixes.set(w, () => w.document.removeEventListener("keydown", onKey));
    },
    observe(id: string) {
      const w = (window as any).exp.win(id) as Window & typeof globalThis;
      const el = w.document.querySelector(`[data-panel="${id}"]`) as Element;
      new ResizeObserver(() => mainRealmRO++).observe(el);
      new w.ResizeObserver(() => popoutRealmRO++).observe(el);
    },
    ro: () => ({ mainRealmRO, popoutRealmRO }),
    snapshot: (id: string) => {
      const w = (window as any).exp.win(id) as Window | undefined;
      const doc = w?.document ?? document;
      const probe = doc.querySelector(`[data-panel="${id}"] .probe`) as HTMLElement | null;
      const view = doc.defaultView as Window;
      const vite = doc.querySelector(`[data-panel="${id}"] .vite-styled`);
      const tabs = doc.querySelector(".dv-tabs-and-actions-container");
      return {
        where: w ? "popout" : "main",
        popoutStyleElements: w ? w.document.head.querySelectorAll("style").length : undefined,
        popoutLinkElements: w ? w.document.head.querySelectorAll("link").length : undefined,
        probeText: probe?.querySelector("button")?.textContent,
        typed: probe?.querySelector(".typed")?.textContent,
        inputValue: (probe?.querySelector("input") as HTMLInputElement | null)?.value,
        tick: probe?.querySelector(".tick")?.textContent,
        color: probe ? view.getComputedStyle(probe).color : undefined,
        background: probe ? view.getComputedStyle(probe).backgroundColor : undefined,
        mainColor: (() => {
          const p = document.querySelector(".probe");
          return p ? getComputedStyle(p).color : undefined;
        })(),
        viteCss: vite ? view.getComputedStyle(vite).borderLeftColor : undefined,
        dockviewCssTabHeight: tabs ? view.getComputedStyle(tabs).height : undefined,
        dockviewThemeClassOnPopout: w ? !!w.document.querySelector(".dockview-theme-x") : undefined,
        activeElement: doc.activeElement?.id || doc.activeElement?.tagName,
        popoutHasFocus: w?.document.hasFocus(),
        mainHasFocus: document.hasFocus(),
        portalInMain: !!document.querySelector(".portal-probe"),
        portalInPopout: w ? !!w.document.querySelector(".portal-probe") : undefined,
        preloadInPopout: w ? "icicleShell" in w : undefined,
        preloadInMain: "icicleShell" in window,
        workerFrames: realm.workerFrames,
      };
    },
    rect(id: string, sel: string) {
      const w = (window as any).exp.win(id) as Window | undefined;
      const doc = w?.document ?? document;
      const r = doc.querySelector(`[data-panel="${id}"] ${sel}`)?.getBoundingClientRect();
      return r && { x: Math.round(r.x + r.width / 2), y: Math.round(r.y + r.height / 2) };
    },
    toJSON: () => api.toJSON(),
    async restore(json: never) {
      api.fromJSON(json);
      await api.popoutRestorationPromise;
      return api.getPopouts().map((p) => p.id);
    },
  },
});

function findInPopouts(sel: string): Element | null {
  for (const p of api.getPopouts()) {
    const el = p.window.document.querySelector(sel);
    if (el) return el;
  }
  return null;
}
