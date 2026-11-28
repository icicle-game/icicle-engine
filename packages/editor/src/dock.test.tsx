import type { Optional } from "@icicle-engine/core/protocol-client";
import { within } from "@solidjs/testing-library";
import { type JSX, render } from "@solidjs/web";
import type { IDockviewPanel } from "dockview-core";
import { parse, stringify } from "smol-toml";
import { flush, getOwner, type Owner, onCleanup } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import { consoleLog } from "./console-log.ts";
import { createDock, type Dock } from "./dock.tsx";
import { defaultGameSettings, type GameSettings } from "./game-view.ts";
import { setLocale } from "./i18n/i18n.ts";
import {
  defaultViewportLayout,
  editorPanels,
  type LayoutPreset,
  type LayoutStore,
  layoutPresets,
  type PanelId,
  type ViewportLayout,
} from "./layout.ts";
import { state } from "./state.ts";

const defaultPreset = layoutPresets[0] as (typeof layoutPresets)[number];

/** How often each panel's view was made, and how often one was let go. */
let made: Record<string, number>;
let gone: Record<string, number>;
const docks: { dock: Dock; dispose: () => void }[] = [];

afterEach(async () => {
  for (const { dock, dispose } of docks.splice(0)) {
    dock.dispose();
    dispose();
  }
  document.body.replaceChildren();
  vi.useRealTimers();
  await setLocale("en-US");
});

const view = (id: PanelId) => (): JSX.Element => {
  made[id] = (made[id] ?? 0) + 1;
  onCleanup(() => {
    gone[id] = (gone[id] ?? 0) + 1;
  });
  return <p class="probe">{id}</p>;
};

const views = {
  tree: view("tree"),
  viewport: view("viewport"),
  game: view("game"),
  inspector: view("inspector"),
  assets: view("assets"),
  console: view("console"),
  timeline: view("timeline"),
  vfx: view("vfx"),
  keymap: view("keymap"),
  profiler: view("profiler"),
  viewportActions: () => <button type="button">viewport action</button>,
};

/** A Dock of the Editor's panels in a host of `width` × `height` CSS px. */
async function setUp({
  saved,
  width = 1280,
  height = 800,
  unwritable = false,
}: {
  saved?: string;
  width?: number;
  height?: number;
  unwritable?: boolean;
} = {}) {
  made = {};
  gone = {};
  const host = document.createElement("div");
  // happy-dom lays nothing out.
  Object.defineProperties(host, {
    clientWidth: { get: () => width },
    clientHeight: { get: () => height },
  });
  const saves: string[] = [];
  const store: LayoutStore = {
    load: async () => saved,
    save: async (text) => {
      if (unwritable) throw new Error("read-only");
      saves.push(text);
    },
  };
  const report = vi.fn();
  // The Editor's root, which holds the Dock and listens for the events Solid delegates.
  let owner!: Owner;
  const dispose = render(() => {
    owner = getOwner() as Owner;
    return host;
  }, document.body);
  flush();
  const viewport = state<ViewportLayout>(defaultViewportLayout);
  const log = consoleLog();
  const game = state<GameSettings>(defaultGameSettings);
  const dock = await createDock(host, owner, {
    panels: editorPanels(views),
    store,
    viewport,
    console: log.prefs,
    game,
    report,
  });
  docks.push({ dock, dispose });
  flush();
  return { dock, host, saves, report, dispose, viewport, log, game };
}

/** A saved Layout file's content, untyped as JSON.parse's. */
const read: (text: Optional<string>) => ReturnType<typeof JSON.parse> = (text) => parse(text ?? "");

/** Each group's panels, the active one starred, and its size. */
const groups = (dock: Dock) =>
  dock.api.groups.map((g) => ({
    panels: g.panels.map((p) => (p === g.activePanel ? `${p.id}*` : p.id)),
    size: [g.width, g.height],
  }));

test("the default layout has the tree left of the viewport, assets under both, and the inspector the whole height on the right", async () => {
  const { dock } = await setUp();
  expect(groups(dock)).toEqual(
    expect.arrayContaining([
      { panels: ["tree*"], size: [240, 580] },
      { panels: ["viewport*", "game"], size: [720, 580] },
      { panels: ["assets*", "console", "timeline"], size: [960, 220] },
      { panels: ["inspector*"], size: [320, 800] },
    ]),
  );
  expect(dock.api.groups).toHaveLength(4);
});

const panel = (dock: Dock, id: PanelId) => dock.api.getPanel(id) as IDockviewPanel;

test("a panel's view is made once and stays through moves, floating, maximizing and tab switches; closing lets it go", async () => {
  const { dock, dispose } = await setUp();
  const tree = () => panel(dock, "tree");
  const probe = tree().view.content.element.querySelector(".probe");
  tree().api.moveTo({ group: panel(dock, "assets").group, position: "center" });
  panel(dock, "assets").api.setActive();
  tree().api.setActive();
  dock.api.addFloatingGroup(tree());
  tree().api.moveTo({ group: panel(dock, "viewport").group, position: "left" });
  tree().group.api.maximize();
  dock.api.exitMaximizedGroup();
  flush();
  expect(made.tree).toBe(1);
  expect(gone.tree).toBeUndefined();
  expect(tree().view.content.element.querySelector(".probe")).toBe(probe);

  tree().api.close();
  flush();
  expect(gone.tree).toBe(1);
  // The Editor going away lets go of every open panel's view.
  dispose();
  expect(gone).toEqual({
    tree: 1,
    viewport: 1,
    game: 1,
    assets: 1,
    inspector: 1,
    console: 1,
    timeline: 1,
  });
});

test("showing an open panel activates and focuses it; showing a closed one opens it where it goes by default", async () => {
  const { dock } = await setUp();
  panel(dock, "tree").api.moveTo({ group: panel(dock, "assets").group, position: "center" });
  panel(dock, "assets").api.setActive();
  dock.showPanel("tree");
  expect(groups(dock).map((g) => g.panels)).toContainEqual([
    "assets",
    "console",
    "timeline",
    "tree*",
  ]);
  expect(document.activeElement).toBe(panel(dock, "tree").view.content.element);
  expect(made.tree).toBe(1);

  panel(dock, "inspector").api.close();
  dock.showPanel("inspector");
  // On the Dock's right edge, the whole height again.
  expect(groups(dock)).toContainEqual({ panels: ["inspector*"], size: [320, 800] });
});

test("the viewport has no close button and no Close in its tab's menu; other panels have both", async () => {
  const { dock, host } = await setUp();
  const tab = (id: PanelId) => panel(dock, id).view.tab.element;
  expect(within(tab("viewport")).queryAllByRole("button")).toEqual([]);
  within(tab("tree")).getByRole("button", { name: "Close Entities" }).click();
  expect(dock.api.getPanel("tree")).toBeUndefined();

  const menu = (id: PanelId) => {
    tab(id).dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true }));
    const items = [...host.ownerDocument.querySelectorAll(".dv-context-menu-item")];
    const labels = items.map((item) => item.textContent);
    host.ownerDocument.body.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
    return labels;
  };
  expect(menu("viewport")).toEqual(["Maximize", "Float"]);
  expect(menu("inspector")).toEqual(["Close", "Maximize", "Float", "Pop Out"]);
});

test("a group holding the viewport cannot pop out, by its tab's menu or by Pop Out; any other can", async () => {
  const { dock, host } = await setUp();
  const menu = (id: PanelId) => {
    panel(dock, id).view.tab.element.dispatchEvent(
      new MouseEvent("contextmenu", { bubbles: true, cancelable: true }),
    );
    const labels = [...host.ownerDocument.querySelectorAll(".dv-context-menu-item")].map(
      (item) => item.textContent,
    );
    host.ownerDocument.body.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true }));
    return labels;
  };
  panel(dock, "tree").api.moveTo({ group: panel(dock, "viewport").group, position: "center" });
  flush();
  expect(menu("tree")).not.toContain("Pop Out");
  panel(dock, "tree").api.setActive();
  expect(dock.canPopOut()).toBe(false);
  panel(dock, "inspector").api.setActive();
  expect(dock.canPopOut()).toBe(true);
  expect(dock.popped()).toBe(false);
  expect(menu("inspector")).toContain("Pop Out");
});

test("Float floats a panel at the size its group had, so its header's actions still fit beside its tab", async () => {
  const { dock, host } = await setUp();
  const tab = panel(dock, "viewport").view.tab.element;
  tab.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, cancelable: true }));
  const float = [...host.ownerDocument.querySelectorAll<HTMLElement>(".dv-context-menu-item")].find(
    (item) => item.textContent === "Float",
  );
  float?.click();
  flush();
  const group = panel(dock, "viewport").group;
  expect(group.api.location.type).toBe("floating");
  // happy-dom lays out no floating group: its box says the size it was given.
  const box = group.element.closest<HTMLElement>(".dv-resize-container");
  expect([box?.style.width, box?.style.height]).toEqual(["720px", "580px"]);
});

test("a group's header holds its active panel's actions; the viewport's tab says which panel it is", async () => {
  const { dock } = await setUp();
  const header = () => panel(dock, "viewport").group.element;
  within(header()).getByRole("button", { name: "viewport action" });
  panel(dock, "tree").api.moveTo({ group: panel(dock, "viewport").group, position: "center" });
  flush();
  expect(within(header()).queryByRole("button", { name: "viewport action" })).toBeNull();
  panel(dock, "viewport").api.setActive();
  flush();
  within(header()).getByRole("button", { name: "viewport action" });
  expect(panel(dock, "viewport").view.tab.element.dataset.tab).toBe("viewport");
});

test("the active group maximizes and restores; a floating one does not", async () => {
  const { dock } = await setUp();
  expect(dock.hasActiveGroup()).toBe(true);
  panel(dock, "tree").api.setActive();
  dock.toggleMaximize();
  expect(dock.api.getGroup(panel(dock, "tree").group.id)?.api.isMaximized()).toBe(true);
  expect(dock.maximized()).toBe(true);
  dock.toggleMaximize();
  expect(dock.maximized()).toBe(false);

  dock.api.addFloatingGroup(panel(dock, "tree"));
  panel(dock, "tree").api.setActive();
  dock.toggleMaximize();
  expect(dock.maximized()).toBe(false);
});

test("the default preset brings back the default layout, as Reset Layout does, and saves it at once", async () => {
  const { dock, saves } = await setUp();
  panel(dock, "tree").api.close();
  panel(dock, "inspector").api.moveTo({ group: panel(dock, "viewport").group, position: "center" });
  dock.applyPreset(defaultPreset);
  expect(groups(dock)).toEqual(
    expect.arrayContaining([
      { panels: ["tree*"], size: [240, 580] },
      { panels: ["viewport*", "game"], size: [720, 580] },
      { panels: ["assets*", "console", "timeline"], size: [960, 220] },
      { panels: ["inspector*"], size: [320, 800] },
    ]),
  );
  expect(dock.api.groups).toHaveLength(4);
  expect(saves).toHaveLength(1);
  expect(read(saves[0]).dock).toEqual(dock.api.toJSON());
});

test("a preset opens the panels it picks, each where it goes by default", async () => {
  const { dock } = await setUp();
  dock.applyPreset({
    id: "bare",
    title: () => "Bare",
    open: (p) => p.id !== "console",
  });
  expect(groups(dock).map((g) => g.panels)).toEqual(
    expect.arrayContaining([
      ["tree*"],
      ["viewport*", "game"],
      ["assets*", "profiler", "timeline"],
      ["inspector*", "keymap"],
    ]),
  );
  expect(dock.api.getPanel("console")).toBeUndefined();
});

test("the profiling and animation presets show the profiler or the timeline in their group; the viewport's group stays active", async () => {
  const { dock } = await setUp();
  const preset = (id: string) => layoutPresets.find((p) => p.id === id) as LayoutPreset;
  dock.applyPreset(preset("profiling"));
  expect(groups(dock).map((g) => g.panels)).toEqual(
    expect.arrayContaining([
      ["tree*"],
      ["viewport*", "game"],
      ["assets", "console", "profiler*", "timeline"],
      ["inspector*"],
    ]),
  );
  expect(dock.api.activePanel?.id).toBe("viewport");
  dock.applyPreset(preset("animation"));
  expect(groups(dock).map((g) => g.panels)).toEqual(
    expect.arrayContaining([["assets", "console", "timeline*"]]),
  );
  expect(dock.api.getPanel("profiler")).toBeUndefined();
  expect(dock.api.activePanel?.id).toBe("viewport");
});

test("a Layout's text applied comes back as it was saved, panels, groups and viewport split, and is saved half a second later", async () => {
  vi.useFakeTimers();
  const first = await setUp();
  panel(first.dock, "tree").api.close();
  panel(first.dock, "inspector").api.moveTo({
    group: panel(first.dock, "viewport").group,
    position: "center",
  });
  first.viewport.set({ ...defaultViewportLayout, split: 2, focused: 1 });
  flush();
  const named = first.dock.layout();
  const shape = groups(first.dock).map((g) => g.panels);

  const { dock, viewport, saves } = await setUp();
  expect(dock.restore(named)).toBe(true);
  flush();
  expect(groups(dock).map((g) => g.panels)).toEqual(shape);
  expect(viewport.get()).toEqual({ ...defaultViewportLayout, split: 2, focused: 1 });
  await vi.advanceTimersByTimeAsync(300);
  expect(saves).toEqual([]);
  await vi.advanceTimersByTimeAsync(300);
  expect(read(saves.at(-1)).dock).toEqual(dock.api.toJSON());
  expect(read(saves.at(-1)).viewport).toEqual({ ...defaultViewportLayout, split: 2, focused: 1 });
});

test("a Layout's text that cannot be restored leaves the Layout as it was", async () => {
  const { dock } = await setUp();
  panel(dock, "tree").api.close();
  const before = dock.api.toJSON();
  expect(dock.restore(dock.layout().replace("version = 2", "version = 1"))).toBe(false);
  expect(dock.api.toJSON()).toEqual(before);
  // Of this version, but not a grid dockview can lay out.
  const broken = read(dock.layout());
  broken.dock.grid.root = { type: "branch", data: [{ type: "leaf", data: { views: ["nope"] } }] };
  expect(dock.restore(stringify(broken))).toBe(false);
  expect(dock.api.toJSON()).toEqual(before);
});

test("tabs follow the locale", async () => {
  const { dock } = await setUp();
  await setLocale("en-XA");
  flush();
  const tab = panel(dock, "tree").view.tab.element;
  expect(tab.textContent).toMatch(/^\[.+\]$/);
  expect(panel(dock, "tree").title).toBe(tab.textContent);
});

test("the layout is saved once it has stayed put for half a second", async () => {
  vi.useFakeTimers();
  const { dock, saves } = await setUp();
  await vi.advanceTimersByTimeAsync(1000);
  // Nothing changed.
  expect(saves).toEqual([]);
  panel(dock, "tree").api.close();
  await vi.advanceTimersByTimeAsync(300);
  panel(dock, "assets").api.close();
  await vi.advanceTimersByTimeAsync(300);
  expect(saves).toEqual([]);
  await vi.advanceTimersByTimeAsync(300);
  expect(saves).toHaveLength(1);
  expect(read(saves[0])).toMatchObject({
    version: 2,
    panels: [
      "viewport",
      "game",
      "assets",
      "tree",
      "inspector",
      "console",
      "profiler",
      "timeline",
      "vfx",
      "keymap",
    ],
  });
  expect(Object.keys(read(saves[0]).dock.panels).sort()).toEqual([
    "console",
    "game",
    "inspector",
    "timeline",
    "viewport",
  ]);
});

test("once the page starts to unload, the layout is no longer saved: closing popout windows then is not the user's change", async () => {
  vi.useFakeTimers();
  const { dock, saves } = await setUp();
  panel(dock, "tree").api.close();
  window.dispatchEvent(new Event("beforeunload"));
  panel(dock, "assets").api.close();
  dock.applyPreset(defaultPreset);
  await vi.advanceTimersByTimeAsync(1000);
  expect(saves).toEqual([]);
});

test("a layout that cannot be saved is said once, not on every change after", async () => {
  const { dock, report } = await setUp({ unwritable: true });
  dock.applyPreset(defaultPreset);
  dock.applyPreset(defaultPreset);
  await vi.waitFor(() => expect(report).toHaveBeenCalled());
  await new Promise((resolve) => setTimeout(resolve, 10));
  expect(report).toHaveBeenCalledExactlyOnceWith(new Error("Saving the layout failed: read-only"));
});

test("a saved layout comes back as it was, not maximized, with panels the user closed still closed", async () => {
  vi.useFakeTimers();
  const first = await setUp();
  panel(first.dock, "tree").api.close();
  panel(first.dock, "inspector").api.moveTo({
    group: panel(first.dock, "viewport").group,
    position: "center",
  });
  panel(first.dock, "assets").group.api.maximize();
  first.dock.api.layout(1280, 800);
  await vi.advanceTimersByTimeAsync(600);
  const saved = first.saves.at(-1) as string;

  const { dock, report, saves } = await setUp({ saved });
  expect(groups(dock).map((g) => g.panels)).toEqual(
    expect.arrayContaining([
      ["viewport", "game", "inspector*"],
      ["assets*", "console", "timeline"],
    ]),
  );
  expect(dock.api.groups).toHaveLength(2);
  expect(saved).toContain("maximizedNode");
  expect(dock.api.hasMaximizedGroup()).toBe(false);
  expect(dock.maximized()).toBe(false);
  expect(report).not.toHaveBeenCalled();
  // Loading is not a change to save.
  await vi.advanceTimersByTimeAsync(1000);
  expect(saves).toEqual([]);
});

test("a panel the saved layout did not know of yet opens where it goes by default", async () => {
  const { dock, saves } = await setUp();
  dock.applyPreset(defaultPreset);
  const file = read(saves[0]);
  delete file.dock.panels.tree;
  file.panels = ["viewport", "game", "assets", "inspector", "console", "timeline"];
  const grid = JSON.stringify(file.dock.grid).replace(
    /"views":\["tree"\],"activeView":"tree"/,
    '"views":[]',
  );
  file.dock.grid = JSON.parse(grid);

  const reopened = await setUp({ saved: stringify(file) });
  expect(reopened.dock.api.getPanel("tree")).toBeDefined();
});

test("a layout saved before the timeline existed opens it among the assets' and the Console's tabs, behind the assets", async () => {
  vi.useFakeTimers();
  const { dock, saves } = await setUp();
  panel(dock, "timeline").api.close();
  await vi.advanceTimersByTimeAsync(600);
  const file = read(saves.at(-1));
  expect(file.dock.panels.timeline).toBeUndefined();
  file.panels = ["viewport", "game", "assets", "tree", "inspector", "console"];

  const reopened = await setUp({ saved: stringify(file) });
  expect(groups(reopened.dock).map((g) => g.panels)).toContainEqual([
    "assets*",
    "console",
    "timeline",
  ]);
  expect(reopened.report).not.toHaveBeenCalled();
});

test("a saved layout from before the Game view opens it among the viewport's tabs, the viewport still the one shown", async () => {
  const { dock, saves } = await setUp();
  dock.applyPreset(defaultPreset);
  const file = read(saves[0]);
  delete file.dock.panels.game;
  file.panels = ["tree", "viewport", "inspector", "assets", "console", "timeline"];
  const grid = JSON.stringify(file.dock.grid).replace(
    '"views":["viewport","game"]',
    '"views":["viewport"]',
  );
  file.dock.grid = JSON.parse(grid);

  const reopened = await setUp({ saved: stringify(file) });
  expect(groups(reopened.dock).map((g) => g.panels)).toContainEqual(["viewport*", "game"]);
  expect(reopened.report).not.toHaveBeenCalled();
});

test("a saved layout that cannot be restored gives the default layout, said once", async () => {
  const { dock, report } = await setUp({ saved: '{"version": 0}' });
  expect(dock.api.groups).toHaveLength(4);
  expect(report).toHaveBeenCalledOnce();
  expect(report).toHaveBeenCalledWith(
    new Error("The saved layout couldn't be restored, so the default layout is shown."),
  );
  // No file is no layout to restore, and nothing to say.
  expect((await setUp()).report).not.toHaveBeenCalled();
});

test("on a short Dock the assets give the viewport room, down to 160 px", async () => {
  expect(groups((await setUp({ height: 700 })).dock)).toContainEqual({
    panels: ["assets*", "console", "timeline"],
    size: [960, 196],
  });
  expect(groups((await setUp({ height: 500 })).dock)).toContainEqual({
    panels: ["assets*", "console", "timeline"],
    size: [960, 160],
  });
});

test("the Profiler is not in the default layout and opens among the Console's tabs, or the assets' with the Console closed", async () => {
  const { dock } = await setUp();
  expect(dock.api.getPanel("profiler")).toBeUndefined();
  dock.showPanel("profiler");
  expect(groups(dock).map((g) => g.panels)).toContainEqual([
    "assets",
    "console",
    "timeline",
    "profiler*",
  ]);

  panel(dock, "profiler").api.close();
  panel(dock, "console").api.close();
  dock.showPanel("profiler");
  expect(groups(dock).map((g) => g.panels)).toContainEqual(["assets", "timeline", "profiler*"]);
});

test("the Console opens among the assets' tabs, or under the viewport with the assets closed", async () => {
  const { dock } = await setUp();
  panel(dock, "console").api.close();
  dock.showPanel("console");
  expect(groups(dock).map((g) => g.panels)).toContainEqual(["assets", "timeline", "console*"]);

  panel(dock, "console").api.close();
  panel(dock, "timeline").api.close();
  panel(dock, "assets").api.close();
  dock.showPanel("console");
  // As wide as the viewport, not the Dock: under it alone.
  expect(groups(dock)).toEqual(
    expect.arrayContaining([
      { panels: ["viewport*", "game"], size: [720, 580] },
      { panels: ["console*"], size: [720, 220] },
    ]),
  );
});

test("the viewport's split comes back with the saved layout, and a new split is saved once it has stayed put", async () => {
  vi.useFakeTimers();
  const first = await setUp();
  first.viewport.set({ ...defaultViewportLayout, split: 4, focused: 3 });
  flush();
  await vi.advanceTimersByTimeAsync(300);
  expect(first.saves).toEqual([]);
  await vi.advanceTimersByTimeAsync(300);
  const saved = first.saves.at(-1) as string;
  expect(read(saved).viewport).toEqual({ ...defaultViewportLayout, split: 4, focused: 3 });

  const { viewport, saves } = await setUp({ saved });
  expect(viewport.get()).toEqual({ ...defaultViewportLayout, split: 4, focused: 3 });
  await vi.advanceTimersByTimeAsync(1000);
  expect(saves).toEqual([]);
});

test("the Console's kept settings come back with the saved layout and are saved once they have stayed put; From and search are not saved", async () => {
  vi.useFakeTimers();
  const first = await setUp();
  const prefs = {
    levels: { debug: true, info: true, warn: false, error: true },
    collapse: false,
    clearOnPlay: false,
  };
  first.log.prefs.set(prefs);
  flush();
  await vi.advanceTimersByTimeAsync(600);
  const saved = first.saves.at(-1) as string;
  expect(read(saved).console).toEqual(prefs);

  const { log, saves } = await setUp({ saved });
  expect(log.prefs.get()).toEqual(prefs);
  log.view.set({ ...log.view.get(), search: "slow", from: "app:play" });
  flush();
  await vi.advanceTimersByTimeAsync(1000);
  expect(saves).toEqual([]);
});

test("the Game view's size and scale come back with the saved layout, and are saved once they have stayed put", async () => {
  vi.useFakeTimers();
  const first = await setUp();
  first.game.set({ size: "1920x1080", scale: "0.5" });
  flush();
  await vi.advanceTimersByTimeAsync(600);
  const saved = first.saves.at(-1) as string;
  expect(read(saved).game).toEqual({ size: "1920x1080", scale: "0.5" });

  const { game, saves } = await setUp({ saved });
  expect(game.get()).toEqual({ size: "1920x1080", scale: "0.5" });
  await vi.advanceTimersByTimeAsync(1000);
  expect(saves).toEqual([]);
});

test("a panel is shown while it is its group's active tab and no other group is maximized", async () => {
  const { dock } = await setUp();
  expect([dock.shown("viewport"), dock.shown("game")]).toEqual([true, false]);
  panel(dock, "game").api.setActive();
  expect([dock.shown("viewport"), dock.shown("game")]).toEqual([false, true]);
  panel(dock, "viewport").api.setActive();
  expect(dock.shown("viewport")).toBe(true);
  panel(dock, "assets").group.api.maximize();
  expect([dock.shown("viewport"), dock.shown("assets")]).toEqual([false, true]);
  dock.api.exitMaximizedGroup();
  expect(dock.shown("viewport")).toBe(true);
  panel(dock, "game").api.setActive();
  dock.applyPreset(defaultPreset);
  expect([dock.shown("viewport"), dock.shown("game")]).toEqual([true, false]);
  panel(dock, "game").api.close();
  expect(dock.shown("game")).toBe(false);
});
