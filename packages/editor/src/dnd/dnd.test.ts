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
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "../editor-plugin.ts";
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

/**
 * An Editor App in a 1600 x 900 window editing a fresh `main`, with every method it called on
 * `main`; `host` answers the Host Methods in place of a Host.
 */
async function dndEditor(host: Record<string, (params: never) => unknown> = {}) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const calls: { method: string; params: unknown }[] = [];
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          connect: () => async (message, signal) => {
            const { id, method, params } = JSON.parse(message);
            calls.push({ method, params });
            const answer = host[method];
            if (!answer) return toMain(message, signal);
            return JSON.stringify({ jsonrpc: "2.0", id, result: await answer(params as never) });
          },
        }),
      ],
    }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  const frame = () => {
    editor.step(1 / 60);
    tree.layout(runtime.atlas.engine);
  };
  frame();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const center = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    const { rect } = found;
    return [rect.x + rect.width / 2, rect.y + rect.height / 2] as const;
  };
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    frame();
  };
  const pointer = (phase: string, [x, y]: readonly [number, number]) => ({
    kind: "pointer",
    phase,
    x,
    y,
    buttons: phase === "up" ? 0 : 1,
  });
  return { main, editor, agent, tree, calls, frame, nodes, center, input, pointer };
}

test("a dragged tab follows the pointer as a capsule with the Panel's icon and title", async () => {
  const { nodes, center, input, pointer } = await dndEditor();
  const from = await center("tab", "Console");
  await input(pointer("down", from), pointer("move", [from[0] + 10, from[1] + 30]));
  const dragged = (await nodes()).filter((n) => n.layer === "drag");
  expect(dragged.map((n) => n.name ?? n.rect.width)).toEqual([16, "Console"]);
  await input(pointer("cancel", from));
  expect((await nodes()).filter((n) => n.layer === "drag")).toEqual([]);
});

test("a Theme change during a drag draws its capsule in the new Theme", async () => {
  const { agent, center, input, pointer, tree } = await dndEditor();
  const from = await center("tab", "Console");
  await input(pointer("down", from), pointer("move", [from[0] + 10, from[1] + 30]));
  await agent.call("editor.run_command", {
    id: "view.theme",
    args: { theme: "glacier-light", persist: false },
  });
  await input();
  const light = resolveDesignTokens({
    theme: builtinTheme("glacier-light") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  expect(tree.findKey("drag-preview")?.node.style?.background).toEqual(light.color.surface.overlay);
});

test("assets.place spawns an Asset by its Drop Recipe under a unique name from its file, selects it, and is one Undo Group", async () => {
  const { main, agent } = await dndEditor();
  const placed = await agent.call("editor.run_command", {
    id: "assets.place",
    args: { path: "levels/crate.scene.toml", at: [1, 0, 2] },
  });
  expect(placed).toMatchObject({ result: { sceneId: "crate" } });
  await agent.call("editor.run_command", {
    id: "assets.place",
    args: { path: "levels/crate.scene.toml" },
  });
  const client = createInspectionClient(serveInspection(main));
  const { components } = await client.call("world.get_components", { entity: "crate" });
  expect(components).toMatchObject({
    "icicle.Transform": { translation: [1, 0, 2] },
    "icicle.SceneInstance": { scene: "icicle.scene:levels/crate.scene.toml" },
  });
  expect((await agent.call("editor.state")).selection.entities).toEqual(["crate-2"]);
  await agent.call("editor.run_command", { id: "edit.undo" });
  const left = await client.call("world.query", { with: ["icicle.SceneInstance"], select: [] });
  expect(left.entities.map((e) => e.sceneId)).toEqual(["crate"]);
});

test("system files dropped outside the Viewport import into the Assets folder through host.import_files", async () => {
  const imports: unknown[] = [];
  const { agent, calls, center, input } = await dndEditor({
    "host.import_files": (params) => {
      imports.push(params);
      return {
        imported: [{ source: "/home/u/crate.scene.toml", path: "crate.scene.toml" }],
        failed: [],
      };
    },
  });
  const [x, y] = await center("tab", "Inspector");
  await input({ kind: "drop", x, y: y + 100, paths: ["/home/u/crate.scene.toml"] });
  await expect.poll(() => imports).toEqual([{ paths: ["/home/u/crate.scene.toml"], folder: "" }]);
  await expect.poll(async () => (await agent.call("editor.state")).status).toBe("Imported 1 file");
  expect(calls.some((c) => c.method === "world.apply")).toBe(false);
});

test("system files dropped on the Viewport import, then place at the drop point and select what they made", async () => {
  const { main, agent, nodes, input } = await dndEditor({
    "host.import_files": () => ({
      imported: [{ source: "/home/u/crate.scene.toml", path: "props/crate.scene.toml" }],
      failed: [{ source: "/home/u/C# notes.txt", error: "EACCES: permission denied" }],
    }),
  });
  const viewport = (await nodes()).find((n) => n.role === "image" && n.name === "Viewport");
  const { x, y, width, height } = viewport?.rect ?? { x: 0, y: 0, width: 0, height: 0 };
  await input({
    kind: "drop",
    x: x + width / 2,
    y: y + height / 2,
    paths: ["/home/u/crate.scene.toml", "/home/u/C# notes.txt"],
  });
  await expect
    .poll(async () => (await agent.call("editor.state")).selection.entities)
    .toEqual(["crate"]);
  const client = createInspectionClient(serveInspection(main));
  const { components } = await client.call("world.get_components", { entity: "crate" });
  expect(components).toMatchObject({
    "icicle.SceneInstance": { scene: "icicle.scene:props/crate.scene.toml" },
  });
  const state = await agent.call("editor.state");
  expect(state.toasts).toMatchObject([
    { kind: "error", text: "Couldn't import “C# notes.txt”.", detail: "EACCES: permission denied" },
  ]);
  expect(state.focus.panel).toBe("viewport");
});

test("entity.move-to reparents the Selection in Hierarchy order, keeping world placement by default", async () => {
  const { main, agent } = await dndEditor();
  const client = createInspectionClient(serveInspection(main));
  const spawn = (sceneId: string, x: number) => ({
    op: "spawn" as const,
    sceneId,
    components: { "icicle.Transform": { translation: [x, 0, 0] } },
  });
  await client.call("world.apply", {
    ops: [spawn("crate", 5), spawn("lid", 1), spawn("hinge", 2)],
  });
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["hinge", "lid"] },
  });
  await agent.call("editor.run_command", { id: "entity.move-to", args: { parent: "crate" } });
  const { order } = await client.call("world.hierarchy", {});
  const ids = await Promise.all(
    order.map(async (entity) => (await client.call("world.get_components", { entity })).sceneId),
  );
  expect(ids).toEqual(["crate", "lid", "hinge"]);
  const lid = await client.call("world.get_components", { entity: "lid" });
  expect(lid.components).toMatchObject({ "icicle.Transform": { translation: [-4, 0, 0] } });
});

test("entity.move-to run right after another takes the order that one left", async () => {
  const { main, agent } = await dndEditor();
  const client = createInspectionClient(serveInspection(main));
  await client.call("world.apply", {
    ops: ["crate", "lid", "hinge"].map((sceneId) => ({
      op: "spawn" as const,
      sceneId,
      components: { "icicle.Transform": {} },
    })),
  });
  const move = async (entities: string[], args: object) => {
    await agent.call("editor.run_command", { id: "selection.set", args: { entities } });
    await agent.call("editor.run_command", { id: "entity.move-to", args: args as never });
  };
  await move(["lid"], { parent: null });
  await move(["lid", "hinge"], { parent: "crate" });
  const { order } = await client.call("world.hierarchy", {});
  const ids = await Promise.all(
    order.map(async (entity) => (await client.call("world.get_components", { entity })).sceneId),
  );
  expect(ids).toEqual(["crate", "hinge", "lid"]);
});
