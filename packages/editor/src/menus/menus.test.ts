import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonObject,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "../editor-plugin.ts";
import type { EditorUiNode } from "../protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** An Editor App in a 1600 x 900 window, an agent's client of it, and input a frame apart. */
async function menuEditor(options: Omit<EditorPluginOptions, "connect"> = {}) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const editor = await started(
    createApp({
      plugins: [InspectionPlugin, editorPlugin({ ...options, connect: () => toMain })],
    }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** `n` frames of 1/60 s: the Editor Steps, answers settle and its UI lays out. */
  const frames = async (n = 2) => {
    for (let i = 0; i < n; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  await frames();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  /** The open menus, outermost first: each one's items by name, with their states. */
  const menus = async () => {
    const all = await nodes();
    return all
      .filter((n) => n.role === "menu")
      .map((menu) =>
        all
          .filter((n) => n.role === "menuitem" && n.id.startsWith(`${menu.id}/`))
          .map((n) => ({ name: n.name, states: n.states })),
      );
  };
  /** The names of the items of open menu `level`, and which one is highlighted. */
  const items = async (level: number) => {
    const list = (await menus())[level] ?? [];
    return {
      names: list.map((i) => i.name),
      highlighted: list.find((i) => i.states.includes("selected"))?.name,
    };
  };
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const center = async (role: string, name: string) => {
    const { rect } = await find(role, name);
    return [rect.x + rect.width / 2, rect.y + rect.height / 2] as const;
  };
  /** Each event, then frames enough for a closed menu to fade out. */
  const input = async (...events: readonly object[]) => {
    for (const event of events) {
      await agent.call("editor.input", { events: [event as never] });
      await frames(8);
    }
  };
  const key = (k: string, modifiers = 0) => ({ kind: "key", key: k, modifiers });
  const pointer = (
    phase: string,
    [x, y]: readonly [number, number],
    button = 0,
  ): Record<string, unknown> => ({ kind: "pointer", phase, x, y, button });
  const run = (id: string, args?: JsonObject) =>
    agent.call("editor.run_command", { id, ...(args && { args }) });
  return { agent, tree, frames, nodes, menus, items, find, center, input, key, pointer, run };
}

test("menu.open with a path opens the Main Menu and that submenu, its first item highlighted", async () => {
  const { run, frames, menus, items, agent } = await menuEditor();
  await run("menu.open", { path: ["view"] });
  await frames();
  expect(await menus()).toHaveLength(2);
  expect(await items(0)).toEqual({
    names: ["File", "Edit", "Entity", "View", "Window", "Help"],
    highlighted: "View",
  });
  const view = await items(1);
  expect(view.names.slice(0, 3)).toEqual(["Change Theme…", "Edit Theme", "Language"]);
  expect(view.highlighted).toBe("Change Theme…");
  expect((await agent.call("editor.state")).focus.popup).toBe("menu");
});

test("from the keyboard: F10 opens the Main Menu, arrows wrap, letters jump, Right and Left open and close a submenu, Esc closes one level", async () => {
  const { input, key, items, menus } = await menuEditor();
  await input(key("F10"));
  expect((await items(0)).highlighted).toBe("File");
  await input(key("ArrowUp"));
  expect((await items(0)).highlighted).toBe("Help");
  await input(key("ArrowDown"), key("ArrowDown"), key("ArrowDown"));
  expect((await items(0)).highlighted).toBe("Entity");
  await input(key("ArrowRight"));
  expect(await items(1)).toMatchObject({ highlighted: "Create" });
  await input(key("ArrowLeft"));
  expect(await menus()).toHaveLength(1);
  expect((await items(0)).highlighted).toBe("Entity");
  await input(key("w"), key("Enter"));
  expect((await items(1)).highlighted).toBe("Hierarchy");
  await input(key("Escape"));
  expect(await menus()).toHaveLength(1);
  await input(key("Escape"));
  expect(await menus()).toHaveLength(0);
});

test("an item shows its Shortcut from the Keymap and a check when on, and running it closes every menu", async () => {
  const { run, frames, nodes, items, input, key, menus, agent } = await menuEditor();
  await run("keymap.set", { command: "panel.focus.console", keys: ["Ctrl+Shift+J"] });
  await run("menu.open", { path: ["window"] });
  await frames();
  const window = (await nodes()).filter((n) => n.id.startsWith("shell/menu-1/"));
  const item = (name: string) => window.find((n) => n.role === "menuitem" && n.name === name);
  const shortcut = (name: string) =>
    window.find((n) => n.id.startsWith(`${item(name)?.id}/keys`))?.name;
  expect(shortcut("Hierarchy")).toBe("Ctrl+1");
  expect(shortcut("Console")).toBe("Ctrl+Shift+J");
  expect(item("Hierarchy")?.states).toContain("checked");
  expect(item("Timeline")?.states).not.toContain("checked");

  await run("menu.open", { path: ["view"] });
  await frames();
  expect((await items(1)).names).toContain("Reduce Motion");
  const reduce = async () =>
    (await nodes()).find((n) => n.role === "menuitem" && n.name === "Reduce Motion")?.states;
  expect(await reduce()).not.toContain("checked");
  await input(key("r"), key("e"), key("d"), key("Enter"));
  expect(await menus()).toHaveLength(0);
  expect((await agent.call("editor.state")).theme.reduceMotion).toBe(true);
  await run("menu.open", { path: ["view"] });
  await frames();
  expect(await reduce()).toContain("checked");
});

test("by the pointer: resting on a submenu's item opens it, moving on to another switches, a click runs an item, a press outside closes the menus", async () => {
  const { run, frames, input, pointer, center, items, menus, agent, find } = await menuEditor();
  await run("menu.open");
  await frames();
  const view = await center("menuitem", "View");
  await input(pointer("move", view));
  await frames(12);
  expect((await items(1)).names[0]).toBe("Change Theme…");
  const window = await center("menuitem", "Window");
  await input(pointer("move", window));
  // Off the safe triangle, the switch waits for the pointer to rest, then the submenu delay.
  await frames(30);
  expect(await items(0)).toMatchObject({ highlighted: "Window" });
  expect((await items(1)).names[0]).toBe("Hierarchy");

  const console = await center("menuitem", "Console");
  await input(pointer("move", [console[0] - 60, window[1]]), pointer("move", console));
  await input(pointer("down", console), pointer("up", console));
  expect(await menus()).toHaveLength(0);
  expect((await find("tab", "Console")).states).toContain("selected");

  await run("menu.open", { path: ["help"] });
  await frames();
  const tab = await center("tab", "Inspector");
  await input(pointer("down", tab), pointer("up", tab));
  expect(await menus()).toHaveLength(0);
  // The press that closed the menus did not reach the tab under it.
  expect((await agent.call("editor.state")).focus.panel).not.toBe("inspector");
});

test("a right-click on a tab opens its context menu at the pointer: Close Other Tabs closes the rest of its group", async () => {
  const { input, pointer, center, items, nodes, find } = await menuEditor();
  const tab = await center("tab", "Assets");
  await input(pointer("down", tab, 2), pointer("up", tab, 2));
  expect(await items(0)).toEqual({
    names: ["Close Tab", "Close Other Tabs", "Toggle Maximized Panel", "Move Panel"],
    highlighted: undefined,
  });
  const menu = (await nodes()).find((n) => n.role === "menu");
  expect([menu?.rect.x, menu?.rect.y]).toEqual([tab[0], tab[1] + 2]);
  const other = await center("menuitem", "Close Other Tabs");
  await input(pointer("move", other), pointer("down", other), pointer("up", other));
  expect((await nodes()).some((n) => n.role === "tab" && n.name === "Console")).toBe(false);
  expect((await find("tab", "Assets")).states).toContain("selected");
});

test("the Viewport tab's Close Tab shows greyed with why; Move Panel moves a Panel into another group", async () => {
  const { input, pointer, center, nodes, frames, items, find } = await menuEditor();
  const viewport = await center("tab", "Viewport");
  await input(pointer("down", viewport, 2), pointer("up", viewport, 2));
  const close = await find("menuitem", "Close Tab");
  expect(close.states).toContain("disabled");
  expect((await nodes()).find((n) => n.id === close.id)).toBeDefined();
  const on = [close.rect.x + 4, close.rect.y + 4] as const;
  await input(pointer("down", on), pointer("up", on));
  expect((await nodes()).some((n) => n.role === "tab" && n.name === "Viewport")).toBe(true);

  const assets = await center("tab", "Assets");
  await input(pointer("down", assets, 2), pointer("up", assets, 2));
  const move = await center("menuitem", "Move Panel");
  await input(pointer("move", move));
  await frames(12);
  expect((await items(1)).names).toEqual(["Hierarchy", "Viewport", "Inspector"]);
  const inspector = (await nodes()).filter((n) => n.role === "menuitem" && n.name === "Inspector");
  const target = inspector[inspector.length - 1]?.rect;
  const at = [(target?.x ?? 0) + 20, (target?.y ?? 0) + 10] as const;
  await input(pointer("move", [at[0] - 40, at[1]]), pointer("move", at));
  await input(pointer("down", at), pointer("up", at));
  expect((await find("tab", "Assets")).rect.x).toBeGreaterThan(1276);
});

test("the ⋯ button opens the Panel's menu on press; dragging onto an item and releasing runs it", async () => {
  const { input, pointer, nodes, center, menus, find } = await menuEditor();
  const island = await find("group", "Assets");
  const more = (await nodes()).find(
    (n) => n.role === "button" && n.name === "More Actions" && n.id.startsWith(island.id),
  );
  if (!more) throw new Error("No ⋯ button on the Assets island.");
  const at = [more.rect.x + 8, more.rect.y + 8] as const;
  await input(pointer("down", at));
  expect((await menus())[0]?.map((i) => i.name)).toContain("Toggle Maximized Panel");
  const item = await center("menuitem", "Toggle Maximized Panel");
  await input({ ...pointer("move", item), buttons: 1 }, pointer("up", item));
  expect(await menus()).toHaveLength(0);
  expect((await find("group", "Assets")).rect.height).toBeGreaterThan(800);
});

test("a menu button opens its menu from the keyboard, its first item highlighted, below its left edge", async () => {
  const { input, key, items, nodes, tree, center, pointer } = await menuEditor();
  const tab = await center("tab", "Assets");
  await input(pointer("down", tab), pointer("up", tab), key("End"));
  const more = (await nodes()).find((n) => n.states.includes("focused"));
  expect(more?.name).toBe("More Actions");
  await input(key("Enter"));
  expect((await items(0)).highlighted).toBe("Close Tab");
  const { x, y, height } = more?.rect ?? { x: 0, y: 0, height: 0 };
  // Below the button, or above it where the window ends.
  const menu = tree.findLayout("shell/menu-0");
  expect(menu?.x).toBe(x);
  expect([y + height + 4, y - 4 - (menu?.height ?? 0)]).toContain(menu?.y);
});

test("tabs that do not fit their strip bring a ▾ menu listing the group's Panels, the active one checked", async () => {
  const { run, frames, nodes, input, pointer, items, find } = await menuEditor();
  const moreTabs = async () => (await nodes()).find((n) => n.name === "More Tabs");
  expect(await moreTabs()).toBeUndefined();
  for (const panel of ["game", "assets", "console"]) {
    await run("panel.move-to", { panel, target: { group: "hierarchy" } });
  }
  await frames(3);
  const button = await moreTabs();
  if (!button) throw new Error("No ▾ button on the crowded Hierarchy island.");
  const at = [button.rect.x + 8, button.rect.y + 8] as const;
  await input(pointer("down", at), pointer("up", at));
  expect(await items(0)).toEqual({
    names: ["Hierarchy", "Game", "Assets", "Console"],
    highlighted: undefined,
  });
  const checked = (await nodes()).filter(
    (n) => n.role === "menuitem" && n.states.includes("checked"),
  );
  expect(checked.map((n) => n.name)).toEqual(["Console"]);
  const game = await find("menuitem", "Game");
  const on = [game.rect.x + 20, game.rect.y + 10] as const;
  await input(pointer("move", on), pointer("down", on), pointer("up", on));
  expect((await find("tab", "Game")).states).toContain("selected");
});

test("the maximize button shows only on the hovered or focused group", async () => {
  const { input, center, tree } = await menuEditor();
  const shown = (panel: string) =>
    (tree.findKey(`island-${panel}`) &&
      tree.paintList.find((e) => e.key === "maximize" && e.id.includes(`/island-${panel}/`))?.node
        .style?.color?.[3]) !== 0;
  // The Editor starts with the focus in the Hierarchy.
  expect([shown("hierarchy"), shown("inspector")]).toEqual([true, false]);
  await input({ kind: "pointer", phase: "move", x: (await center("tab", "Inspector"))[0], y: 50 });
  expect(shown("inspector")).toBe(true);
});

test("a menu taller than the window keeps 8 from its edges and scrolls, the highlighted item scrolled into view", async () => {
  const { tree, run, frames, input, key, nodes, items } = await menuEditor();
  tree.setViewport(1600, 200);
  await frames();
  await run("menu.open", { path: ["window"] });
  await frames();
  const menu = async () => (await nodes()).filter((n) => n.role === "menu")[1];
  const box = (await menu())?.rect;
  expect(box && box.y >= 8 && box.y + box.height <= 200 - 8).toBe(true);
  await input(key("ArrowUp"));
  const last = (await items(1)).highlighted;
  expect(last).toBe("Toggle Maximized Panel");
  const shown = (await nodes()).find((n) => n.role === "menuitem" && n.name === last);
  const at = (await menu())?.rect;
  expect(shown && at && shown.rect.y + shown.rect.height <= at.y + at.height).toBe(true);
});

test("tabs too many for their strip first show only the inactive ones' icons, each with its title as Tooltip, before a ▾ menu comes", async () => {
  const { run, frames, nodes } = await menuEditor();
  const strip = async () => {
    const all = await nodes();
    const tabs = all.filter((n) => n.role === "tab" && n.id.includes("island-hierarchy/"));
    const titled = tabs.filter((tab) => all.some((n) => n.id === `${tab.id}/title`));
    return {
      titled: titled.map((n) => n.name),
      tips: tabs.filter((n) => n.tooltip).map((n) => n.tooltip?.title),
      more: all.some((n) => n.name === "More Tabs"),
    };
  };
  const seen: Awaited<ReturnType<typeof strip>>[] = [];
  for (const panel of ["game", "assets", "console"]) {
    await run("panel.move-to", { panel, target: { group: "hierarchy" } });
    await frames(4);
    seen.push(await strip());
  }
  const iconsOnly = seen.findIndex((s) => s.titled.length === 1 && !s.more);
  const menu = seen.findIndex((s) => s.more);
  expect(iconsOnly).toBeGreaterThanOrEqual(0);
  expect(menu).toBeGreaterThan(iconsOnly);
  expect(seen[iconsOnly]?.tips.length).toBe(iconsOnly + 1);
  // Room again: every tab has its title back.
  await run("dock.close-tab", { panel: "console" });
  await run("dock.close-tab", { panel: "assets" });
  await run("dock.close-tab", { panel: "game" });
  await frames(6);
  expect(await strip()).toEqual({ titled: ["Hierarchy"], tips: [], more: false });
});

test("a change of language fits the tabs again at once, so shorter titles show where longer ones did not fit", async () => {
  const { run, frames, nodes } = await menuEditor();
  const titled = async () => {
    const all = await nodes();
    const tabs = all.filter((n) => n.role === "tab" && n.id.includes("island-inspector/"));
    return [tabs.length, tabs.filter((tab) => all.some((n) => n.id === `${tab.id}/title`)).length];
  };
  await run("panel.move-to", { panel: "hierarchy", target: { group: "inspector" } });
  await frames(4);
  expect(await titled()).toEqual([2, 1]);
  await run("view.language", { language: "zh-CN" });
  await frames(4);
  expect(await titled()).toEqual([2, 2]);
});

test("panel.move-to with an edge docks the Panel beside the group, and the Palette asks where", async () => {
  const { run, frames, nodes, agent, input, key } = await menuEditor();
  const island = async (panel: string) =>
    (await nodes()).find((n) => n.role === "group" && n.name === panel)?.rect;
  await run("panel.move-to", { panel: "console", target: { group: "hierarchy", edge: "bottom" } });
  await frames(3);
  const [above, below] = [await island("Hierarchy"), await island("Console")];
  expect(below?.x).toBe(above?.x);
  expect(below?.y).toBe((above?.y ?? 0) + (above?.height ?? 0) + 4);

  await run("palette.open", { query: "move panel" });
  await frames();
  const listed = (await nodes()).filter((n) => n.layer === "overlay" && n.role === "listitem");
  expect(listed.map((n) => n.id.slice(n.id.lastIndexOf("/") + 1))).toContain("panel.move-to");
  await input(key("Escape"));
  await agent.call("editor.run_command", { id: "panel.focus.inspector" });
  await frames(3);
  await agent.call("editor.run_command", { id: "panel.move-to", interactive: true });
  await frames();
  const choices = (await nodes())
    .filter((n) => n.layer === "overlay" && n.role === "listitem")
    .map((n) => n.name);
  expect(choices).toContain("Left of Hierarchy");
  expect(choices).not.toContain("Into Inspector");
  await input({ kind: "text", text: "left of hier" }, key("Enter"));
  const [right, left] = [await island("Hierarchy"), await island("Inspector")];
  expect((left?.x ?? 0) + (left?.width ?? 0) + 4).toBe(right?.x);
});
