import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InputModifier,
  InspectionPlugin,
  type JsonValue,
  memoryAssetSource,
  type Optional,
  SceneId,
  SceneInstance,
  serveInspection,
  Transform,
  TransformPlugin,
  tomlText,
} from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import type { LayoutStore } from "../dock/dock.ts";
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

const { Shift: SHIFT, Control: CTRL } = InputModifier;

const crate = tomlText({
  format: "icicle.scene@1",
  components: { "icicle.ChildOf": 1 },
  entities: [{ id: "Crate" }, { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } }],
});

/**
 * A `main` with the roots `camera`, `room` (holding `floor` and `wall`, `wall` holding `lamp`)
 * and the crate Scene Instance `left`, and nothing else unless `more` spawns it.
 */
async function sceneMain(more?: (main: App) => void): Promise<App> {
  const files = definePlugin({
    name: "test.files",
    build(app) {
      app.add(AssetSourceKind, memoryAssetSource("test.files", { "crate.scene.toml": crate }));
    },
  });
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin, files], mode: "edit" }),
  );
  const agent = createInspectionClient(serveInspection(main));
  const spawn = (sceneId: string, parent?: string) => ({
    op: "spawn" as const,
    sceneId,
    components: {
      "icicle.Transform": {},
      ...(parent !== undefined && { "icicle.ChildOf": { parent } }),
    },
  });
  await agent.call("world.apply", {
    ops: [
      spawn("camera"),
      spawn("room"),
      spawn("floor", "room"),
      spawn("wall", "room"),
      spawn("lamp", "wall"),
    ],
  });
  const scene = main.assets.load("icicle.scene:crate.scene.toml");
  main.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  more?.(main);
  await main.assets.settled();
  main.step(0);
  return main;
}

/** A Project file kept in memory. */
function memoryFile(text?: string): LayoutStore & { text: Optional<string> } {
  const file = {
    text,
    read: async () => file.text,
    write: async (next: string) => {
      file.text = next;
    },
  };
  return file;
}

/**
 * An Editor App in a 1600 x 900 window editing `main`, its `render.*` calls answered with nothing
 * and kept, with the Hierarchy focused.
 */
async function hierarchyEditor(
  main: App,
  options: { readonly expanded?: Optional<LayoutStore> } = {},
) {
  const toMain = serveInspection(main);
  const sent: { method: string; params: Record<string, unknown> }[] = [];
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          connect: () => async (message, signal) => {
            const { id, method, params = {} } = JSON.parse(message);
            sent.push({ method, params });
            if (!method.startsWith("render.")) return toMain(message, signal);
            return JSON.stringify({ jsonrpc: "2.0", id, result: null });
          },
          ...(options.expanded && { hierarchy: options.expanded }),
        }),
      ],
    }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** Frames until the answers to the Editor's protocol calls are in and laid out. */
  const settle = async () => {
    for (let i = 0; i < 4; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  const run = (id: string, args?: JsonValue) =>
    agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
  await settle();
  await run("panel.focus.hierarchy");
  await settle();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const rows = async () => (await nodes()).filter((n) => n.role === "treeitem");
  const names = async () => (await rows()).map((n) => n.name);
  const row = async (name: string) => {
    const found = (await rows()).find((n) => n.name === name);
    if (!found) throw new Error(`No row "${name}" in the Hierarchy.`);
    return found;
  };
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    await settle();
  };
  const at = ({ rect }: EditorUiNode, dx = rect.width / 2) => ({
    x: rect.x + dx,
    y: rect.y + rect.height / 2,
  });
  /** A click on `node`, `dx` from its left edge or in its middle, with `modifiers` held. */
  const click = (node: EditorUiNode, modifiers = 0, dx?: number) => {
    const p = { ...at(node, dx), modifiers };
    return input(
      { kind: "pointer", phase: "down", ...p },
      { kind: "pointer", phase: "up", ...p, buttons: 0 },
    );
  };
  const key = (key: string, modifiers = 0) =>
    input({ kind: "key", key, code: key.length > 1 ? key : `Key${key.toUpperCase()}`, modifiers });
  const selection = async () => (await agent.call("editor.state")).selection;
  const selected = async () =>
    (await rows()).filter((n) => n.states.includes("selected")).map((n) => n.name);
  const of = (method: string) => sent.filter((m) => m.method === method).map((m) => m.params);
  return {
    editor,
    agent,
    tree,
    settle,
    run,
    nodes,
    rows,
    names,
    row,
    find,
    input,
    click,
    key,
    selection,
    selected,
    of,
  };
}

test("the Hierarchy shows main's root Entities as 24 px tree rows in Hierarchy order, a row with children folded under a chevron", async () => {
  const { rows, tree } = await hierarchyEditor(await sceneMain());
  const shown = await rows();
  expect(shown.map((n) => n.name)).toEqual(["camera", "room", "left"]);
  expect(shown.map((n) => n.rect.height)).toEqual([24, 24, 24]);
  expect(shown.map((n) => n.states.includes("expanded"))).toEqual([false, false, false]);
  const icons = shown.map((n) => tree.findNode(`${n.id}/body/kind`)?.icon?.name);
  expect(icons).toEqual(["entity", "entity", "scene"]);
  const chevrons = shown.map(
    (n) => tree.findNode(`${n.id}/body/chevron`)?.children?.[0]?.icon?.name,
  );
  expect(chevrons).toEqual([undefined, "chevron-right", "chevron-right"]);
});

test("a chevron or Right opens a row, Shift+Right every row below it, Left folds; the Project keeps which rows are open", async () => {
  const file = memoryFile();
  const main = await sceneMain();
  const { names, row, click, key, input } = await hierarchyEditor(main, { expanded: file });
  // The chevron sits 8 px into the row's 4 px inset body.
  await click(await row("room"), 0, 4 + 8 + 8);
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "left"]);
  expect((await row("room")).states).toContain("expanded");
  expect(file.text).toBe('expanded = ["room"]\n');

  await click(await row("wall"));
  await key("ArrowRight");
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "lamp", "left"]);
  await key("ArrowLeft");
  await key("ArrowLeft");
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "left"]);
  await key("ArrowLeft");
  expect(await names()).toEqual(["camera", "room", "left"]);
  await key("ArrowRight", SHIFT);
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "lamp", "left"]);
  await input();

  const again = await hierarchyEditor(main, { expanded: file });
  expect(await again.names()).toEqual(["camera", "room", "floor", "wall", "lamp", "left"]);
});

test("a click selects a row, Ctrl adds one, Shift takes the run from the anchor, Down moves the Selection, a click on nothing clears it", async () => {
  const { row, click, key, selection, selected, nodes } = await hierarchyEditor(await sceneMain());
  await click(await row("camera"));
  expect(await selection()).toEqual({ entities: ["camera"], active: "camera" });
  expect(await selected()).toEqual(["camera"]);
  await click(await row("left"), CTRL);
  expect(await selection()).toEqual({ entities: ["camera", "left"], active: "left" });
  await click(await row("camera"), SHIFT);
  expect(await selection()).toEqual({ entities: ["left", "room", "camera"], active: "camera" });
  await key("ArrowDown");
  expect(await selection()).toEqual({ entities: ["room"], active: "room" });
  const tree = (await nodes()).find((n) => n.role === "tree") as EditorUiNode;
  const { x, y, width, height } = tree.rect;
  await click({ ...tree, rect: { x, y: y + height - 40, width, height: 20 } });
  expect(await selection()).toEqual({ entities: [], active: null });
});

const glacier = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});

test("a selected row takes the focused selection color while the Hierarchy has the focus and the unfocused one otherwise", async () => {
  const { row, click, run, tree, settle } = await hierarchyEditor(await sceneMain());
  await click(await row("camera"));
  const body = async () => tree.findNode(`${(await row("camera")).id}/body`)?.style?.background;
  expect(await body()).toEqual(glacier.color.selection.focused);
  await run("panel.focus.viewport");
  await settle();
  expect(await body()).toEqual(glacier.color.selection.unfocused);
});

test("an Entity made Active elsewhere opens its ancestors and scrolls its row into the middle", async () => {
  const main = await sceneMain((m) => {
    for (let i = 0; i < 60; i++) m.world.spawn([SceneId, `prop-${i}`]);
  });
  const { run, names, row, tree, settle } = await hierarchyEditor(main);
  await run("selection.set", { entities: ["lamp"] });
  await settle();
  expect((await names()).slice(0, 6)).toEqual(["camera", "room", "floor", "wall", "lamp", "left"]);
  expect((await row("lamp")).states).toContain("selected");

  await run("selection.set", { entities: ["prop-30"] });
  await settle();
  const list = tree.findKey("hierarchy-tree");
  const shown = await row("prop-30");
  const middle = (list?.y ?? 0) + (list?.height ?? 0) / 2;
  expect(Math.abs(shown.rect.y + shown.rect.height / 2 - middle)).toBeLessThanOrEqual(24);

  // An Entity just spawned shows once the Hierarchy has read it.
  const { result } = await run("entity.create-empty");
  await settle();
  const made = await row((result as { sceneId: string }).sceneId);
  expect(made.rect.y + made.rect.height).toBeLessThanOrEqual((list?.y ?? 0) + (list?.height ?? 0));
});

test("the filter keeps the rows whose Scene Id has its text, under their ancestors, and t: keeps those with a Component of that type", async () => {
  const { names, find, click, input, nodes, run, selection } = await hierarchyEditor(
    await sceneMain(),
  );
  await click(await find("textbox", "Filter entities"));
  await input({ kind: "text", text: "AMP" });
  expect(await names()).toEqual(["room", "wall", "lamp"]);
  await run("hierarchy.filter", { text: "t:sceneinst" });
  await input();
  expect(await names()).toEqual(["left"]);
  await run("hierarchy.filter", { text: "t:ChildOf l" });
  await input();
  expect(await names()).toEqual([
    "room",
    "floor",
    "wall",
    "lamp",
    "left",
    "left/Crate",
    "left/Lid",
  ]);

  // Select All in the filtered Hierarchy takes the rows it shows.
  await run("hierarchy.filter", { text: "oo" });
  await input();
  await run("selection.all");
  expect((await selection()).entities).toEqual(["room", "floor"]);

  await run("hierarchy.filter", { text: "nothing-like-it" });
  await input();
  expect(await names()).toEqual([]);
  expect((await nodes()).some((n) => n.name === "No entities match the filter.")).toBe(true);
});

test("the type filter button lists the Component types in the scene, each a check that adds or drops its t: word", async () => {
  const { find, click, nodes, names } = await hierarchyEditor(await sceneMain());
  await click(await find("button", "Filter by Type"));
  const items = (await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items).toEqual(expect.arrayContaining(["ChildOf", "SceneInstance", "Transform"]));
  await click(await find("menuitem", "SceneInstance"));
  expect(await names()).toEqual(["left"]);
  expect((await find("textbox", "Filter entities")).name).toBe("Filter entities");
  expect((await find("button", "Filter by Type")).states).toContain("checked");
});

test("the type filter menu leaves out derived Components, such as GlobalTransform", async () => {
  const { find, click, nodes } = await hierarchyEditor(await sceneMain());
  await click(await find("button", "Filter by Type"));
  const items = (await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items).toContain("Transform");
  expect(items).not.toContain("GlobalTransform");
});

test("Escape in the filter box clears it and puts the focus back on the tree", async () => {
  const { names, find, click, input, agent } = await hierarchyEditor(await sceneMain());
  await click(await find("textbox", "Filter entities"));
  await input({ kind: "text", text: "lamp" });
  expect(await names()).toEqual(["room", "wall", "lamp"]);
  await input({ kind: "key", key: "Escape", code: "Escape" });
  expect(await names()).toEqual(["camera", "room", "left"]);
  expect((await agent.call("editor.state")).focus.panel).toBe("hierarchy");
  expect((await find("tree", "Hierarchy")).states).toContain("focused");
});

test("an Entity without a Scene Id shows dimmed, its tooltip telling why, and a click selects it by its Entity Id", async () => {
  const { row, click, selection, tree } = await hierarchyEditor(
    await sceneMain((main) => {
      main.world.spawn();
    }),
  );
  const bare = await row("Entity 6");
  expect(bare.tooltip?.title).toBe("Entity 6");
  expect(bare.tooltip?.description).toBe("It has no scene ID, so it isn't saved with the scene.");
  // Its name, not a rename field, in the dimmed text color.
  const name = tree
    .findLayout(bare.id)
    ?.node.children?.[0]?.children?.find((c) => c.key === "name");
  expect(name?.style?.color).toEqual(glacier.color.text.tertiary);
  await click(bare);
  expect((await selection()).entities).toEqual(["#6"]);
});

test("an empty scene says so and offers Create Empty Entity, which spawns one that the Hierarchy shows selected", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { nodes, find, click, rows, tree } = await hierarchyEditor(main);
  expect((await nodes()).some((n) => n.name === "No entities in this scene.")).toBe(true);
  // What does not fit beside the message wraps under it, in the Panel.
  const panel = tree.findKey("hierarchy-tree");
  const links = [
    await find("button", "Create Empty Entity"),
    await find("button", "Add from Assets…"),
  ];
  for (const { rect } of links) {
    expect(rect.x).toBeGreaterThanOrEqual(panel?.x ?? 0);
    expect(rect.x + rect.width).toBeLessThanOrEqual((panel?.x ?? 0) + (panel?.width ?? 0));
  }
  const button = await find("button", "Create Empty Entity");
  expect(button.tooltip?.shortcut).toBe("Ctrl+N");
  await click(button);
  const shown = await rows();
  expect(shown).toHaveLength(1);
  expect(shown[0]?.states).toContain("selected");
});

test("Escape in the filter box of an empty scene focuses the Hierarchy, which takes no focus from elsewhere as an Entity comes", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { click, find, input, agent, rows, nodes } = await hierarchyEditor(main);
  await click(await find("textbox", "Filter entities"));
  await input({ kind: "key", key: "Escape", code: "Escape" });
  expect((await nodes()).find((n) => n.states.includes("focused"))?.name).toBe("Hierarchy");
  await agent.call("editor.run_command", { id: "panel.focus.inspector" });
  await agent.call("editor.run_command", { id: "entity.create-empty" });
  await input();
  expect(await rows()).toHaveLength(1);
  expect((await agent.call("editor.state")).focus.panel).toBe("inspector");
});

test("an empty scene's Add from Assets… button brings the Assets Panel forward", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { find, click, agent } = await hierarchyEditor(main);
  await click(await find("button", "Add from Assets…"));
  expect((await agent.call("editor.state")).focus.panel).toBe("assets");
});

test("F2 renames the Active Entity in its row: Enter writes the Scene Id, which the Selection follows and Undo puts back", async () => {
  const main = await sceneMain();
  const { row, click, key, input, nodes, names, selection, run } = await hierarchyEditor(main);
  await click(await row("camera"));
  await key("F2");
  const field = (await nodes()).find((n) => n.role === "textbox" && n.name === "Scene Id");
  expect(field?.states).toContain("focused");
  await input({ kind: "text", text: "eye" });
  await key("Enter");
  expect(await names()).toEqual(["eye", "room", "left"]);
  expect(await selection()).toEqual({ entities: ["eye"], active: "eye" });
  expect((await row("eye")).states).toContain("focused");

  await run("edit.undo");
  await input();
  expect(await names()).toEqual(["camera", "room", "left"]);
  expect(await selection()).toEqual({ entities: ["camera"], active: "camera" });

  await key("F2");
  await input({ kind: "text", text: "never" });
  await key("Escape");
  expect(await names()).toEqual(["camera", "room", "left"]);
  expect((await nodes()).some((n) => n.role === "textbox" && n.name === "Scene Id")).toBe(false);
});

test("leaving the rename field commits its text and leaves the focus where the press put it; an empty name changes nothing", async () => {
  const { row, click, key, input, names, find, nodes } = await hierarchyEditor(await sceneMain());
  await click(await row("camera"));
  await key("F2");
  await input({ kind: "text", text: "eye" });
  await click(await find("textbox", "Filter entities"));
  expect(await names()).toEqual(["eye", "room", "left"]);
  expect((await find("textbox", "Filter entities")).states).toContain("focused");

  await click(await row("eye"));
  await key("F2");
  await key("Backspace");
  await click(await find("textbox", "Filter entities"));
  expect(await names()).toEqual(["eye", "room", "left"]);
  expect((await nodes()).some((n) => n.role === "textbox" && n.name === "Scene Id")).toBe(false);
});

test("a rename whose row scrolls out of view keeps its text and goes on when it is back", async () => {
  const main = await sceneMain((app) => {
    for (let i = 0; i < 80; i++) app.world.spawn([SceneId, `e${i}`], [Transform, {}]);
  });
  const { row, click, key, input, find, nodes, tree, names } = await hierarchyEditor(main);
  await click(await row("camera"));
  await key("F2");
  await input({ kind: "text", text: "eye" });
  const list = tree.findKey("hierarchy-tree");
  const at = { x: (list?.x ?? 0) + 40, y: (list?.y ?? 0) + 60 };
  await input({ kind: "wheel", ...at, dy: -60.5 });
  expect((await nodes()).some((n) => n.name === "Scene Id")).toBe(false);
  await input({ kind: "wheel", ...at, dy: 60.5 });
  expect((await find("textbox", "Scene Id")).states).toContain("focused");
  await key("Enter");
  expect(await names()).toContain("eye");
});

test("a rename ends with its Entity: one made again under its name is not being renamed", async () => {
  const main = await sceneMain();
  const { row, click, key, input, nodes, settle, run } = await hierarchyEditor(main);
  const client = createInspectionClient(serveInspection(main));
  await click(await row("camera"));
  await key("F2");
  await input({ kind: "text", text: "eye" });
  await client.call("world.apply", { ops: [{ op: "despawn", entity: "camera" }] });
  await settle();
  await client.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "camera", components: { "icicle.Transform": {} } }],
  });
  await settle();
  await run("selection.set", { entities: ["camera"] });
  await settle();
  expect((await row("camera")).states).toContain("selected");
  expect((await nodes()).some((n) => n.role === "textbox" && n.name === "Scene Id")).toBe(false);
});

test("renaming an Entity the filter leaves out clears the filter", async () => {
  const { row, click, key, names, find, run, settle } = await hierarchyEditor(await sceneMain());
  await click(await row("camera"));
  await run("hierarchy.filter", { text: "room" });
  await settle();
  expect(await names()).toEqual(["room"]);
  await key("F2");
  expect((await find("textbox", "Scene Id")).states).toContain("focused");
});

test("Ctrl+D duplicates the selected Entities with their subtrees and selects the copies; Delete despawns them; each undoes in one step", async () => {
  const main = await sceneMain();
  const { row, click, key, names, selection, run, input } = await hierarchyEditor(main);
  await click(await row("room"));
  await click(await row("camera"), CTRL);
  await key("d", CTRL);
  expect(await names()).toEqual(["camera", "camera-1", "room", "room-1", "left"]);
  expect((await selection()).entities).toEqual(["camera-1", "room-1"]);
  const mainClient = createInspectionClient(serveInspection(main));
  const lamp = await mainClient.call("world.get_components", { entity: "lamp-1", components: [] });
  expect(lamp.sceneId).toBe("lamp-1");

  await key("Delete");
  expect(await names()).toEqual(["camera", "room", "left"]);
  expect((await selection()).entities).toEqual([]);
  await run("edit.undo");
  await input();
  expect(await names()).toEqual(["camera", "camera-1", "room", "room-1", "left"]);
  await run("edit.undo");
  await input();
  expect(await names()).toEqual(["camera", "room", "left"]);
});

test("Create Child spawns an Entity under the Active one, opens it and selects the child", async () => {
  const { row, click, run, names, selection, input, tree } = await hierarchyEditor(
    await sceneMain(),
  );
  await click(await row("camera"));
  await run("entity.create-child");
  await input();
  const [child] = (await selection()).entities;
  expect(await names()).toEqual(["camera", child, "room", "left"]);
  const indent = async (name: string) => tree.findLayout(`${(await row(name)).id}/body/kind`)?.x;
  expect((await indent(child as string)) ?? 0).toBe(((await indent("camera")) ?? 0) + 12);
});

test("an Entity without a Scene Id, selected by its Entity Id, takes a child and a name as any other", async () => {
  const main = await sceneMain((app) => void app.world.spawn([Transform, {}]));
  const { row, click, key, run, names, selection, input } = await hierarchyEditor(main);
  await click(await row("Entity 6"));
  await run("entity.create-child");
  await input();
  const [child] = (await selection()).entities;
  expect(await names()).toEqual(["camera", "room", "left", "Entity 6", child]);

  await click(await row("Entity 6"));
  await key("F2");
  await input({ kind: "text", text: "pedestal" });
  await key("Enter");
  expect(await names()).toEqual(["camera", "room", "left", "pedestal", child]);
  expect((await selection()).entities).toEqual(["pedestal"]);
  await run("edit.undo");
  await input();
  expect(await names()).toContain("Entity 6");
});

test("a copy of an Entity without a Scene Id is selected by its Entity Id", async () => {
  const main = await sceneMain((app) => void app.world.spawn([Transform, {}]));
  const { row, click, key, names, selection } = await hierarchyEditor(main);
  await click(await row("Entity 6"));
  await key("d", CTRL);
  const copy = (await names()).find((n) => n?.startsWith("Entity ") && n !== "Entity 6");
  expect((await selection()).entities).toEqual([copy?.replace("Entity ", "#")]);
});

test("Entities without a Scene Id move, in Hierarchy order, under one without", async () => {
  const main = await sceneMain((app) => {
    for (let i = 0; i < 3; i++) app.world.spawn([Transform, {}]);
  });
  const { run, names, input } = await hierarchyEditor(main);
  await run("selection.set", { entities: ["#7", "#6", "camera"] });
  await run("entity.move-to", { parent: "#8" });
  await input();
  await run("selection.set", { entities: ["#7"] });
  await input();
  expect(await names()).toEqual(["room", "left", "Entity 8", "camera", "Entity 6", "Entity 7"]);
});

test("the eye of a hovered or selected row hides its Entity and every one below it from the Viewport, and shows them again", async () => {
  const main = await sceneMain();
  const { row, click, find, of, input, nodes, run } = await hierarchyEditor(main);
  const eyes = async () => (await nodes()).filter((n) => n.name === "Hide in Viewport");
  expect(await eyes()).toEqual([]);
  const room = await row("room");
  await input({ kind: "pointer", phase: "move", x: room.rect.x + 40, y: room.rect.y + 12 });
  expect(await eyes()).toHaveLength(1);
  const eye = await find("button", "Hide in Viewport");
  expect(eye.tooltip?.title).toBe("Hide in Viewport");
  await click(eye);
  const mainClient = createInspectionClient(serveInspection(main));
  const entity = async (id: string) =>
    (await mainClient.call("world.get_components", { entity: id, components: [] })).entity;
  const hidden = await Promise.all(["room", "floor", "wall", "lamp"].map(entity));
  expect(of("render.set_hidden").at(-1)).toEqual({ entities: hidden });
  expect((await find("button", "Hide in Viewport")).states).toContain("checked");
  await run("hierarchy.toggle-hidden", { entities: ["room"] });
  await input();
  expect(of("render.set_hidden").at(-1)).toEqual({ entities: [] });
  await click(await row("camera"));
  expect(await eyes()).toHaveLength(1);
});

test("a right-click on a row selects it and opens its menu; on the blank below the rows, the Create menu", async () => {
  const { row, input, nodes, selection } = await hierarchyEditor(await sceneMain());
  const room = await row("room");
  const at = { x: room.rect.x + 60, y: room.rect.y + 12 };
  await input(
    { kind: "pointer", phase: "down", ...at, button: 2 },
    { kind: "pointer", phase: "up", ...at, button: 2, buttons: 0 },
  );
  expect((await selection()).entities).toEqual(["room"]);
  const items = (await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items).toEqual([
    "Create",
    "Rename…",
    "Duplicate",
    "Delete",
    ...["Copy", "Paste", "Paste as Child"],
    ...["Move To…", "Unparent"],
    ...["Hide in Viewport", "Frame Selection"],
    "Copy Scene ID",
  ]);
});

test("Shift+F10 in the Hierarchy opens its menu with the first item highlighted", async () => {
  const { click, row, input, nodes } = await hierarchyEditor(await sceneMain());
  await click(await row("room"));
  await input({ kind: "key", key: "F10", code: "F10", modifiers: 1 });
  const items = (await nodes()).filter((n) => n.role === "menuitem");
  expect(items[0]?.name).toBe("Create");
  expect(items[0]?.states).toContain("focused");
});

test("Enter on a row and a double-click frame the Selection in the Viewport", async () => {
  const { row, click, key, of, agent } = await hierarchyEditor(await sceneMain());
  // No Gizmo, whose Center pivot reads render.bounds too.
  await agent.call("editor.run_command", { id: "tool.select" });
  await click(await row("camera"));
  await key("Enter");
  expect(of("render.bounds")).toEqual([{ entities: ["camera"] }]);
  await click(await row("room"));
  await click(await row("room"));
  expect(of("render.bounds").at(-1)).toEqual({ entities: ["room"] });
});

/** Presses on `from`, moves past the drag threshold, then to `to`. */
const dragTo = (from: { x: number; y: number }, to: { x: number; y: number }) => [
  { kind: "pointer", phase: "down", ...from },
  { kind: "pointer", phase: "move", x: from.x, y: from.y + 6, buttons: 1 },
  { kind: "pointer", phase: "move", ...to, buttons: 1 },
];

test("dragging a row to the top quarter of another draws the insertion line at its depth and drops it before that row, in one undoable step", async () => {
  const { row, names, input, tree, run, of } = await hierarchyEditor(await sceneMain());
  const camera = await row("camera");
  const left = await row("left");
  const to = { x: left.rect.x + 40, y: left.rect.y + 3 };
  await input(...dragTo({ x: camera.rect.x + 40, y: camera.rect.y + 12 }, to));
  const line = tree.findKey("insertion-line");
  expect(line && [line.x, line.y + line.height / 2, line.x + line.width]).toEqual([
    left.rect.x + 4 + 8,
    left.rect.y,
    left.rect.x + left.rect.width - 4,
  ]);
  await input({ kind: "pointer", phase: "up", ...to, buttons: 0 });
  expect(tree.findKey("insertion-line")).toBeUndefined();
  expect(await names()).toEqual(["room", "camera", "left"]);
  expect(of("world.apply").at(-1)).toEqual({
    ops: [
      { op: "reparent", entity: "camera", parent: null, before: "left", keepWorldTransform: true },
    ],
  });
  await run("edit.undo");
  await input();
  expect(await names()).toEqual(["camera", "room", "left"]);
});

test("a row dropped with Ctrl held drops a copy there, selected, in one undoable step, and leaves the row where it was", async () => {
  const { row, names, input, run, selection } = await hierarchyEditor(await sceneMain());
  const camera = await row("camera");
  const left = await row("left");
  const to = { x: left.rect.x + 40, y: left.rect.y + 3 };
  await input(...dragTo({ x: camera.rect.x + 40, y: camera.rect.y + 12 }, to));
  await input({ kind: "key", key: "Control", code: "ControlLeft" });
  await input({ kind: "pointer", phase: "up", ...to, buttons: 0, modifiers: CTRL });
  await input({ kind: "key", key: "Control", code: "ControlLeft", phase: "up" });
  expect(await names()).toEqual(["camera", "room", "camera-1", "left"]);
  expect((await selection()).entities).toEqual(["camera-1"]);
  await run("edit.undo");
  await input();
  expect(await names()).toEqual(["camera", "room", "left"]);
});

test("a row dragged onto the middle of another becomes its last child, and a closed row it rests on for 600 ms opens", async () => {
  const { row, names, input, editor, settle, tree } = await hierarchyEditor(await sceneMain());
  const camera = await row("camera");
  const room = await row("room");
  const to = { x: room.rect.x + 40, y: room.rect.y + 12 };
  await input(...dragTo({ x: camera.rect.x + 40, y: camera.rect.y + 12 }, to));
  expect(tree.findNode(`${room.id}/body`)?.style).toMatchObject({
    background: glacier.color.accent.muted,
    border: { color: glacier.color.accent.base },
  });
  expect(await names()).toEqual(["camera", "room", "left"]);
  for (let i = 0; i < 40; i++) editor.step(1 / 60);
  await settle();
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "left"]);
  await input({ kind: "pointer", phase: "up", ...to, buttons: 0 });
  expect(await names()).toEqual(["room", "floor", "wall", "camera", "left"]);
});

test("nothing drops into a Scene Instance, and the blank below the rows moves to the end of the roots", async () => {
  const { row, names, input, nodes, of } = await hierarchyEditor(await sceneMain());
  const camera = await row("camera");
  const left = await row("left");
  const from = { x: camera.rect.x + 40, y: camera.rect.y + 12 };
  const into = { x: left.rect.x + 40, y: left.rect.y + 12 };
  await input(...dragTo(from, into), { kind: "pointer", phase: "up", ...into, buttons: 0 });
  expect(of("world.apply")).toEqual([]);
  const list = (await nodes()).find((n) => n.role === "tree") as EditorUiNode;
  const blank = { x: list.rect.x + 40, y: list.rect.y + list.rect.height - 40 };
  const camera2 = await row("camera");
  await input(...dragTo({ x: camera2.rect.x + 40, y: camera2.rect.y + 12 }, blank), {
    kind: "pointer",
    phase: "up",
    ...blank,
    buttons: 0,
  });
  expect(await names()).toEqual(["room", "left", "camera"]);
});

test("a row stays open and hidden through a rename, its undo and its redo", async () => {
  const main = await sceneMain();
  const { input, run, names, of } = await hierarchyEditor(main);
  const client = createInspectionClient(serveInspection(main));
  const hidden = async () => {
    const { entities } = of("render.set_hidden").at(-1) as { entities: number[] };
    const read = entities.map((entity) =>
      client.call("world.get_components", { entity, components: [] }),
    );
    return (await Promise.all(read)).map((e) => e.sceneId);
  };
  await run("selection.set", { entities: ["floor"] });
  await run("hierarchy.toggle-hidden", { entities: ["room"] });
  await input();
  for (const [step, name] of [
    [() => run("entity.rename", { entity: "room", name: "hall" }), "hall"],
    [() => run("edit.undo"), "room"],
    [() => run("edit.redo"), "hall"],
  ] as const) {
    await step();
    await input();
    expect(await names()).toEqual(["camera", name, "floor", "wall", "left"]);
    expect(await hidden()).toEqual([name, "floor", "wall", "lamp"]);
  }
});

test("a row stays open through a rename by another client, and the Project keeps it under its new name", async () => {
  const main = await sceneMain();
  const expanded = memoryFile('expanded = ["room"]');
  const { input, names } = await hierarchyEditor(main, { expanded });
  expect(await names()).toEqual(["camera", "room", "floor", "wall", "left"]);
  await createInspectionClient(serveInspection(main)).call("world.apply", {
    ops: [{ op: "insert", entity: "room", components: { "icicle.SceneId": "hall" } }],
  });
  await input();
  expect(await names()).toEqual(["camera", "hall", "floor", "wall", "left"]);
  expect(expanded.text).toContain('"hall"');
  expect(expanded.text).not.toContain("room");
});
