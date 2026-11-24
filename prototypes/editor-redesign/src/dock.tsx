// PROTOTYPE: dockview-core + a hand-written Solid 2 adapter (runWithOwner + createRoot + insert).
import { Maximize2, Minimize2, X } from "@lucide/solid";
import type { JSX } from "@solidjs/web";
import { insert } from "@solidjs/web";
import {
  createDockview,
  type DockviewApi,
  type DockviewGroupPanel,
  type DockviewTheme,
  type IContentRenderer,
  type IDockviewPanel,
  type ITabRenderer,
} from "dockview-core";
import { createEffect, createRoot, createSignal, onCleanup, runWithOwner, Show } from "solid-js";
import { type Messages, m } from "./i18n.ts";

export type PanelId = "viewport" | "tree" | "inspector" | "assets" | "console";

export interface PanelDef {
  readonly id: PanelId;
  readonly title: (msg: Messages) => string;
  readonly view: () => JSX.Element;
  readonly actions?: () => JSX.Element;
  readonly closable: boolean;
  readonly renderer?: "always";
  readonly minWidth: number;
  readonly minHeight: number;
  /** Where the Panel opens: next to the first open Panel in `near`, or on the root when `near` is empty. */
  readonly home: {
    readonly near: readonly PanelId[];
    readonly direction: "within" | "left" | "right" | "above" | "below";
    readonly size?: number;
  };
}

type Owner = ReturnType<typeof import("solid-js").getOwner>;

/** Counts kept so the prototype can show that moving a Panel never re-creates its Solid root. */
export const stats = { created: {} as Record<string, number>, disposed: {} as Record<string, number> };

function mount(owner: Owner, el: HTMLElement, view: () => JSX.Element): () => void {
  let dispose: (() => void) | undefined;
  runWithOwner(owner, () =>
    createRoot((d) => {
      dispose = d;
      insert(el, view);
    }),
  );
  return () => {
    dispose?.();
    dispose = undefined;
  };
}

const theme: DockviewTheme = { name: "icicle", className: "dockview-theme-icicle", colorScheme: "dark" };

export interface Dock {
  readonly api: DockviewApi;
  showPanel(id: PanelId): void;
  resetLayout(): void;
  toggleMaximize(): void;
  /** Open Panel ids, as a signal so menus can show check marks. */
  open(): ReadonlySet<string>;
  maximized(): boolean;
}

export function createDock(el: HTMLElement, owner: Owner, defs: readonly PanelDef[]): Dock {
  const byId = new Map(defs.map((d) => [d.id, d]));
  let api!: DockviewApi;

  const toggleMaximize = (group: DockviewGroupPanel | undefined) => {
    if (!group || group.api.location.type !== "grid") return;
    if (group.api.isMaximized()) group.api.exitMaximized();
    else group.api.maximize();
  };

  const dockBack = (panel: IDockviewPanel) => {
    const def = byId.get(panel.id as PanelId);
    const ref = def?.home.near.map((id) => api.getPanel(id)).find((p) => p && p.group.api.location.type === "grid");
    const target = ref?.group ?? api.groups.find((g) => g.api.location.type === "grid");
    if (!target) return;
    const dir = def?.home.direction ?? "within";
    panel.api.moveTo({ group: target, position: dir === "within" ? "center" : dir === "above" ? "top" : dir === "below" ? "bottom" : dir });
  };

  api = createDockview(el, {
    theme,
    singleTabMode: "default",
    floatingGroupBounds: "boundedWithinViewport",
    // Read m() at call time, so a locale switch needs no updateOptions.
    messages: {
      panelOpened: (title) => m().dock.opened({ title }),
      panelClosed: (title) => m().dock.closed({ title }),
      groupMaximized: (title) => m().dock.maximized({ title }),
      groupRestored: (title) => m().dock.restored({ title }),
      groupFloated: (title) => m().dock.floated({ title }),
      groupDocked: (title) => m().dock.docked({ title }),
      closeTab: (title) => m().dock.closePanel({ title }),
      closeTabPlain: () => m().dock.close,
    },
    dndStrategy: new URLSearchParams(location.search).get("dnd") === "pointer" ? "pointer" : "auto",
    createComponent({ id, name }): IContentRenderer {
      const def = byId.get(name as PanelId)!;
      const element = document.createElement("div");
      element.className = "panel-body";
      element.dataset.panel = id;
      let unmount: (() => void) | undefined;
      return {
        element,
        init() {
          stats.created[id] = (stats.created[id] ?? 0) + 1;
          unmount = mount(owner, element, def.view);
        },
        dispose() {
          if (!unmount) return;
          stats.disposed[id] = (stats.disposed[id] ?? 0) + 1;
          unmount();
          unmount = undefined;
        },
      };
    },
    createTabComponent({ name }): ITabRenderer {
      const def = byId.get(name as PanelId)!;
      const element = document.createElement("div");
      element.className = "tab";
      let unmount: (() => void) | undefined;
      return {
        element,
        init(params) {
          element.ondblclick = () => toggleMaximize(params.api.group);
          element.onauxclick = (e) => {
            if (e.button === 1 && def.closable) params.api.close();
          };
          unmount = mount(owner, element, () => (
            <>
              <span class="tab-title">{def.title(m())}</span>
              <Show when={def.closable} fallback={<span class="tab-close-space" />}>
                <button
                  type="button"
                  class="tab-close"
                  aria-label={m().dock.closePanel({ title: def.title(m()) })}
                  title={m().dock.closePanel({ title: def.title(m()) })}
                  onPointerDown={(e) => e.stopPropagation()}
                  onClick={(e) => {
                    e.stopPropagation();
                    params.api.close();
                  }}
                >
                  <X size={14} />
                </button>
              </Show>
            </>
          ));
        },
        dispose: () => unmount?.(),
      };
    },
    createRightHeaderActionComponent(group) {
      const element = document.createElement("div");
      element.className = "group-actions";
      let unmount: (() => void) | undefined;
      return {
        element,
        init(props) {
          unmount = mount(owner, element, () => {
            const [active, setActive] = createSignal(group.activePanel?.id);
            const [maxed, setMaxed] = createSignal(group.api.isMaximized());
            const [floating, setFloating] = createSignal(group.api.location.type === "floating");
            const subs = [
              group.api.onDidActivePanelChange((e) => setActive(e.panel?.id)),
              props.containerApi.onDidMaximizedGroupChange(() => setMaxed(group.api.isMaximized())),
              group.api.onDidLocationChange((e) => setFloating(e.location.type === "floating")),
            ];
            onCleanup(() => {
              for (const s of subs) s.dispose();
            });
            return (
              <>
                {(() => {
                  const id = active();
                  return id ? byId.get(id as PanelId)?.actions?.() : undefined;
                })()}
                <Show when={!floating()}>
                  <button
                    type="button"
                    class="icon-btn"
                    aria-label={maxed() ? m().dock.restore : m().dock.maximize}
                    title={maxed() ? m().dock.restore : m().dock.maximize}
                    onClick={() => toggleMaximize(group)}
                  >
                    {maxed() ? <Minimize2 size={14} /> : <Maximize2 size={14} />}
                  </button>
                </Show>
              </>
            );
          });
        },
        dispose: () => unmount?.(),
      };
    },
    getTabContextMenuItems({ panel, group }) {
      const def = byId.get(panel.id as PanelId);
      const floating = group.api.location.type === "floating";
      return [
        ...(def?.closable ? [{ label: m().dock.close, action: () => panel.api.close() }] : []),
        {
          label: group.api.isMaximized() ? m().dock.restore : m().dock.maximize,
          disabled: floating,
          action: () => toggleMaximize(group),
        },
        floating
          ? { label: m().dock.dock, action: () => dockBack(panel) }
          : { label: m().dock.float, action: () => api.addFloatingGroup(panel, { width: 360, height: 300 }) },
      ];
    },
  });

  const add = (def: PanelDef) => {
    const ref = def.home.near.find((id) => api.getPanel(id));
    const position = ref
      ? { referencePanel: ref, direction: def.home.direction }
      : def.home.near.length === 0
        ? { direction: def.home.direction === "within" ? "right" : def.home.direction }
        : { referencePanel: "viewport", direction: "below" };
    const size = def.home.size;
    const horizontal = def.home.direction === "left" || def.home.direction === "right";
    api.addPanel({
      id: def.id,
      component: def.id,
      tabComponent: def.id,
      title: def.title(m()),
      renderer: def.renderer,
      minimumWidth: def.minWidth,
      minimumHeight: def.minHeight,
      position: position as never,
      ...(size && horizontal ? { initialWidth: size } : {}),
      ...(size && !horizontal ? { initialHeight: size } : {}),
    });
  };

  const resetLayout = () => {
    api.clear();
    for (const def of defs) add(def);
    // Splits are proportional until the Dock has a size; lay out first, then size the outermost groups first.
    if (el.clientWidth > 0) api.layout(el.clientWidth, el.clientHeight);
    for (const def of [...defs].reverse()) {
      const size = def.home.size;
      const group = api.getPanel(def.id)?.group;
      if (!size || !group) continue;
      const horizontal = def.home.direction === "left" || def.home.direction === "right";
      // The bottom group yields on short windows so the Viewport keeps most of the height.
      const height = Math.round(Math.min(size, Math.max(160, api.height * 0.28)));
      group.api.setSize(horizontal ? { width: size } : { height });
    }
    api.getPanel("assets")?.api.setActive();
    api.getPanel("viewport")?.api.setActive();
  };
  const [open, setOpen] = createSignal<ReadonlySet<string>>(new Set());
  const [maximized, setMaximized] = createSignal(false);
  const sync = () => setOpen(new Set(api.panels.map((p) => p.id)));
  api.onDidAddPanel(sync);
  api.onDidRemovePanel(sync);
  api.onDidMaximizedGroupChange(() => setMaximized(api.hasMaximizedGroup()));
  resetLayout();
  sync();
  // dockview names tabs and groups for assistive tech from the panel title: keep it in the active locale.
  runWithOwner(owner, () =>
    createRoot(() =>
      createEffect(
        () => defs.map((d) => d.title(m())),
        (titles) => defs.forEach((d, i) => api.getPanel(d.id)?.api.setTitle(titles[i])),
      ),
    ),
  );

  return {
    api,
    resetLayout,
    toggleMaximize: () => toggleMaximize(api.activeGroup),
    open,
    maximized,
    showPanel(id) {
      const panel = api.getPanel(id);
      if (panel) panel.api.setActive();
      else add(byId.get(id)!);
    },
  };
}
