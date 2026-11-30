import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type Optional,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test, vi } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "../editor-plugin.ts";
import type { EditorUiNode } from "../protocol.ts";
import { bottomTop, DOCK_HEIGHT, PICTURE_BOTTOM, PICTURE_TOP, size } from "../shell.fixture.ts";
import { groupOf, layoutText, movePanel, parseLayout, presetLayout } from "./model.ts";

const apps: App[] = [];
afterEach(async () => {
  vi.useRealTimers();
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/**
 * An Editor App in a 1600 x 900 window editing a fresh `main`, its `layout.toml` held in memory,
 * with every message it sent `main`.
 */
async function dockEditor(
  options: { readonly text?: Optional<string> } & Omit<EditorPluginOptions, "connect"> = {},
) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const sent: { method: string; params: unknown }[] = [];
  const writes: string[] = [];
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          ...options,
          connect: () => (message, signal) => {
            const { method, params } = JSON.parse(message);
            sent.push({ method, params });
            return toMain(message, signal);
          },
          layout: {
            read: async () => options.text,
            write: async (text) => void writes.push(text),
          },
        }),
      ],
    }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** A frame: the Editor Steps and lays its UI out, as painting it would. */
  const frame = () => {
    editor.step(1 / 60);
    tree.layout(runtime.atlas.engine);
  };
  frame();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const center = async (role: string, name: string) => {
    const { rect } = await find(role, name);
    return [rect.x + rect.width / 2, rect.y + rect.height / 2] as const;
  };
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    frame();
  };
  const pointer = (phase: string, [x, y]: readonly [number, number], buttons = 1) => ({
    kind: "pointer",
    phase,
    x,
    y,
    buttons: phase === "up" ? 0 : buttons,
  });
  return { editor, agent, tree, sent, writes, frame, nodes, find, center, input, pointer };
}

const box = ({ rect: { x, y, width, height } }: EditorUiNode) => [x, x + width, y, y + height];

test("at 1600 x 900 the islands sit where the shell's grid puts them, 4 px apart", async () => {
  const { find, tree } = await dockEditor();
  expect(box(await find("group", "Hierarchy"))).toEqual([4, 264, 48, 872]);
  expect(box(await find("group", "Viewport"))).toEqual([268, 1272, 48, 652]);
  expect(box(await find("image", "Viewport"))).toEqual([268, 1272, 80, 652]);
  expect(box(await find("group", "Assets"))).toEqual([268, 1272, 656, 872]);
  expect(box(await find("group", "Inspector"))).toEqual([1276, 1596, 48, 872]);
  expect(tree.findKey("status")).toMatchObject({ y: 876, height: 24 });
});

test("islands are the panel color with no border, the Viewport's has no body, and only the focused group's indicator is the accent", async () => {
  const { tree, center, input, pointer } = await dockEditor();
  const t = resolveDesignTokens({
    theme: builtinTheme("glacier") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  const style = (key: string) => tree.findKey(key)?.node.style;
  expect(style("island-hierarchy")).toMatchObject({ background: t.color.surface.panel });
  expect(style("island-hierarchy")?.border).toBeUndefined();
  expect(style("island-viewport")?.background).toBeUndefined();
  expect(style("tabs-hierarchy")?.background).toBeUndefined();

  const at = await center("tab", "Hierarchy");
  await input(pointer("down", at), pointer("up", at));
  const indicators = (group: string) =>
    tree.paintList
      .filter((e) => e.id.includes(`/tabs-${group}/`) && e.key === "indicator")
      .map((e) => e.node.style?.background);
  expect(indicators("hierarchy")).toEqual([t.color.accent.base]);
  // One line a group, under its active tab: Viewport's, not Game's.
  expect(indicators("viewport")).toEqual([t.color.text.tertiary]);
  expect(indicators("assets")).toEqual([t.color.text.tertiary]);
});

test("the Editor starts with the focus in its first Panel, without a focus ring", async () => {
  const { agent, find, frame } = await dockEditor();
  frame();
  expect((await agent.call("editor.state")).focus.panel).toBe("hierarchy");
  expect((await find("tab", "Hierarchy")).states).not.toContain("focusVisible");
});

test("the Editor sizes main's Window to the Viewport's picture in device pixels", async () => {
  const { sent, frame } = await dockEditor();
  frame();
  expect(sent.filter((m) => m.method === "render.set_window_size")).toEqual([
    {
      method: "render.set_window_size",
      params: { window: "main", width: 1004, height: PICTURE_BOTTOM - PICTURE_TOP },
    },
  ]);
  const scaled = await dockEditor({ uiScale: 1.25 });
  scaled.frame();
  expect(scaled.sent.find((m) => m.method === "render.set_window_size")?.params).toEqual({
    window: "main",
    width: 1255,
    height: Math.round((PICTURE_BOTTOM - PICTURE_TOP) * 1.25),
  });
});

test("a click on a tab shows its Panel, its close button closes it, and panel.focus opens it at its home", async () => {
  const { agent, find, center, input, pointer, nodes } = await dockEditor();
  const click = async (at: readonly [number, number]) =>
    input(pointer("down", at), pointer("up", at));
  await click(await center("tab", "Game"));
  expect((await find("group", "Game")).rect.x).toBe(268);

  const assets = await find("tab", "Assets");
  await click(await center("tab", "Assets"));
  const close = (await nodes()).find(
    (n) => n.role === "button" && n.name === "Close Tab" && n.id.startsWith(assets.id),
  );
  await click([(close?.rect.x ?? 0) + 8, (close?.rect.y ?? 0) + 8]);
  expect((await nodes()).some((n) => n.role === "tab" && n.name === "Assets")).toBe(false);
  expect((await find("group", "Console")).rect.y).toBe(656);

  await agent.call("editor.run_command", { id: "panel.focus.assets" });
  // One frame lays the island out, the next focuses it.
  await input();
  await input();
  expect((await find("tab", "Assets")).states).toContain("selected");
  expect((await agent.call("editor.state")).focus.panel).toBe("assets");
});

test("the Viewport has no close button, and dock.close-tab refuses to close it", async () => {
  const { agent, nodes, find } = await dockEditor();
  const viewportTab = await find("tab", "Viewport");
  expect(
    (await nodes()).some((n) => n.id.startsWith(`${viewportTab.id}/`) && n.role === "button"),
  ).toBe(false);
  const error = await agent
    .call("editor.run_command", { id: "dock.close-tab", args: { panel: "viewport" } })
    .catch((e: { kind: string }) => e.kind);
  expect(error).toBe("editor.command_failed");
});

test("the active tab's indicator is one strip-wide node that springs to the tab shown, 8 px inside it", async () => {
  // The line is under the active tab from the first layout on.
  const { tree, center, input, frame } = await dockEditor();
  const indicators = () =>
    tree.paintList.filter((e) => e.id.includes("/tabs-assets/") && e.key === "indicator");
  const tab = (panel: string) => tree.findKey(`tab-${panel}`);
  const under = (panel: string) => {
    const [line] = indicators();
    const t = tab(panel);
    return line && t && [line.x - t.x, t.x + t.width - (line.x + line.width)];
  };
  expect(indicators()).toHaveLength(1);
  expect(indicators()[0]?.node.layoutTransition).toBe(true);
  expect(under("assets")).toEqual([8, 8]);
  const at = await center("tab", "Console");
  await input({ kind: "pointer", phase: "down", x: at[0], y: at[1], buttons: 1 });
  await input({ kind: "pointer", phase: "up", x: at[0], y: at[1], buttons: 0 });
  frame();
  // The same node, so its painted box moves over from Assets rather than jumping.
  expect(indicators()).toHaveLength(1);
  expect(under("console")).toEqual([8, 8]);
});

test("a splitter shows its line 150 ms after the pointer rests on it, and the maximize button only on a hovered or focused group", async () => {
  const { tree, nodes, input, pointer, frame } = await dockEditor();
  const t = resolveDesignTokens({
    theme: builtinTheme("glacier") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  const splitter = (await nodes()).filter((n) => n.role === "separator")[0] as EditorUiNode;
  const line = () => tree.findLayout(splitter.id)?.node.style?.background;
  const at = [
    splitter.rect.x + splitter.rect.width / 2,
    splitter.rect.y + splitter.rect.height / 2,
  ] as const;
  await input(pointer("move", at, 0));
  expect(line()).not.toEqual(t.color.border.strong);
  for (let i = 0; i < 6; i++) frame();
  expect(line()).not.toEqual(t.color.border.strong);
  for (let i = 0; i < 6; i++) frame();
  expect(line()).toEqual(t.color.border.strong);

  const maximize = (group: string) =>
    tree.paintList.find((e) => e.id.includes(`/island-${group}/`) && e.key === "maximize")?.node
      .style?.color;
  // Hierarchy has the focus; Assets is neither focused nor under the pointer.
  expect(maximize("hierarchy")).toEqual(t.color.text.secondary);
  expect(maximize("assets")).toEqual([0, 0, 0, 0]);
  const assets = tree.findKey("island-assets");
  await input(pointer("move", [(assets?.x ?? 0) + 100, (assets?.y ?? 0) + 100], 0));
  expect(maximize("assets")).toEqual(t.color.text.secondary);
});

test("dragging a splitter resizes the group beside it down to its minimum, and the Layout is written once it settles", async () => {
  const { nodes, input, pointer, find, writes } = await dockEditor();
  const splitter = (await nodes()).filter((n) => n.role === "separator")[0];
  const at = [(splitter?.rect.x ?? 0) + 1, 400] as const;
  await input(pointer("down", at), pointer("move", [at[0] + 40, 400]));
  expect(box(await find("group", "Hierarchy"))).toEqual([4, 304, size.header, 872]);
  await input(pointer("move", [at[0] - 20, 400]));
  // The delta counts from where the drag began.
  expect(box(await find("group", "Hierarchy"))).toEqual([4, 244, size.header, 872]);
  await input(pointer("move", [at[0] - 200, 400]), pointer("up", [at[0] - 200, 400]));
  // Hierarchy needs 200.
  expect(box(await find("group", "Hierarchy"))).toEqual([4, 204, size.header, 872]);
  expect((await find("group", "Viewport")).rect.x).toBe(208);
  await vi.waitFor(() => expect(writes).toHaveLength(1), { timeout: 2000 });
  const saved = parseLayout(writes[0] as string, () => true);
  expect(saved && groupOf(saved, "hierarchy")?.size).toBe(200);
});

test("a focused splitter moves 8 px a press of an arrow key", async () => {
  const { input, find } = await dockEditor();
  // With no Panel focused, Tab reaches the splitters between them, first the one under the Viewport.
  await input({ kind: "key", key: "Tab" }, { kind: "key", key: "ArrowDown" });
  expect(box(await find("group", "Assets"))).toEqual([268, 1272, bottomTop("default") + 8, 872]);
});

test("dragging a tab over an island previews the zone under the pointer, and dropping docks it there", async () => {
  const { input, pointer, center, find, tree } = await dockEditor();
  const from = await center("tab", "Console");
  const hierarchy = await find("group", "Hierarchy");
  // The bottom band of Hierarchy, away from the Dock's edges.
  const to = [hierarchy.rect.x + 130, hierarchy.rect.y + hierarchy.rect.height - 60] as const;
  await input(pointer("down", from), pointer("move", [from[0] + 10, from[1]]), pointer("move", to));
  const half = (DOCK_HEIGHT - size.island.gap) / 2;
  expect(tree.findKey("drop-preview")).toMatchObject({
    x: 4,
    y: size.header + half + size.island.gap,
    width: 260,
    height: half,
  });
  await input(pointer("up", to));
  expect(tree.findKey("drop-preview")).toBeUndefined();
  expect(box(await find("group", "Hierarchy"))).toEqual([4, 264, size.header, size.header + half]);
  expect(box(await find("group", "Console"))).toEqual([4, 264, 872 - half, 872]);
});

test("a tab dragged over another tab for 500 ms switches to it", async () => {
  const { input, pointer, center, find, frame } = await dockEditor();
  const from = await center("tab", "Hierarchy");
  const game = await center("tab", "Game");
  await input(
    pointer("down", from),
    pointer("move", [from[0] + 10, from[1]]),
    pointer("move", game),
  );
  for (let i = 0; i < 40; i++) frame();
  expect((await find("tab", "Game")).states).toContain("selected");
  await input(pointer("cancel", game));
});

test("Shift+Space maximizes the focused group over the Dock, and again restores it", async () => {
  const { input, pointer, center, find, nodes } = await dockEditor();
  const at = await center("tab", "Assets");
  await input(pointer("down", at), pointer("up", at));
  await input({ kind: "key", key: " ", code: "Space", modifiers: 1 });
  expect(box(await find("group", "Assets"))).toEqual([4, 1596, size.header, 872]);
  expect((await nodes()).filter((n) => n.role === "tab").map((n) => n.name)).toEqual([
    "Assets",
    "Console",
  ]);
  await input({ kind: "key", key: " ", code: "Space", modifiers: 1 });
  expect(box(await find("group", "Assets"))).toEqual([268, 1272, bottomTop("default"), 872]);
});

test("layout.toml keeps the preset applied and whether the Layout changed since, and the next session starts in both", async () => {
  const { agent, writes } = await dockEditor();
  await agent.call("editor.run_command", { id: "layout.apply", args: { id: "vfx" } });
  await vi.waitFor(() => expect(writes).toHaveLength(1), { timeout: 2000 });
  const next = await dockEditor({ text: writes[0] });
  expect((await next.agent.call("editor.state")).layout).toMatchObject({
    base: "vfx",
    modified: false,
  });
  expect(box(await next.find("group", "VFX Graph"))).toEqual([268, 1272, bottomTop("vfx"), 872]);

  await next.agent.call("editor.run_command", { id: "dock.close-tab", args: { panel: "console" } });
  await vi.waitFor(() => expect(next.writes).toHaveLength(1), { timeout: 2000 });
  const third = await dockEditor({ text: next.writes[0] });
  expect((await third.agent.call("editor.state")).layout).toMatchObject({
    base: "vfx",
    modified: true,
  });
});

test("the Editor starts in the Project's layout.toml, and in Default with a status receipt when it cannot read it", async () => {
  const stored = movePanel(presetLayout("default", 1600, DOCK_HEIGHT), "inspector", {
    kind: "tabs",
    group: "hierarchy",
    index: 1,
  });
  const { find } = await dockEditor({ text: layoutText(stored) });
  expect(box(await find("group", "Inspector"))).toEqual([4, 264, size.header, 872]);

  const broken = await dockEditor({ text: "version = 3\nroot = 1\n" });
  expect(box(await broken.find("group", "Inspector"))).toEqual([1276, 1596, size.header, 872]);
  expect((await broken.agent.call("editor.state")).status).toBe(
    "Couldn't read the saved layout. Showing the “Default” layout.",
  );
});
