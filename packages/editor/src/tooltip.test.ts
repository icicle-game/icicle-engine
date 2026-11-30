import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  builtinTheme,
  elevationStyle,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "./editor-plugin.ts";
import type { EditorUiNode } from "./protocol.ts";
import { tooltipView } from "./tooltip.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

/** An Editor App in a 1600 x 900 window editing a fresh `main`, and an agent's client of it. */
async function sizedEditor() {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const editor = await started(
    createApp({ plugins: [InspectionPlugin, editorPlugin({ connect: () => toMain })] }),
  );
  const tree = editor.world.resource(UiRuntime)?.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  editor.step(1 / 60);
  const agent = createInspectionClient(serveInspection(editor));
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  return { editor, agent, tree, nodes };
}

/** Every node of an `editor.ui_tree` answer, depth first. */
const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** Rests the pointer on `node` for `ms`, through `editor.input`. */
async function hover(
  { editor, agent }: Awaited<ReturnType<typeof sizedEditor>>,
  node: EditorUiNode,
  ms: number,
) {
  const { x, y, width, height } = node.rect;
  await agent.call("editor.input", {
    events: [{ kind: "pointer", phase: "move", x: x + width / 2, y: y + height / 2 }],
  });
  editor.step(1 / 60);
  editor.step(ms / 1000);
}

const maximizeOf = (nodes: readonly EditorUiNode[]) =>
  nodes.find((n) => n.role === "button" && n.name === "Maximize Panel") as EditorUiNode;

test("resting on an icon button shows its Tooltip after 500 ms, 8 below it: the command's title with its Shortcut, then its description", async () => {
  const editor = await sizedEditor();
  const button = maximizeOf(await editor.nodes());
  await hover(editor, button, 450);
  expect((await editor.nodes()).filter((n) => n.layer === "tooltip")).toEqual([]);
  editor.editor.step(0.05);
  const shown = (await editor.nodes()).filter((n) => n.layer === "tooltip");
  const tip = shown.find((n) => n.role === "tooltip") as EditorUiNode;
  expect(tip.name).toBe("Maximize Panel");
  expect(tip.rect.y).toBe(button.rect.y + button.rect.height + 8);
  expect(tip.rect.width).toBeLessThanOrEqual(280);
  const [title, shortcut, description] = flat(tip.children ?? []).filter((n) => n.name);
  expect([title?.name, shortcut?.name, description?.name]).toEqual([
    "Maximize Panel",
    "Shift+Space",
    "Fill the dock with this group, or restore the layout",
  ]);
  // Padding 4 x 8; the Shortcut sits at the right; the description 4 under the title line.
  expect([title?.rect.x, title?.rect.y]).toEqual([tip.rect.x + 8, tip.rect.y + 4]);
  expect((shortcut?.rect.x ?? 0) + (shortcut?.rect.width ?? 0)).toBe(
    tip.rect.x + tip.rect.width - 8,
  );
  expect(description?.rect.y).toBe(tip.rect.y + 4 + 16 + 4);
});

test("a shown Tooltip changes to the Shortcut the Keymap gives its command at once", async () => {
  const editor = await sizedEditor();
  const shortcuts = async () =>
    flat((await editor.nodes()).find((n) => n.role === "tooltip")?.children ?? []).map(
      (n) => n.name,
    );
  await hover(editor, maximizeOf(await editor.nodes()), 500);
  expect(await shortcuts()).toContain("Shift+Space");
  await editor.agent.call("editor.run_command", {
    id: "keymap.set",
    args: { command: "dock.toggle-maximize", keys: ["Ctrl+M"] },
  });
  editor.editor.step(1 / 60);
  expect(await shortcuts()).toContain("Ctrl+M");
});

test("a Tooltip is the overlay surface with a hairline border, small radius and low elevation, in the Theme in use", async () => {
  const editor = await sizedEditor();
  await editor.agent.call("editor.run_command", {
    id: "view.theme",
    args: { theme: "glacier-light", persist: false },
  });
  editor.editor.step(1 / 60);
  await hover(editor, maximizeOf(await editor.nodes()), 500);
  await editor.nodes();
  const t = resolveDesignTokens({
    theme: builtinTheme("glacier-light") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  expect(editor.tree.paintList.find((e) => e.node.role === "tooltip")?.node.style).toMatchObject({
    maxWidth: 280,
    background: t.color.surface.overlay,
    radius: t.radius.sm,
    border: { width: t.stroke.hairline, color: t.color.border.default },
    shadows: elevationStyle(t, "low").shadows,
  });
});

/** A button with no text in it, only an icon. */
const iconOnly = (n: EditorUiNode) =>
  n.role === "button" && !flat(n.children ?? []).some((c) => c.name !== undefined);

test("every icon-only button in the Editor has a Tooltip, with the Dock as it starts and maximized", async () => {
  const editor = await sizedEditor();
  const buttons = (await editor.nodes()).filter(iconOnly);
  expect(buttons.length).toBeGreaterThan(3);
  expect(buttons.filter((b) => !b.tooltip?.title)).toEqual([]);
  await editor.agent.call("editor.run_command", { id: "dock.toggle-maximize" });
  editor.editor.step(1 / 60);
  const maximized = (await editor.nodes()).filter(iconOnly);
  expect(maximized.some((b) => b.name === "Restore Panel")).toBe(true);
  expect(maximized.filter((b) => !b.tooltip?.title)).toEqual([]);
});

test("a Tooltip's data are lines of their own below the description, as they are, and break anywhere", () => {
  const t = resolveDesignTokens({
    theme: builtinTheme("glacier") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  const view = tooltipView(t, {
    title: "floor",
    description: "Material",
    data: ["materials/floor.material.toml", "k7m2qx9rtv"],
  });
  expect(view.children?.map((c) => c.key)).toEqual(["title", "description", "data-0", "data-1"]);
  expect(view.children?.[2]?.text).toMatchObject({
    content: "materials/floor.material.toml",
    verbatim: true,
    wrap: "anywhere",
  });
});
