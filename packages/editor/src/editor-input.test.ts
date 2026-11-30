import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  InputModifier,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test, vi } from "vitest";
import { editorPlugin } from "./editor-plugin.ts";
import type { EditorUiNode } from "./protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

/**
 * An Editor App editing a fresh `main`, its main Window 1600 x 900 logical pixels as a Host frame
 * would make it, and an agent's client of it.
 */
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
  return { editor, agent: createInspectionClient(serveInspection(editor)) };
}

/** Every node of an `editor.ui_tree` answer, depth first. */
const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

test("editor.ui_tree lists the Editor's UI nodes with role, name, rect in logical pixels, states and layer", async () => {
  const { agent } = await sizedEditor();
  const { scale, nodes } = await agent.call("editor.ui_tree", {});
  expect(scale).toBe(1);
  const viewport = flat(nodes).find((n) => n.role === "image" && n.name === "Viewport");
  expect(viewport).toMatchObject({ states: [], layer: "base" });
  expect(viewport?.rect.width).toBeGreaterThan(300);
  const id = viewport?.id as string;
  const { children: _, ...alone } = viewport as EditorUiNode;
  expect(await agent.call("editor.ui_tree", { root: id, depth: 0 })).toEqual({
    scale: 1,
    nodes: [alone],
  });
  const missing = await agent
    .call("editor.ui_tree", { root: "shell/nope" })
    .catch((e: IcicleError) => e.kind);
  expect(missing).toBe("icicle.not_found");
});

test("an agent hovers and focuses through editor.input and reads the states back from editor.ui_tree and editor.state", async () => {
  const { editor, agent } = await sizedEditor();
  const { nodes } = await agent.call("editor.ui_tree", {});
  const id = flat(nodes).find((n) => n.role === "image" && n.name === "Viewport")?.id as string;
  const viewport = async () =>
    (await agent.call("editor.ui_tree", { root: id, depth: 0 })).nodes[0];
  const rect = (await viewport())?.rect ?? { x: 0, y: 0, width: 0, height: 0 };
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];

  const moved = await agent.call("editor.input", {
    events: [{ kind: "pointer", phase: "move", x, y }],
  });
  expect(moved).toEqual({ queued: 1 });
  editor.step(1 / 60);
  expect((await viewport())?.states).toEqual(["hovered"]);

  await agent.call("editor.input", {
    events: [
      { kind: "pointer", phase: "down", x, y },
      { kind: "pointer", phase: "up", x, y },
    ],
  });
  editor.step(1 / 60);
  expect((await viewport())?.states).toEqual(["hovered", "focused"]);
  expect((await agent.call("editor.state")).focus.panel).toBe("viewport");

  // F6 moves to the next island: Assets and Console, under the Viewport.
  await agent.call("editor.input", { events: [{ kind: "key", key: "F6" }] });
  editor.step(1 / 60);
  expect((await agent.call("editor.state")).focus.panel).toBe("assets");
});

test("a Shortcut sent through editor.input runs its Editor Command", async () => {
  const { editor, agent } = await sizedEditor();
  await agent.call("editor.input", {
    events: [{ kind: "key", key: "n", code: "KeyN", modifiers: 2 }],
  });
  editor.step(1 / 60);
  await vi.waitFor(async () =>
    expect((await agent.call("editor.state")).selection.entities).toHaveLength(1),
  );
});

test("editor.input refuses an event that is not a Host Input Event", async () => {
  const { agent } = await sizedEditor();
  const kind = await agent
    .call("editor.input", { events: [{ kind: "pointer", phase: "hover" } as never] })
    .catch((e: IcicleError) => e.kind);
  expect(kind).toBe("icicle.invalid_params");
});

test("the Panel cycle's Shortcuts are rebound like any other", async () => {
  const { editor, agent } = await sizedEditor();
  const panel = async () => (await agent.call("editor.state")).focus.panel;
  const press = async (key: string, modifiers = 0) => {
    await agent.call("editor.input", { events: [{ kind: "key", key, modifiers }] });
    editor.step(1 / 60);
  };
  await agent.call("editor.run_command", {
    id: "keymap.set",
    args: { command: "panel.focus-next", keys: ["F9"] },
  });
  await agent.call("editor.ui_tree", {});
  editor.step(1 / 60);
  const before = await panel();
  await press("F6");
  expect(await panel()).toBe(before);
  await press("F9");
  const first = await panel();
  expect(first).not.toBe(before);
  await press("F9");
  expect(await panel()).not.toBe(first);
  await press("F6", InputModifier.Shift);
  expect(await panel()).toBe(first);
});
