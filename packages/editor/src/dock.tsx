/**
 * The Dock: the Editor's panels in tab groups that the user splits, floats, maximizes and closes,
 * on dockview-core. Each panel's view is a Solid root under the Editor's owner, made when the panel
 * opens and disposed when it closes; moving the panel moves its element and leaves the root alone.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import "./dock.css";
import { insert, type JSX, registerDelegatedRoot, unregisterDelegatedRoot } from "@solidjs/web";
import {
  createDockview,
  type DockviewApi,
  type DockviewGroupPanel,
  type IDockviewPanel,
  type Position,
} from "dockview-core";
import {
  type Accessor,
  type Context,
  createContext,
  createEffect,
  createRoot,
  createSignal,
  type Owner,
  onCleanup,
  runWithOwner,
  Show,
} from "solid-js";
import type { ConsolePrefs } from "./console-log.ts";
import type { DockControl } from "./editor-commands.ts";
import type { GameSettings } from "./game-view.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import {
  type LayoutFile,
  type LayoutPreset,
  type LayoutStore,
  layoutPresets,
  type PanelDef,
  type PanelId,
  parseLayout,
  serializeLayout,
  type ViewportLayout,
} from "./layout.ts";
import { type State, state } from "./state.ts";
import { Maximize2, Minimize2, X } from "./theme/icons.ts";
import { IconButton } from "./ui/button.tsx";

export interface DockOptions {
  /** In the order the default Layout adds them; the first is the viewport, always open. */
  readonly panels: readonly PanelDef[];
  readonly store: LayoutStore;
  /** Kept in the Layout file with the Dock's own layout: set from it on load, saved with it. */
  readonly viewport: State<ViewportLayout>;
  /** Kept like `viewport`. */
  readonly console: State<ConsolePrefs>;
  /** Kept like `viewport`. */
  readonly game: State<GameSettings>;
  readonly report: (error: Error) => void;
  /** Where a popped-out group's window opens: an empty page of the Editor page's origin. */
  readonly popoutUrl?: Optional<string>;
  /**
   * Readies the document of a popout window as it opens, for what the Dock does not do itself;
   * the result undoes it as the window closes.
   */
  readonly popout?: Optional<(doc: Document) => () => void>;
}

/** The window a panel's view is in, which changes as its group pops out or returns. */
export const PanelWindow: Context<Accessor<Window & typeof globalThis>> = createContext<
  Accessor<Window & typeof globalThis>
>(() => globalThis.window);

/** The root's attributes a popout window's root copies, as they change: language and theme. */
const mirrored = ["lang", "dir", "data-theme"];

/** What the commands work: applying a preset saves the Layout at once. */
export interface Dock extends DockControl {
  readonly api: DockviewApi;
  layout(): string;
  /** Reactive; whether the panel is open, its group's active tab, and no other group is maximized. */
  shown(id: PanelId): boolean;
  dispose(): void;
}

/** How long the Layout must stay put before it is saved. */
const SAVE_DELAY_MS = 500;

/** Renders `view` into `element` as a root of its own under `owner`; the result disposes it once. */
function mount(owner: Owner, element: HTMLElement, view: () => JSX.Element): () => void {
  let dispose: Optional<() => void> = runWithOwner(owner, () =>
    createRoot((d) => {
      insert(element, view);
      return d;
    }),
  );
  return () => {
    dispose?.();
    dispose = undefined;
  };
}

const sides = {
  within: "center",
  above: "top",
  below: "bottom",
  left: "left",
  right: "right",
} as const satisfies Record<PanelDef["home"]["direction"], Position>;

/**
 * Where `panel` goes beside `reference`: among the viewport's tabs only for a panel whose `near`
 * names the viewport, below it instead for one that falls back to it.
 */
const homeSide = (panel: PanelDef, reference: Optional<string>) =>
  reference === "viewport" &&
  panel.home.direction === "within" &&
  !panel.home.near.includes("viewport")
    ? "below"
    : panel.home.direction;

const positions: Readonly<Record<Position, (msg: Messages) => string>> = {
  top: (msg) => msg.dock.a11yTop,
  bottom: (msg) => msg.dock.a11yBottom,
  left: (msg) => msg.dock.a11yLeft,
  right: (msg) => msg.dock.a11yRight,
  center: (msg) => msg.dock.a11yCenter,
};

/**
 * The Dock in `element`, which must have its size: the Layout the store holds, or the default one
 * where it holds none or one that cannot be restored.
 */
export async function createDock(
  element: HTMLElement,
  owner: Owner,
  { panels, store, viewport, console, game, report, popoutUrl, popout }: DockOptions,
): Promise<Dock> {
  const byId = new Map(panels.map((def) => [def.id, def]));
  const def = (id: string) => byId.get(id as PanelId) as PanelDef;
  const maximized = state(false);
  const hasActiveGroup = state(false);

  const inGrid = (group: DockviewGroupPanel) => group.api.location.type === "grid";
  const toggleMaximize = (group: Optional<DockviewGroupPanel>) => {
    if (!group || !inGrid(group)) return;
    if (group.api.isMaximized()) group.api.exitMaximized();
    else group.api.maximize();
  };
  /** Back into the grid from floating, where the panel goes by default. */
  const dockBack = (panel: IDockviewPanel) => {
    const home = def(panel.id);
    const reference = [...home.home.near, "viewport"]
      .map((id) => api.getPanel(id))
      .find((p) => p && p !== panel && inGrid(p.group));
    const group = reference?.group ?? api.groups.find(inGrid);
    if (!group) return;
    panel.api.moveTo({ group, position: sides[homeSide(home, reference?.id)] });
  };

  const api = createDockview(element, {
    theme: { name: "icicle", className: "dockview-theme-icicle" },
    singleTabMode: "default",
    floatingGroupBounds: "boundedWithinViewport",
    defaultTabComponent: "tab",
    ...(popoutUrl !== undefined && { popoutUrl }),
    // Read when spoken, so they follow the locale.
    messages: {
      panelOpened: (title) => m().dock.a11yPanelOpened({ title }),
      panelClosed: (title) => m().dock.a11yPanelClosed({ title }),
      groupMaximized: (title) => m().dock.a11yGroupMaximized({ title }),
      groupRestored: (title) => m().dock.a11yGroupRestored({ title }),
      groupFloated: (title) => m().dock.a11yGroupFloated({ title }),
      groupDocked: (title) => m().dock.a11yGroupDocked({ title }),
      groupPoppedOut: (title) => m().dock.a11yGroupPoppedOut({ title }),
      closeTab: (title) => m().dock.closePanel({ title }),
      closeTabPlain: () => m().dock.close,
      movePickTarget: (source, target, current, total) =>
        m().dock.a11yMovePickTarget({ source, target, current, total }),
      movePickEdge: (position, target) =>
        m().dock.a11yMovePickEdge({ position: positions[position](m()), target }),
      moveCommitted: (source, target, position) =>
        m().dock.a11yMoveCommitted({ source, target, position: positions[position](m()) }),
      moveCancelled: () => m().dock.a11yMoveCancelled,
      moveNotAllowed: () => m().dock.a11yMoveNotAllowed,
      moveFloated: (source) => m().dock.a11yMoveFloated({ source }),
    },
    createComponent({ id }) {
      const panel = def(id);
      const content = element.ownerDocument.createElement("div");
      content.className = "icicle-panel";
      content.dataset.panel = id;
      content.tabIndex = -1;
      let unmount: Optional<() => void>;
      const win = () => content.ownerDocument.defaultView as Window & typeof globalThis;
      const [where, setWhere] = createSignal(win());
      return {
        element: content,
        init: (params) => {
          // As the group pops out or returns, its content moves into the other window's document:
          // read once dockview has moved it.
          params.api.onDidLocationChange(() => queueMicrotask(() => setWhere(() => win())));
          unmount = mount(owner, content, () => (
            <PanelWindow value={where}>{panel.view()}</PanelWindow>
          ));
        },
        dispose: () => unmount?.(),
      };
    },
    createTabComponent({ id }) {
      const panel = def(id);
      const tab = element.ownerDocument.createElement("div");
      tab.className = "icicle-tab";
      tab.dataset.tab = id;
      let unmount: Optional<() => void>;
      return {
        element: tab,
        init(params) {
          tab.addEventListener("dblclick", () => toggleMaximize(params.api.group));
          tab.addEventListener("auxclick", (e) => {
            if (e.button === 1 && panel.closable) params.api.close();
          });
          unmount = mount(owner, tab, () => (
            <>
              <span class="icicle-tab-title">{panel.title(m())}</span>
              <Show when={panel.closable}>
                {/* A press on it must not start dragging the tab. */}
                <span onPointerDown={(e) => e.stopPropagation()}>
                  <IconButton
                    label={m().dock.closePanel({ title: panel.title(m()) })}
                    onClick={() => params.api.close()}
                  >
                    <X />
                  </IconButton>
                </span>
              </Show>
            </>
          ));
        },
        dispose: () => unmount?.(),
      };
    },
    createRightHeaderActionComponent(group) {
      const actions = element.ownerDocument.createElement("div");
      actions.className = "icicle-group-actions";
      let unmount: Optional<() => void>;
      return {
        element: actions,
        init(params) {
          unmount = mount(owner, actions, () => {
            const [isMaximized, setMaximized] = createSignal(group.api.isMaximized());
            const [docked, setDocked] = createSignal(inGrid(group));
            const [active, setActive] = createSignal(group.activePanel?.id);
            const subscriptions = [
              group.api.onDidActivePanelChange((e) => setActive(e.panel?.id)),
              params.containerApi.onDidMaximizedGroupChange(() =>
                setMaximized(group.api.isMaximized()),
              ),
              group.api.onDidLocationChange((e) => setDocked(e.location.type === "grid")),
            ];
            onCleanup(() => {
              for (const s of subscriptions) s.dispose();
            });
            const actions = () => byId.get(active() as PanelId)?.actions;
            return (
              <>
                <Show when={actions()} keyed>
                  {(view) => view()}
                </Show>
                <Show when={docked()}>
                  <IconButton
                    label={isMaximized() ? m().dock.restore : m().dock.maximize}
                    pressed={isMaximized()}
                    onClick={() => toggleMaximize(group)}
                  >
                    {isMaximized() ? <Minimize2 /> : <Maximize2 />}
                  </IconButton>
                </Show>
              </>
            );
          });
        },
        dispose: () => unmount?.(),
      };
    },
    createGroupDragGhostComponent(group) {
      const ghost = element.ownerDocument.createElement("div");
      ghost.className = "icicle-drag-ghost";
      return {
        element: ghost,
        init: () => {
          ghost.textContent = m().dock.multiplePanels({ count: group.size });
        },
      };
    },
    // Only items of ours: dockview's own are in English alone.
    getTabContextMenuItems({ panel, group }) {
      const where = group.api.location.type;
      return [
        ...(def(panel.id).closable
          ? [{ label: m().dock.close, action: () => panel.api.close() }]
          : []),
        {
          label: group.api.isMaximized() ? m().dock.restore : m().dock.maximize,
          disabled: where !== "grid",
          action: () => toggleMaximize(group),
        },
        ...(where === "floating"
          ? [{ label: m().dock.dockGroup, action: () => dockBack(panel) }]
          : where === "grid"
            ? [
                {
                  label: m().dock.float,
                  // At its size: dockview's default is narrower than the viewport's header.
                  action: () =>
                    api.addFloatingGroup(panel, { width: group.width, height: group.height }),
                },
              ]
            : []),
        ...(holdsCanvas(group)
          ? []
          : [
              where === "popout"
                ? { label: m().dock.returnToMain, action: () => togglePopout(group) }
                : { label: m().dock.popOut, action: () => togglePopout(group) },
            ]),
      ];
    },
  });

  /** Whether one of the panels holds an App's canvas, which stays in the main window. */
  const canvasIn = (ids: readonly string[]) => ids.some((id) => def(id).renderer === "always");
  const holdsCanvas = (group: DockviewGroupPanel) => canvasIn(group.panels.map((p) => p.id));
  /** Pops the group out into a window of its own, or closes its window to return it where it was. */
  const togglePopout = (group: Optional<DockviewGroupPanel>) => {
    if (!group) return;
    if (group.api.location.type === "popout") group.api.getWindow().close();
    else if (!holdsCanvas(group)) void api.addPopoutGroup(group);
  };
  const popped = state(false);
  const canPopOut = state(false);
  const activeGroupChanged = () => {
    const group = api.activeGroup;
    hasActiveGroup.set(group !== undefined);
    popped.set(group?.api.location.type === "popout");
    canPopOut.set(group !== undefined && !holdsCanvas(group));
  };
  /** Each open popout window's undoing of what readied it. */
  const popouts = new Map<Window, () => void>();

  /** Opens the panel where it goes by default; `inactive` leaves its group's active tab as it is. */
  const add = (panel: PanelDef, inactive = false) => {
    const { near, size } = panel.home;
    const reference =
      near.find((id) => api.getPanel(id)) ?? (near.length > 0 ? "viewport" : undefined);
    const direction = homeSide(panel, reference);
    const across = direction === "left" || direction === "right" ? "initialWidth" : "initialHeight";
    api.addPanel({
      id: panel.id,
      component: panel.id,
      title: panel.title(m()),
      renderer: panel.renderer ?? "onlyWhenVisible",
      minimumWidth: panel.minWidth,
      minimumHeight: panel.minHeight,
      position:
        reference === undefined
          ? { direction: direction === "within" ? "right" : direction }
          : { referencePanel: reference, direction },
      ...(size === undefined ? {} : { [across]: size }),
      inactive,
    });
  };

  /** The preset's Layout, sized from the Dock's edge inwards: a split sizes in proportion before. */
  const applyPreset = (preset: LayoutPreset = layoutPresets[0] as LayoutPreset) => {
    api.clear();
    for (const panel of panels) if (preset.open(panel)) add(panel);
    if (element.clientWidth > 0) api.layout(element.clientWidth, element.clientHeight);
    for (const panel of [...panels].reverse()) {
      const { direction, size } = panel.home;
      const group = api.getPanel(panel.id)?.group;
      if (size === undefined || !group) continue;
      if (direction === "left" || direction === "right") group.api.setSize({ width: size });
      // A short Dock keeps most of its height for the viewport.
      else
        group.api.setSize({ height: Math.min(size, Math.max(160, Math.round(api.height * 0.28))) });
    }
    // Each group shows the panel added first to it; the viewport's group is the active one.
    const shown = [...panels].reverse().map((p) => p.id);
    if (preset.show) shown.splice(-1, 0, preset.show);
    for (const id of shown) api.getPanel(id)?.api.setActive();
  };

  // Before loading, which reopens the popout windows the Layout has.
  let restoring = true;
  let blockedOnRestore = false;
  const popoutSubscriptions = [
    // A group holding a canvas does not go into a popout window, nor does a panel holding one.
    api.onWillShowOverlay((e) => {
      if (e.group?.api.location.type !== "popout") return;
      const data = e.getData();
      const dragged = data?.panelId
        ? [data.panelId]
        : (api.getGroup(data?.groupId ?? "")?.panels.map((p) => p.id) ?? []);
      if (canvasIn(dragged)) e.preventDefault();
    }),
    api.onDidAddPopoutGroup(({ window }) => {
      const doc = window.document;
      const root = element.ownerDocument.documentElement;
      // Solid listens for the events it delegates on each document's root of its own.
      registerDelegatedRoot(doc.body);
      const mirror = () => {
        for (const name of mirrored) {
          const value = root.getAttribute(name);
          if (value === null) doc.documentElement.removeAttribute(name);
          else doc.documentElement.setAttribute(name, value);
        }
      };
      mirror();
      const watch = new MutationObserver(mirror);
      watch.observe(root, { attributeFilter: mirrored });
      const undo = popout?.(doc);
      popouts.set(window, () => {
        undo?.();
        watch.disconnect();
        unregisterDelegatedRoot(doc.body);
      });
      activeGroupChanged();
    }),
    api.onWillClosePopoutWindow(({ window }) => {
      popouts.get(window)?.();
      popouts.delete(window);
    }),
    api.onDidRemovePopoutGroup(activeGroupChanged),
    api.onDidOpenPopoutWindowFail(({ reason }) => {
      if (reason !== "blocked") return;
      // A browser blocks every window a Layout reopens: said once for all of them.
      if (restoring) blockedOnRestore = true;
      else report(new Error(m().dock.popoutBlocked));
    }),
  ];

  // Unloading, dockview closes the popout windows, a change not to save: this runs before its own
  // listener, added as each window opens.
  let closing = false;
  let saving: Optional<ReturnType<typeof setTimeout>>;
  const unloading = () => {
    closing = true;
    clearTimeout(saving);
  };
  const win = element.ownerDocument.defaultView as Window;
  win.addEventListener("beforeunload", unloading);

  const text = await store.load().catch((e: Error) => {
    report(e);
    return undefined;
  });
  let file = text === undefined ? undefined : parseLayout(text, [...byId.keys()]);
  if (file) {
    try {
      api.fromJSON(file.dock);
    } catch {
      file = undefined;
    }
  }
  // A window that does not open returns its group to the grid.
  await api.popoutRestorationPromise;
  restoring = false;
  if (blockedOnRestore) report(new Error(m().dock.popoutBlocked));
  /** What the Layout file has besides dockview's own, once dockview has restored that. */
  const settle = (file: LayoutFile) => {
    viewport.set(file.viewport);
    console.set(file.console);
    game.set(file.game);
    // Maximizing is for the moment, not kept.
    api.exitMaximizedGroup();
    for (const panel of panels) {
      if (panel.defaultOpen && !file.panels.includes(panel.id)) add(panel, true);
    }
  };
  if (file) settle(file);
  else {
    applyPreset();
    if (text !== undefined) report(new Error(m().dock.layoutReset));
  }

  let failed = false;
  const layout = () =>
    serializeLayout([...byId.keys()], api.toJSON(), viewport.get(), console.get(), game.get());
  const save = () => {
    if (closing) return;
    store.save(layout()).then(
      () => {
        failed = false;
      },
      (e: Error) => {
        // Once, not on every change after.
        if (!failed) report(new Error(m().dock.layoutSaveError({ error: e.message })));
        failed = true;
      },
    );
  };
  const changed = () => {
    if (closing) return;
    clearTimeout(saving);
    saving = setTimeout(save, SAVE_DELAY_MS);
  };
  // The tabs show the title in the locale; dockview names tabs and groups for assistive technology
  // by the panel's title.
  const disposeEffects = runWithOwner(owner, () =>
    createRoot((dispose) => {
      createEffect(
        () => panels.map((panel) => panel.title(m())),
        (titles) => {
          panels.forEach((panel, i) => {
            api.getPanel(panel.id)?.api.setTitle(titles[i] as string);
          });
        },
      );
      // Compared as text, as loaded first: the Console's settings are made anew on each read and
      // change with what is not kept.
      let kept: Optional<string>;
      createEffect(
        () => JSON.stringify([viewport.get(), console.get(), game.get()]),
        (text) => {
          if (kept !== undefined && text !== kept) changed();
          kept = text;
        },
      );
      return dispose;
    }),
  );

  const shown = state<ReadonlySet<string>>(new Set());
  // A panel's own visibility misses another group being maximized; its group's has it.
  const showPanels = () => {
    const now = new Set(
      api.panels.filter((p) => p.group.activePanel === p && p.group.api.isVisible).map((p) => p.id),
    );
    const before = shown.get();
    if (now.size !== before.size || [...now].some((id) => !before.has(id))) shown.set(now);
  };
  showPanels();
  const subscriptions = [
    api.onDidLayoutChange(() => {
      changed();
      showPanels();
    }),
    api.onDidActivePanelChange(showPanels),
    api.onDidMaximizedGroupChange(showPanels),
    api.onDidMaximizedGroupChange(() => maximized.set(api.hasMaximizedGroup())),
    api.onDidActiveGroupChange(activeGroupChanged),
    api.onDidLayoutChange(activeGroupChanged),
  ];
  activeGroupChanged();

  return {
    api,
    showPanel(id) {
      const known = byId.get(id);
      if (!known) return;
      if (!api.getPanel(id)) add(known);
      const panel = api.getPanel(id);
      panel?.api.setActive();
      (panel?.view.content.element as Optional<HTMLElement>)?.focus();
    },
    applyPreset(preset) {
      applyPreset(preset);
      clearTimeout(saving);
      save();
    },
    layout,
    restore(text) {
      const file = parseLayout(text, [...byId.keys()]);
      if (!file) return false;
      const before = api.toJSON();
      try {
        api.fromJSON(file.dock);
      } catch {
        // dockview has cleared the Dock by then.
        api.fromJSON(before);
        return false;
      }
      settle(file);
      return true;
    },
    toggleMaximize: () => toggleMaximize(api.activeGroup),
    maximized: maximized.get,
    hasActiveGroup: hasActiveGroup.get,
    togglePopout: () => togglePopout(api.activeGroup),
    popped: popped.get,
    canPopOut: canPopOut.get,
    shown: (id) => shown.get().has(id),
    dispose() {
      clearTimeout(saving);
      win.removeEventListener("beforeunload", unloading);
      for (const s of [...subscriptions, ...popoutSubscriptions]) s.dispose();
      for (const undo of popouts.values()) undo();
      disposeEffects();
      api.dispose();
    },
  };
}
