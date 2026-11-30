import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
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

/** An Editor App editing a fresh `main`, an agent's client of the Editor, and one of `main`. */
async function editing() {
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
  const run = (id: string) => agent.call("editor.run_command", { id });
  const exists = (sceneId: string) =>
    createInspectionClient(toMain)
      .call("world.get_components", { entity: sceneId })
      .then(
        () => true,
        () => false,
      );
  return { editor, agent, run, exists, toMain: createInspectionClient(toMain) };
}

const created = async (run: (id: string) => Promise<{ result?: unknown }>) =>
  ((await run("entity.create-empty")).result as { sceneId: string }).sceneId;

test("a command's writes are one Undo Group: edit.undo takes them back with the Selection, edit.redo brings them again", async () => {
  const { agent, run, exists } = await editing();
  const sceneId = await created(run);
  expect((await agent.call("editor.state")).undo).toEqual({
    canUndo: true,
    canRedo: false,
    undoLabel: "Create Empty Entity",
    depth: 1,
  });
  const titles = async () =>
    Object.fromEntries((await agent.call("editor.commands")).map((c) => [c.id, c.title]));
  expect(await titles()).toMatchObject({
    "edit.undo": "Undo Create Empty Entity",
    "edit.redo": "Redo",
  });

  await run("edit.undo");
  let state = await agent.call("editor.state");
  expect(await exists(sceneId)).toBe(false);
  expect(state.selection.entities).toEqual([]);
  expect(state.undo).toEqual({
    canUndo: false,
    canRedo: true,
    redoLabel: "Create Empty Entity",
    depth: 0,
  });
  expect(state.status).toBe("Undid Create Empty Entity");
  expect(await titles()).toMatchObject({ "edit.redo": "Redo Create Empty Entity" });

  await run("edit.redo");
  state = await agent.call("editor.state");
  expect(await exists(sceneId)).toBe(true);
  expect(state.selection.entities).toEqual([sceneId]);
  expect(state.status).toBe("Redid Create Empty Entity");
});

test("edit.undo and edit.redo are disabled with a reason while there is nothing to undo or redo", async () => {
  const { agent, run } = await editing();
  const listed = (await agent.call("editor.commands")).filter((c) => c.id.startsWith("edit."));
  expect(listed.find((c) => c.id === "edit.undo")).toMatchObject({
    title: "Undo",
    enabled: false,
    disabledReason: "Requires a change to undo",
  });
  expect(listed.find((c) => c.id === "edit.redo")).toMatchObject({
    enabled: false,
    disabledReason: "Requires an undone change",
  });
  const error = await run("edit.undo").catch((e: IcicleError) => e);
  expect(error).toMatchObject({ kind: "editor.command_disabled" });
});

test("Ctrl+Z undoes and Ctrl+Y redoes", async () => {
  const { editor, agent, run, exists } = await editing();
  const sceneId = await created(run);
  const press = async (key: string) => {
    await agent.call("editor.input", {
      events: [{ kind: "key", key, code: `Key${key.toUpperCase()}`, modifiers: 2 }],
    });
    editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  await press("z");
  expect(await exists(sceneId)).toBe(false);
  await press("y");
  expect(await exists(sceneId)).toBe(true);
});

test("undo reverts only the Editor's own group around an agent's edits, and tells of a conflict with Force Undo when the agent changed it", async () => {
  const { agent, run, exists, toMain } = await editing();
  const sceneId = await created(run);
  await toMain.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "agent", components: { "icicle.Transform": {} } }],
  });
  const second = await created(run);
  await run("edit.undo");
  expect([await exists(second), await exists("agent"), await exists(sceneId)]).toEqual([
    false,
    true,
    true,
  ]);

  await toMain.call("world.apply", {
    ops: [
      {
        op: "mutate",
        entity: sceneId,
        components: { "icicle.Transform": { translation: [1, 2, 3] } },
      },
    ],
  });
  const error = await run("edit.undo").catch((e: IcicleError) => e);
  expect(error).toMatchObject({ kind: "editor.command_failed" });
  const state = await agent.call("editor.state");
  expect(state.toasts).toEqual([
    {
      id: expect.any(String),
      kind: "error",
      text: "Couldn't undo Create Empty Entity: it was changed elsewhere since.",
      detail: (error as IcicleError).message,
      actions: ["edit.force-undo", "edit.cancel-force"],
    },
  ]);
  expect([await exists(sceneId), state.undo.depth]).toEqual([true, 1]);

  await run("edit.force-undo");
  expect([await exists(sceneId), await exists("agent")]).toEqual([false, true]);
  expect((await agent.call("editor.state")).status).toBe("Undid Create Empty Entity");
});

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

test("a Toast shows at the Dock's bottom right on the toast layer, and its action buttons run their command and close it", async () => {
  const { editor, agent, run, exists, toMain } = await editing();
  const sceneId = await created(run);
  await toMain.call("world.apply", {
    ops: [
      { op: "mutate", entity: sceneId, components: { "icicle.Transform": { scale: [2, 2, 2] } } },
    ],
  });
  await run("edit.undo").catch(() => {});
  const ui = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const nodes = await ui();
  const toast = nodes.find((n) => n.layer === "toast" && n.role === "group");
  expect(toast?.name).toBe("Couldn't undo Create Empty Entity: it was changed elsewhere since.");
  expect(toast?.rect.width).toBe(360);
  expect((toast?.rect.x ?? 0) + (toast?.rect.width ?? 0)).toBe(1600 - 16);
  expect((toast?.rect.y ?? 0) + (toast?.rect.height ?? 0)).toBe(900 - 24 - 12);
  const buttons = nodes.filter((n) => n.layer === "toast" && n.role === "button");
  expect(buttons.map((b) => b.name)).toEqual(["Force Undo", "Cancel", "Dismiss"]);

  const click = async (name: string) => {
    const { rect } = (await ui()).find(
      (n) => n.layer === "toast" && n.name === name,
    ) as EditorUiNode;
    const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
    await agent.call("editor.input", {
      events: [
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "up", x, y },
      ],
    });
    editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  await click("Force Undo");
  expect(await exists(sceneId)).toBe(false);
  expect((await agent.call("editor.state")).toasts).toEqual([]);
  // It fades out where it was, with nothing left to press, and is gone after the exit.
  const left = (await ui()).filter((n) => n.layer === "toast");
  expect(left.length).toBeGreaterThan(0);
  expect(left.filter((n) => n.role === "button")).toEqual([]);
  for (let i = 0; i < 8; i++) {
    editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  expect((await ui()).some((n) => n.layer === "toast")).toBe(false);
});

test("the status receipt goes after 4 s of Editor frames", async () => {
  const { editor, agent, run } = await editing();
  await created(run);
  await run("edit.undo");
  for (let i = 0; i < 230; i++) editor.step(1 / 60);
  expect((await agent.call("editor.state")).status).toBe("Undid Create Empty Entity");
  for (let i = 0; i < 20; i++) editor.step(1 / 60);
  expect((await agent.call("editor.state")).status).toBeNull();
});

test("the same failure again shows as one Toast counting it", async () => {
  const { agent } = await editing();
  // An Editor without a user config directory has nowhere to write a Theme.
  const fail = () =>
    agent
      .call("editor.run_command", { id: "view.new-theme", args: { id: "mine" } })
      .catch(() => {});
  await fail();
  await fail();
  const { toasts } = await agent.call("editor.state");
  expect(toasts.map(({ text, count }) => ({ text, count }))).toEqual([
    { text: "Couldn't run New Theme.", count: 2 },
  ]);
});
