import {
  type AnyComponent,
  type App,
  AssetKindKind,
  AssetSourceKind,
  asset,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineComponent,
  defineImporter,
  definePlugin,
  ImporterKind,
  InputModifier,
  InspectionPlugin,
  type JsonValue,
  memoryAssetSource,
  type Optional,
  schema,
  serveInspection,
  TransformPlugin,
  tomlText,
} from "@icicle-engine/core";
import {
  builtinTheme,
  linearColor,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { encode } from "fast-png";
import { afterEach, expect, test } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "../editor-plugin.ts";
import { projectEditor } from "../project-editor.fixture.ts";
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

const glacier = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});

const scene = tomlText({ format: "icicle.scene@1", entities: [{ id: "Crate" }] });

/** The files of `main`'s Project, by Asset Path. */
const FILES: Readonly<Record<string, string>> = {
  "materials/chrome.material": "rough = 0.1\n",
  "materials/red_wall.material": "rough = 0.9\n",
  "models/hero.glb": "glb",
  "models/hero.glb.import": "",
  "scenes/main.scene": scene,
  "notes.txt": "hi",
};

/** `main` with a Material kind and a model Importer, editing `files`. */
async function projectMain(
  files: Readonly<Record<string, string>> = FILES,
  register: readonly AnyComponent[] = [],
): Promise<App> {
  const game = definePlugin({
    name: "icicle.testproject",
    register,
    build(app) {
      app
        .add(
          AssetKindKind,
          defineAssetKind({
            id: "icicle.material",
            extensions: [".material"],
            look: { label: "Material", icon: "material", hue: "material" },
            decode: (bytes) => new TextDecoder().decode(bytes),
            author: (json) => new TextEncoder().encode(tomlText(json as never)),
          }),
        )
        .add(
          ImporterKind,
          defineImporter({
            id: "icicle.gltf",
            version: 1,
            extensions: [".glb"],
            produces: ["icicle.mesh", "icicle.scene"],
            look: { label: "Model", icon: "model", hue: "mesh" },
            settings: schema.object({}),
            defaults: {},
            import: async () => ({}),
          }),
        )
        .add(
          ImporterKind,
          defineImporter({
            id: "icicle.image",
            version: 1,
            extensions: [".png", ".jpg"],
            produces: ["icicle.texture"],
            settings: schema.object({}),
            defaults: {},
            import: async () => ({}),
          }),
        )
        .add(
          AssetKindKind,
          defineAssetKind({
            id: "icicle.texture",
            look: { label: "Texture", icon: "texture", hue: "texture" },
            decode: (bytes) => bytes,
          }),
        )
        .add(
          AssetKindKind,
          defineAssetKind({
            id: "icicle.lootTable",
            extensions: [".loot"],
            decode: (bytes) => bytes,
          }),
        )
        .add(AssetSourceKind, memoryAssetSource("icicle.testfiles", files));
    },
  });
  return started(createApp({ plugins: [InspectionPlugin, TransformPlugin, game], mode: "edit" }));
}

/**
 * An Editor App in a 1600 x 900 window editing `main`, with every method it called; `answers`
 * stands in for the Host and the renderer, and other `render.*` calls answer nothing.
 */
async function assetsEditor(
  main: App,
  answers: Record<string, (params: never) => unknown> = {},
  options: Omit<EditorPluginOptions, "connect"> = {},
) {
  const toMain = serveInspection(main);
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          connect: () => async (message, signal) => {
            const { id, method, params = {} } = JSON.parse(message);
            calls.push({ method, params });
            const answer = answers[method];
            if (answer) {
              return JSON.stringify({ jsonrpc: "2.0", id, result: await answer(params as never) });
            }
            if (!method.startsWith("render.")) return toMain(message, signal);
            return JSON.stringify({ jsonrpc: "2.0", id, result: null });
          },
          ...options,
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
    for (let i = 0; i < 6; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  const run = async (id: string, args?: JsonValue) => {
    const outcome = await agent.call("editor.run_command", {
      id,
      ...(args !== undefined && { args }),
    });
    await settle();
    return outcome;
  };
  await settle();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  /** The tiles or rows the Assets Panel shows. */
  const items = async () =>
    (await nodes()).filter((n) => n.role === "gridcell" || n.role === "listitem");
  const names = async () => (await items()).map((n) => n.name);
  const item = async (name: string) => {
    const found = (await items()).find((n) => n.name === name);
    if (!found) throw new Error(`No asset "${name}" in the Assets Panel.`);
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
  const at = ({ rect }: EditorUiNode) => ({
    x: rect.x + rect.width / 2,
    y: rect.y + rect.height / 2,
  });
  const click = (node: EditorUiNode, modifiers = 0, clicks = 1) => {
    const p = { ...at(node), modifiers };
    const one = [
      { kind: "pointer", phase: "down", ...p },
      { kind: "pointer", phase: "up", ...p, buttons: 0 },
    ];
    return input(...Array.from({ length: clicks }, () => one).flat());
  };
  const key = (key: string, modifiers = 0) =>
    input({ kind: "key", key, code: key.length > 1 ? key : `Key${key.toUpperCase()}`, modifiers });
  const state = () => agent.call("editor.state");
  const of = (method: string) => calls.filter((m) => m.method === method).map((m) => m.params);
  const files = async () =>
    (await createInspectionClient(serveInspection(main)).call("asset.list", {})).files.map(
      (f) => f.path,
    );
  return {
    editor,
    agent,
    tree,
    settle,
    run,
    nodes,
    items,
    names,
    item,
    find,
    input,
    click,
    key,
    state,
    of,
    files,
  };
}

test("the Assets Panel shows the Project's folders, then its files, as tiles of a name without its ending over a type, with the type's icon and stripe", async () => {
  const { names, item, tree } = await assetsEditor(await projectMain());
  await expect.poll(names).toEqual(["materials", "models", "scenes", "notes, File"]);
  const folder = await item("models");
  expect(tree.findNode(`${folder.id}/thumb/icon`)?.icon?.name).toBe("folder");
  const notes = await item("notes, File");
  expect(tree.findNode(`${notes.id}/thumb/icon`)?.icon?.name).toBe("file");
  expect(tree.findNode(`${notes.id}/thumb/stripe`)?.style?.background).toEqual(
    glacier.color.assetType.other,
  );
  expect(tree.findNode(`${notes.id}/thumb/stripe`)?.style?.height).toBe(3);
  expect(notes.rect.width).toBe(88);
  expect(tree.findNode(`${notes.id}/label/name`)?.text?.content).toBe("notes");
  expect(tree.findNode(`${notes.id}/label/type`)?.text?.content).toBe("File");
  expect(tree.findNode(`${folder.id}/thumb/stripe`)).toBeUndefined();
  expect(tree.findNode(`${folder.id}/label/type`)).toBeUndefined();
  expect(tree.findNode(folder.id)?.tooltip).toBeUndefined();
  expect(tree.findNode(notes.id)?.tooltip).toEqual({
    title: "notes",
    description: "File",
    data: ["notes.txt"],
  });
});

test("a Plugin's type shows by its own name, an engine's in the Editor's language", async () => {
  const { names, item, tree, run } = await assetsEditor(
    await projectMain({
      "chrome.material": "",
      "gold.loot": "",
      "icon.jpg": "",
      "icon.png": "",
    }),
  );
  await expect
    .poll(names)
    .toEqual(["chrome, Material", "gold, Loot Table", "icon.jpg, Texture", "icon.png, Texture"]);
  const gold = await item("gold, Loot Table");
  expect(tree.findNode(`${gold.id}/label/type`)?.text).toMatchObject({
    content: "Loot Table",
    verbatim: true,
  });
  await run("view.language", { language: "zh-CN" });
  expect(await names()).toEqual([
    "chrome，材质",
    "gold，Loot Table",
    "icon.jpg，纹理",
    "icon.png，纹理",
  ]);
});

test("the type chips show the types under the folder, narrow to those pressed and go with the folder", async () => {
  const { names, nodes, find, click, run, key } = await assetsEditor(
    await projectMain({ ...FILES, "a.png": "" }),
  );
  const chips = async () =>
    (await nodes()).filter((n) => n.id.includes("/types/") && n.role === "button");
  await expect
    .poll(async () => (await chips()).map((n) => n.name))
    .toEqual(["File", "Material", "Model", "Scene", "Texture"]);
  await click(await find("button", "Material"));
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  expect((await find("button", "Material")).states).toContain("checked");
  await click(await find("button", "Model"));
  expect(await names()).toEqual(["chrome, Material", "hero, Model", "red_wall, Material"]);
  await click(await find("button", "Material"));
  expect(await names()).toEqual(["hero, Model"]);
  // Esc in the filter box clears the chips too, and opening a folder does.
  await run("assets.filter");
  await key("Escape");
  expect(await names()).toContain("notes, File");
  await run("assets.filter", { types: ["icicle.scene"] });
  expect(await names()).toEqual(["main, Scene"]);
  await run("assets.open", { path: "materials" });
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  // A folder of one type has nothing to narrow.
  expect(await chips()).toEqual([]);
});

test("the Sort By commands order the files by name or by type, which the Project keeps", async () => {
  let stored: Optional<string>;
  const store = {
    read: async () => stored,
    write: async (text: string) => {
      stored = text;
    },
  };
  const { names, run, find, click, agent } = await assetsEditor(
    await projectMain({ "a.scene": scene, "b.material": "", "c.txt": "" }),
    {},
    { assets: store },
  );
  await expect.poll(names).toEqual(["a, Scene", "b, Material", "c, File"]);
  await run("assets.sort-type");
  expect(await names()).toEqual(["c, File", "b, Material", "a, Scene"]);
  await expect.poll(() => stored).toContain('sort = "type"');
  // In the list view the columns' headers do.
  await run("assets.toggle-view");
  await click(await find("button", "Sort by Name"));
  expect(await names()).toEqual(["a, Scene", "b, Material", "c, File"]);
  const commands = await agent.call("editor.commands", {});
  expect(commands.filter((c) => c.id.startsWith("assets.sort-")).map((c) => c.checked)).toEqual([
    true,
    false,
  ]);
});

test("the mouse's side buttons over the Assets Panel go back and forward, whatever they are pressed on", async () => {
  const { names, item, find, input, run, tree } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("materials");
  const press = ({ rect }: EditorUiNode, button: number, bit: number) => {
    const p = { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, button };
    return input(
      { kind: "pointer", phase: "down", ...p, buttons: bit },
      { kind: "pointer", phase: "up", ...p, buttons: 0 },
    );
  };
  await run("assets.open", { path: "materials" });
  await press(await item("chrome, Material"), 3, 8);
  expect(await names()).toContain("notes, File");
  await press(await find("button", "Assets"), 4, 16);
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  const chrome = await item("chrome, Material");
  expect(tree.findNode(chrome.id)?.style?.background).toBeUndefined();
  // The breadcrumb's root is no click of its own.
  await press(await find("button", "Assets"), 4, 16);
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  await press(await find("tab", "Console"), 3, 8);
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
});

test("a double click opens a folder, the breadcrumb goes back up, and Backspace, Back and Forward move between folders", async () => {
  const { names, item, click, find, key, run } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("materials");
  await click(await item("materials"), 0, 2);
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  expect((await find("button", "materials")).rect.y).toBeLessThan(
    (await item("chrome, Material")).rect.y,
  );
  await click(await find("button", "Assets"));
  expect(await names()).toEqual(["materials", "models", "scenes", "notes, File"]);
  await run("assets.back");
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
  await run("assets.forward");
  expect(await names()).toContain("notes, File");
  await run("assets.open", { path: "models" });
  expect(await names()).toEqual(["hero, Model"]);
  await click(await item("hero, Model"));
  await key("Backspace");
  expect(await names()).toContain("notes, File");
  await expect(run("assets.parent-folder")).rejects.toThrow("Available inside a folder");
});

test("another folder keeps the keys: its first item takes the focus, an empty folder does itself, and going up focuses the folder left", async () => {
  const { item, click, key, run, state, names, nodes } = await assetsEditor(await projectMain());
  await run("assets.new-folder", { name: "empty" });
  const focused = async () => {
    const { focus } = await state();
    return [focus.panel, (await nodes()).find((n) => n.states.includes("focused"))?.name];
  };
  await click(await item("materials"), 0, 2);
  expect(await focused()).toEqual(["assets", "chrome, Material"]);
  await key("ArrowRight");
  expect(await focused()).toEqual(["assets", "red_wall, Material"]);
  await key("Backspace");
  expect(await focused()).toEqual(["assets", "materials"]);

  await click(await item("empty"), 0, 2);
  expect(await names()).toEqual([]);
  expect(await focused()).toEqual(["assets", "Assets"]);
  await key("Backspace");
  expect(await focused()).toEqual(["assets", "empty"]);
});

test("the filter finds files by name anywhere below the folder, and t: by kind", async () => {
  const { names, find, click, input, run, nodes } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("materials");
  await click(await find("textbox", "Filter assets"));
  await input({ kind: "text", text: "WALL" });
  expect(await names()).toEqual(["red_wall, Material"]);
  await run("assets.filter", { text: "t:model" });
  expect(await names()).toEqual(["hero, Model"]);
  await run("assets.filter", { text: "t:scene" });
  expect(await names()).toEqual(["main, Scene"]);
  await run("assets.filter", { text: "nothing-like-it" });
  expect(await names()).toEqual([]);
  expect((await nodes()).some((n) => n.name === "No assets match the filter.")).toBe(true);
});

test("clicks select assets as in any list, arrow keys move in the grid, and editor.state tells the Asset Selection", async () => {
  const { names, item, click, key, state, tree, run } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("materials");
  await click(await item("models"));
  expect((await state()).assetSelection).toEqual(["models"]);
  await click(await item("notes, File"), CTRL);
  expect((await state()).assetSelection).toEqual(["models", "notes.txt"]);
  await click(await item("materials"), SHIFT);
  expect((await state()).assetSelection).toEqual(["notes.txt", "scenes", "models", "materials"]);
  const tile = await item("materials");
  expect(tile.states).toContain("selected");
  expect(tree.findNode(tile.id)?.style?.background).toEqual(glacier.color.selection.focused);
  await key("ArrowRight");
  expect((await state()).assetSelection).toEqual(["models"]);
  await run("assets.select", { paths: ["scenes/main.scene"] });
  expect((await state()).assetSelection).toEqual(["scenes/main.scene"]);
});

test("the view button shows the folder as rows of stripe, icon, name and type, and back as tiles", async () => {
  const { names, items, find, click, run, tree } = await assetsEditor(await projectMain());
  await run("assets.open", { path: "models" });
  await click(await find("button", "Toggle Grid and List"));
  const [row] = await items();
  expect(row).toMatchObject({ role: "listitem", name: "hero, Model", rect: { height: 24 } });
  expect(tree.findNode(`${row?.id}/icon`)?.icon?.name).toBe("model");
  expect(tree.findNode(`${row?.id}/name`)?.text?.content).toBe("hero");
  expect(tree.findNode(`${row?.id}/type`)?.text?.content).toBe("Model");
  expect(tree.findNode(`${row?.id}/stripe`)?.style).toMatchObject({
    width: 3,
    background: glacier.color.assetType.mesh,
  });
  await click(await find("button", "Toggle Grid and List"));
  expect((await items()).map((n) => n.role)).toEqual(["gridcell"]);
  expect(await names()).toEqual(["hero, Model"]);
});

test("F2 renames an asset without its ending in its tile through asset.move; an agent renames by args", async () => {
  const { names, item, click, key, input, files, run, state, find, tree } = await assetsEditor(
    await projectMain(),
  );
  await run("assets.open", { path: "materials" });
  await click(await item("chrome, Material"));
  await key("F2");
  const box = await find("textbox", "File name");
  expect(tree.findNode(box.id)?.textInput?.value).toBe("chrome");
  await input({ kind: "key", key: "a", code: "KeyA", modifiers: CTRL });
  await input({ kind: "text", text: "steel" }, { kind: "key", key: "Enter" });
  await expect.poll(names).toEqual(["red_wall, Material", "steel, Material"]);
  expect(await files()).toContain("materials/steel.material");
  expect((await state()).assetSelection).toEqual(["materials/steel.material"]);
  await run("assets.rename", {
    path: "materials/red_wall.material",
    name: "brick",
  });
  expect(await names()).toEqual(["brick, Material", "steel, Material"]);
  // The ending repeated is no part of the name.
  await run("assets.rename", {
    path: "materials/brick.material",
    name: "clay.material",
  });
  expect(await files()).toContain("materials/clay.material");
});

test("a rename is undone and redone, and a renamed folder takes the folders made in it along", async () => {
  const { names, files, run, state, agent } = await assetsEditor(await projectMain());
  await run("assets.rename", { path: "notes.txt", name: "todo" });
  expect((await state()).undo.undoLabel).toBe("Rename");
  await run("edit.undo");
  expect(await files()).toContain("notes.txt");
  expect(await files()).not.toContain("todo.txt");
  await run("edit.redo");
  expect(await files()).toContain("todo.txt");

  await run("assets.open", { path: "materials" });
  await run("assets.new-folder", { name: "stone" });
  await run("assets.rename", { path: "materials", name: "surfaces" });
  await run("assets.open", { path: "surfaces" });
  expect(await names()).toEqual(["stone", "chrome, Material", "red_wall, Material"]);
  await run("edit.undo");
  await run("assets.open", { path: "materials" });
  expect(await names()).toEqual(["stone", "chrome, Material", "red_wall, Material"]);

  await run("assets.select", { paths: [] });
  await expect(
    agent.call("editor.run_command", { id: "assets.rename", interactive: true }),
  ).rejects.toMatchObject({ kind: "editor.command_disabled" });
});

test("after a rename the focus is on the tile: Enter on the renamed one, Esc on the one kept; leaving the field commits", async () => {
  const { names, item, click, key, input, run, find, state } = await assetsEditor(
    await projectMain(),
  );
  await run("assets.open", { path: "materials" });
  await click(await item("chrome, Material"));
  await key("F2");
  await input({ kind: "text", text: "steel" }, { kind: "key", key: "Enter" });
  await expect.poll(names).toEqual(["red_wall, Material", "steel, Material"]);
  expect((await item("steel, Material")).states).toContain("focused");

  await key("F2");
  await input({ kind: "text", text: "never" }, { kind: "key", key: "Escape" });
  expect((await item("steel, Material")).states).toContain("focused");
  expect((await state()).focus.panel).toBe("assets");

  await key("F2");
  await input({ kind: "text", text: "iron" });
  await click(await find("textbox", "Filter assets"));
  await expect.poll(names).toEqual(["iron, Material", "red_wall, Material"]);
  expect((await find("textbox", "Filter assets")).states).toContain("focused");
});

test("New Folder scrolls to its tile and names it there, clearing a filter that hides it", async () => {
  const files = Object.fromEntries(
    Array.from({ length: 120 }, (_, i) => [`a${String(i).padStart(3, "0")}/x.txt`, "x"]),
  );
  const { names, find, input, key, nodes, item, state, run } = await assetsEditor(
    await projectMain(files),
  );
  await expect.poll(names).toContain("a000");
  await run("assets.new-folder");
  expect((await find("textbox", "File name")).states).toContain("focused");
  await input({ kind: "text", text: "zoo" }, { kind: "key", key: "Enter" });
  expect((await item("zoo")).states).toContain("focused");

  await input({ kind: "key", key: "f", code: "KeyF", modifiers: CTRL });
  await input({ kind: "text", text: "a00" });
  await run("assets.new-folder");
  expect((await find("textbox", "File name")).states).toContain("focused");
  expect((await state()).assetSelection).toEqual(["new-folder"]);
  await key("Escape");
  expect((await nodes()).some((n) => n.name === "File name")).toBe(false);
});

test("F2 on an asset of another folder shows that folder", async () => {
  const { run, key, find, click, item, names } = await assetsEditor(await projectMain());
  await run("assets.open", { path: "materials" });
  await click(await item("chrome, Material"));
  await run("assets.parent-folder");
  await run("panel.focus.assets");
  await key("F2");
  expect(await names()).toContain("red_wall, Material");
  expect((await find("textbox", "File name")).states).toContain("focused");
});

test("Esc in the filter box clears it and puts the focus on the items", async () => {
  const { names, run, input, key, state, find } = await assetsEditor(await projectMain());
  await run("assets.filter");
  await input({ kind: "text", text: "nothing-like-it" });
  expect(await names()).toEqual([]);
  await key("Escape");
  expect(await names()).toContain("notes, File");
  expect((await state()).focus.panel).toBe("assets");
  expect((await find("grid", "Assets")).states).toContain("focused");
});

test("Esc in the filter box of an empty folder focuses the folder, whose first item takes no focus from elsewhere", async () => {
  const { names, item, click, run, key, state, nodes } = await assetsEditor(await projectMain());
  await run("assets.new-folder", { name: "empty" });
  await click(await item("empty"), 0, 2);
  await run("assets.filter");
  await key("Escape");
  expect((await nodes()).find((n) => n.states.includes("focused"))?.name).toBe("Assets");
  await run("panel.focus.hierarchy");
  await run("assets.new-folder", { name: "inner" });
  expect(await names()).toEqual(["inner"]);
  expect((await state()).focus.panel).toBe("hierarchy");
});

test("a file renamed to a name the filter hides takes no focus as the filter shows it again", async () => {
  const { names, item, click, run, input, find, key } = await assetsEditor(
    await projectMain({ "notes.txt": "hi" }),
  );
  await run("assets.filter");
  await input({ kind: "text", text: "notes" });
  await click(await item("notes, File"));
  await run("assets.rename", { path: "notes.txt", name: "diary" });
  expect(await names()).toEqual([]);
  await run("assets.filter");
  await key("a", CTRL);
  await input({ kind: "text", text: "diary" });
  expect(await names()).toEqual(["diary, File"]);
  expect((await find("textbox", "Filter assets")).states).toContain("focused");
});

test("PageDown in the list moves a page of rows as tall as the Density makes them", async () => {
  const files = Object.fromEntries(
    Array.from({ length: 90 }, (_, i) => [`f${String(i).padStart(2, "0")}.txt`, "x"]),
  );
  const { names, item, click, key, run, state, tree } = await assetsEditor(
    await projectMain(files),
  );
  await expect.poll(names).toContain("f00, File");
  await run("assets.toggle-view");
  await run("view.density", { density: "compact" });
  const first = await item("f00, File");
  expect(first.rect.height).toBe(20);
  await click(first);
  await key("PageDown");
  const rows = Math.floor((tree.findKey("assets-items")?.height ?? 0) / 20) - 1;
  expect((await state()).assetSelection).toEqual([`f${String(rows).padStart(2, "0")}.txt`]);
});

test("Ctrl+D duplicates the selected files beside them under a free name, and selects the copies", async () => {
  const { names, item, click, key, files, state } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("notes, File");
  await click(await item("notes, File"));
  await key("d", CTRL);
  await expect.poll(names).toContain("notes-2, File");
  await key("d", CTRL);
  await expect.poll(names).toContain("notes-3, File");
  expect((await state()).assetSelection).toEqual(["notes-3.txt"]);
  expect(await files()).toEqual(
    expect.arrayContaining(["notes.txt", "notes-2.txt", "notes-3.txt"]),
  );
});

test("a copy of a file with a two-part ending is numbered before its whole ending", async () => {
  const { run, files } = await assetsEditor(await projectMain());
  await run("assets.select", { paths: ["materials/chrome.material"] });
  await run("assets.duplicate");
  await run("assets.duplicate");
  await run("assets.new-scene");
  await run("assets.new-scene");
  expect(await files()).toEqual(
    expect.arrayContaining([
      "materials/chrome-2.material",
      "materials/chrome-3.material",
      "new-scene.scene",
      "new-scene-2.scene",
    ]),
  );
});

test("Delete asks first, then deletes the selected files through asset.delete; an agent's run does not ask", async () => {
  const { names, item, click, key, files, state, agent, settle, run, nodes } = await assetsEditor(
    await projectMain(),
  );
  await run("assets.open", { path: "materials" });
  await click(await item("chrome, Material"));
  await key("Delete");
  expect((await state()).focus.popup).toBe("quick-pick");
  expect((await nodes()).map((n) => n.name)).toContain("Delete “chrome (Material)”?");
  await key("Escape");
  expect(await files()).toContain("materials/chrome.material");
  await key("Delete");
  await key("Enter");
  await expect.poll(names).toEqual(["red_wall, Material"]);
  expect(await files()).not.toContain("materials/chrome.material");
  expect((await state()).status).toBe("Deleted 1 asset");

  await agent.call("editor.run_command", {
    id: "assets.select",
    args: { paths: ["materials/red_wall.material"] },
  });
  await agent.call("editor.run_command", { id: "assets.delete" });
  await settle();
  expect(await files()).not.toContain("materials/red_wall.material");
});

test("New Folder makes a folder the Panel keeps until a file goes in, and New Material writes one into the folder shown", async () => {
  const { names, run, files, state } = await assetsEditor(await projectMain());
  await run("assets.open", { path: "materials" });
  await run("assets.new-folder", { name: "metals" });
  expect(await names()).toEqual(["metals", "chrome, Material", "red_wall, Material"]);
  await run("assets.open", { path: "materials/metals" });
  expect(await names()).toEqual([]);
  const made = await run("assets.new-material");
  expect(made).toEqual({ result: { path: "materials/metals/new-material.material" } });
  expect(await names()).toEqual(["new-material, Material"]);
  expect(await files()).toContain("materials/metals/new-material.material");
  expect((await state()).assetSelection).toEqual(["materials/metals/new-material.material"]);
  await run("assets.new-scene");
  expect(await files()).toContain("materials/metals/new-scene.scene");
});

test("a tile drags its Asset out: a model as its Scene, which the Viewport places", async () => {
  const { item, run, input, editor, settle } = await assetsEditor(await projectMain());
  await run("assets.open", { path: "models" });
  const from = await item("hero, Model");
  const x = from.rect.x + from.rect.width / 2;
  const y = from.rect.y + from.rect.height / 2;
  await input(
    { kind: "pointer", phase: "down", x, y },
    { kind: "pointer", phase: "move", x: x + 10, y: y + 10, buttons: 1 },
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const drag = runtime.windowSurface("main")?.state.drag;
  expect(drag?.payload).toEqual({
    kind: "assets",
    data: { paths: ["models/hero.glb#scene"], kinds: ["icicle.scene"] },
    label: "hero",
  });
  await input({ kind: "pointer", phase: "cancel", x, y });
  await settle();
});

// A stand-in for the render package's MeshRenderer.
const MeshRenderer = defineComponent("icicle.MeshRenderer", {
  material: asset("icicle.material"),
});

test("a Material dragged onto an object in the Viewport outlines it, and the drop draws it with the Material in one undoable step", async () => {
  const main = await projectMain(FILES, [MeshRenderer]);
  const mainClient = createInspectionClient(serveInspection(main));
  const { results } = await mainClient.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "crate",
        components: { "icicle.Transform": {}, "icicle.MeshRenderer": {} },
      },
      { op: "spawn", sceneId: "empty", components: { "icicle.Transform": {} } },
    ],
  });
  const [crate, empty] = results.map((r) => r?.entity);
  let hit: unknown = { entity: crate, sceneId: "crate", point: [0, 0, 0] };
  const { item, run, input, nodes, of, state, editor } = await assetsEditor(main, {
    "render.pick": () => hit,
  });
  const material = async () =>
    (
      (await mainClient.call("world.get_components", { entity: "crate" })).components[
        "icicle.MeshRenderer"
      ] as { material: unknown }
    ).material;
  await run("assets.open", { path: "materials" });
  const from = await item("chrome, Material");
  const viewport = (await nodes()).find((n) => n.role === "image" && n.name === "Viewport");
  const { x, y, width, height } = viewport?.rect ?? { x: 0, y: 0, width: 0, height: 0 };
  const to = { x: x + width / 2, y: y + height / 2 };
  const start = { x: from.rect.x + from.rect.width / 2, y: from.rect.y + from.rect.height / 2 };
  await input(
    { kind: "pointer", phase: "down", ...start },
    { kind: "pointer", phase: "move", x: start.x + 10, y: start.y - 10, buttons: 1 },
    { kind: "pointer", phase: "move", ...to, buttons: 1 },
  );
  // The pick under a pointer at rest decides the drop, with no further move.
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  expect(runtime.windowSurface("main")?.state.drag?.targetId).not.toBeNull();
  const outline = () =>
    of("render.set_highlight")
      .filter((p) => p.layer === "drop")
      .at(-1);
  expect(outline()).toMatchObject({
    entities: [crate],
    color: [...linearColor(glacier.color.viewport.hover)],
  });
  await input({ kind: "pointer", phase: "up", ...to, buttons: 0 });
  await expect.poll(material).toBe("icicle.material:materials/chrome.material");
  expect((await state()).selection.entities).toEqual(["crate"]);
  expect(outline()?.entities).toEqual([]);
  await run("edit.undo");
  expect(await material()).not.toBe("icicle.material:materials/chrome.material");

  // Over an object with no MeshRenderer, a Material drops nowhere.
  hit = { entity: empty, sceneId: "empty", point: [0, 0, 0] };
  await input(
    { kind: "pointer", phase: "down", ...start },
    { kind: "pointer", phase: "move", x: start.x + 10, y: start.y - 10, buttons: 1 },
    { kind: "pointer", phase: "move", ...to, buttons: 1 },
  );
  await input({ kind: "pointer", phase: "move", x: to.x + 1, y: to.y, buttons: 1 });
  await input({ kind: "pointer", phase: "up", x: to.x + 1, y: to.y, buttons: 0 });
  expect(await material()).not.toBe("icicle.material:materials/chrome.material");
});

/** A robot whose Body its Scene draws with red_wall. */
const robot = tomlText({
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1, "icicle.MeshRenderer": 1 },
  entities: [
    {
      id: "Body",
      components: {
        "icicle.Transform": {},
        "icicle.MeshRenderer": { material: "icicle.material:materials/red_wall.material" },
      },
    },
  ],
});

test("a Material dragged onto part of a Scene Instance is refused with the reason, so the part keeps its Scene's Material through a reload", async () => {
  const main = await projectMain({ ...FILES, "scenes/robot.scene": robot }, [MeshRenderer]);
  const mainClient = createInspectionClient(serveInspection(main));
  await mainClient.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "robot",
        components: {
          "icicle.Transform": {},
          "icicle.SceneInstance": { scene: "icicle.scene:scenes/robot.scene" },
        },
      },
    ],
  });
  const body = async () => {
    for (let i = 0; i < 20; i++) {
      await main.assets.settled();
      main.step(0);
      const found = await mainClient
        .call("world.get_components", { entity: "robot/Body" })
        .catch(() => undefined);
      if (found) return found;
    }
    throw new Error("The robot's Body never spawned.");
  };
  const { entity } = await body();
  const material = async () =>
    ((await body()).components["icicle.MeshRenderer"] as { material: unknown }).material;
  const SCENE = "icicle.material:materials/red_wall.material";
  expect(await material()).toBe(SCENE);
  const { item, run, input, nodes, state, editor, agent } = await assetsEditor(main, {
    "render.pick": () => ({ entity, sceneId: "robot/Body", point: [0, 0, 0] }),
  });
  await run("assets.open", { path: "materials" });
  const from = await item("chrome, Material");
  const viewport = (await nodes()).find((n) => n.role === "image" && n.name === "Viewport");
  const { x, y, width, height } = viewport?.rect ?? { x: 0, y: 0, width: 0, height: 0 };
  const to = { x: x + width / 2, y: y + height / 2 };
  const start = { x: from.rect.x + from.rect.width / 2, y: from.rect.y + from.rect.height / 2 };
  await input(
    { kind: "pointer", phase: "down", ...start },
    { kind: "pointer", phase: "move", x: start.x + 10, y: start.y - 10, buttons: 1 },
    { kind: "pointer", phase: "move", ...to, buttons: 1 },
  );
  await input({ kind: "pointer", phase: "move", x: to.x + 1, y: to.y, buttons: 1 });
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  expect(runtime.windowSurface("main")?.state.drag?.targetId).toBeNull();
  expect((await state()).status).toBe(
    "Can't apply a material to part of a scene instance: its scene rebuilds it on reload.",
  );
  await input({ kind: "pointer", phase: "up", x: to.x + 1, y: to.y, buttons: 0 });
  expect(await material()).toBe(SCENE);
  await expect(
    agent.call("editor.run_command", {
      id: "assets.apply-material",
      args: { path: "materials/chrome.material", entity: "robot/Body" },
    }),
  ).rejects.toMatchObject({ message: expect.stringContaining("Scene Instance") });

  const { scene } = await mainClient.call("scene.save", {});
  await mainClient.call("scene.load", { scene: scene as never, mode: "replace" });
  expect(await material()).toBe(SCENE);
});

test("assets.apply-material draws an object with a Material, as a drop on it does, and turns down one without a MeshRenderer", async () => {
  const main = await projectMain(FILES, [MeshRenderer]);
  const mainClient = createInspectionClient(serveInspection(main));
  await mainClient.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "crate",
        components: { "icicle.Transform": {}, "icicle.MeshRenderer": {} },
      },
      { op: "spawn", sceneId: "empty", components: { "icicle.Transform": {} } },
    ],
  });
  const { agent } = await assetsEditor(main);
  await agent.call("editor.run_command", {
    id: "assets.apply-material",
    args: { path: "materials/chrome.material", entity: "crate" },
  });
  const { components } = await mainClient.call("world.get_components", { entity: "crate" });
  expect(components["icicle.MeshRenderer"]).toEqual({
    material: "icicle.material:materials/chrome.material",
  });
  await expect(
    agent.call("editor.run_command", {
      id: "assets.apply-material",
      args: { path: "materials/chrome.material", entity: "empty" },
    }),
  ).rejects.toMatchObject({ message: expect.stringContaining("MeshRenderer") });
  await expect(
    agent.call("editor.run_command", {
      id: "assets.apply-material",
      args: { path: "notes.txt", entity: "crate" },
    }),
  ).rejects.toMatchObject({ message: expect.stringContaining("Material") });
});

test("system files dropped on the Assets Panel import into the folder it shows", async () => {
  const imports: unknown[] = [];
  const { names, item, run, input } = await assetsEditor(await projectMain(), {
    "host.import_files": (params) => {
      imports.push(params);
      return { imported: [], failed: [] };
    },
  });
  await run("assets.open", { path: "materials" });
  const tile = await item("chrome, Material");
  await input({ kind: "drop", x: tile.rect.x + 200, y: tile.rect.y + 20, paths: ["/u/a.png"] });
  await expect.poll(() => imports).toEqual([{ paths: ["/u/a.png"], folder: "materials" }]);
  expect(await names()).toContain("chrome, Material");
});

test("a double click on a Scene opens it, asking first when the open one has changes", async () => {
  const { run, find, click, state, frames } = await projectEditor();
  await run("assets.open", { path: "assets/scenes" });
  await frames(4);
  await click(await find("gridcell", "other, Scene"), 2);
  await expect.poll(async () => (await state()).scene?.path).toBe("assets/scenes/other.scene");
  await run("entity.create-empty");
  await frames(4);
  await click(await find("gridcell", "main, Scene"), 2);
  expect((await state()).focus.popup).toBe("quick-pick");
  expect((await state()).scene?.path).toBe("assets/scenes/other.scene");
});

test("a tile shows its type's icon until the edited App has drawn its Thumbnail, asked for once, then as a badge on it", async () => {
  const pixels = new Uint8Array([255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 9, 9, 9, 255]);
  const base64 = btoa(String.fromCharCode(...encode({ width: 2, height: 2, data: pixels })));
  let answer: (value: unknown) => void = () => {};
  const { item, run, tree, settle, of } = await assetsEditor(await projectMain(), {
    "render.thumbnail": (params: { ref: string }) =>
      new Promise((resolve) => {
        answer = resolve;
      }).then(() => ({
        ref: params.ref,
        generation: 1,
        width: 2,
        height: 2,
        pixelHash: "beef",
        preview: { width: 2, height: 2, base64 },
      })),
  });
  await run("assets.open", { path: "materials" });
  const chrome = await item("chrome, Material");
  expect(tree.findNode(`${chrome.id}/thumb/icon`)?.icon?.name).toBe("material");
  expect(tree.findNode(`${chrome.id}/thumb/badge`)).toBeUndefined();
  await expect.poll(() => of("render.thumbnail").length).toBe(1);
  expect(of("asset.load")[0]).toEqual({ ref: "icicle.material:materials/chrome.material" });
  expect(of("render.thumbnail")[0]).toEqual({
    ref: "icicle.material:materials/chrome.material",
    size: 128,
    inline: "preview",
    file: false,
  });
  answer(undefined);
  await expect
    .poll(async () => {
      await settle();
      return tree.findNode(`${(await item("chrome, Material")).id}/thumb/image`)?.image?.source;
    })
    .toEqual({
      pixels: { width: 2, height: 2, data: pixels },
      cacheKey: "thumbnail:icicle.material:materials/chrome.material:beef",
    });
  const drawn = await item("chrome, Material");
  expect(tree.findNode(`${drawn.id}/thumb/badge/icon`)?.icon?.name).toBe("material");
  // Drawn once: a rebuild asks no more.
  await run("assets.open", { path: "" });
  await run("assets.open", { path: "materials" });
  expect(
    of("render.thumbnail").filter((p) => p.ref === "icicle.material:materials/chrome.material"),
  ).toHaveLength(1);
});

test("Go to Asset lists the Project's files by name and type and shows the one picked in its folder, selected", async () => {
  const { names, agent, input, settle, state, nodes } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("notes, File");
  await agent.call("editor.run_command", { id: "assets.quick-open", interactive: true });
  await settle();
  const options = (await nodes()).filter((n) => n.role === "listitem").map((n) => n.name);
  expect(options).toEqual([
    "chrome, Material",
    "red_wall, Material",
    "hero, Model",
    "notes, File",
    "main, Scene",
  ]);
  await input({ kind: "text", text: "red" }, { kind: "key", key: "Enter" });
  await expect
    .poll(async () => (await state()).assetSelection)
    .toEqual(["materials/red_wall.material"]);
  expect(await names()).toEqual(["chrome, Material", "red_wall, Material"]);
});

/** What rpc.discover answers for a Host that has the Host Methods `names`. */
const discover = (...names: string[]) => ({
  "rpc.discover": () => ({
    openrpc: "1.3.2",
    info: { title: "icicle", version: "0.0.0" },
    methods: names.map((name) => ({ name, params: [], result: { name: "result", schema: {} } })),
  }),
});

test("Reveal in File Manager shows the selected asset, else the folder shown, through host.reveal from the Project root; so does the Project's, and Open Themes Folder the user's Themes", async () => {
  const revealed: unknown[] = [];
  const { run, item, click, agent } = await assetsEditor(
    await projectMain(),
    {
      ...discover("host.reveal"),
      "host.reveal": (params) => {
        revealed.push(params);
        return null;
      },
    },
    { project: "/home/ada/game" },
  );
  await run("assets.open", { path: "materials" });
  await run("assets.reveal");
  await click(await item("chrome, Material"));
  await run("assets.reveal");
  await run("assets.reveal", { path: "notes.txt" });
  await agent.call("editor.run_command", { id: "project.reveal" });
  await agent.call("editor.run_command", { id: "view.open-themes-folder" });
  await expect
    .poll(() => revealed)
    .toEqual([
      { path: "materials" },
      { path: "materials/chrome.material" },
      { path: "notes.txt" },
      { path: "" },
      { path: "", root: "themes" },
    ]);
});

test("on a Host without a file manager or file dialog, Reveal and Import show disabled with the reason", async () => {
  const { agent, names } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("notes, File");
  const commands = await agent.call("editor.commands", {});
  const of = (id: string) => commands.find((c) => c.id === id);
  expect(of("assets.reveal")).toMatchObject({
    enabled: false,
    disabledReason: "Requires a host that can show files in a file manager",
  });
  expect(of("project.reveal")).toMatchObject({ enabled: false });
  expect(of("view.open-themes-folder")).toMatchObject({ enabled: false });
  expect(of("assets.import")).toMatchObject({
    enabled: false,
    disabledReason: "Requires a host with a file dialog",
  });
  await expect(agent.call("editor.run_command", { id: "assets.reveal" })).rejects.toMatchObject({
    kind: "editor.command_disabled",
  });
});

test("Import… asks the system's file dialog for files and imports them into the folder shown; an agent passes the paths", async () => {
  const picks: unknown[] = [];
  const imports: unknown[] = [];
  const { run, agent, settle } = await assetsEditor(await projectMain(), {
    ...discover("host.import_files", "host.pick_files"),
    "host.pick_files": (params) => {
      picks.push(params);
      return { paths: ["/u/a.png", "/u/b.png"] };
    },
    "host.import_files": (params) => {
      imports.push(params);
      return { imported: [], failed: [] };
    },
  });
  await run("assets.open", { path: "materials" });
  await agent.call("editor.run_command", { id: "assets.import", interactive: true });
  await settle();
  await run("assets.import", { paths: ["/u/c.png"] });
  expect(picks).toEqual([{ multiple: true }]);
  expect(imports).toEqual([
    { paths: ["/u/a.png", "/u/b.png"], folder: "materials" },
    { paths: ["/u/c.png"], folder: "materials" },
  ]);
});

/** A Project's files in its two directories, and what its Host answers of it. */
const CODED: Readonly<Record<string, string>> = {
  "assets/chrome.material": "rough = 0.1\n",
  "src/game.ts": "export default 1;\n",
  "src/game.ts.uid": 'id = "gaama1aaaa"\n',
  "src/glow.wesl": "fn glow() {}\n",
  "src/parts/types.d.ts": "",
};
const codedProject = {
  "host.project": () => ({
    format: "icicle.project@2",
    game: "icicle.script:gaama1aaaa",
    gamePath: "src/game.ts",
    assets: "assets",
    code: "src",
  }),
};

test("at the root the Project's two directories show under its name, which stay where they are; a code file's id shows nowhere", async () => {
  const { run, agent, names, find, settle, item, click } = await assetsEditor(
    await projectMain({ "src/game.ts": "", "src/game.ts.uid": 'id = "gaama1aaaa"\n' }),
    codedProject,
    { project: "/home/ada/game" },
  );
  await expect.poll(names).toEqual(["assets", "src"]);
  await find("button", "game");
  await run("assets.filter", { text: "game" });
  expect(await names()).toEqual(["game, Script"]);
  await run("assets.filter", { text: "" });
  await click(await item("src"));
  const off = async (id: string) =>
    (await agent.call("editor.commands", {})).find((c) => c.id === id)?.disabledReason;
  for (const id of ["assets.delete", "assets.rename", "assets.move"]) {
    await expect(
      agent.call("editor.run_command", { id, interactive: true }),
      id,
    ).rejects.toMatchObject({ kind: "editor.command_disabled" });
  }
  expect(await off("assets.delete")).toBe("Not available for the project's own folders");
  await settle();
  expect(await names()).toEqual(["assets", "src"]);
});

test("files made or imported at the root go in the assets' directory, and the folder picked to move to is in the file's own", async () => {
  const imports: unknown[] = [];
  const { run, agent, files, nodes, settle, state, item, find } = await assetsEditor(
    await projectMain(CODED),
    {
      ...codedProject,
      ...discover("host.import_files", "host.pick_files"),
      "host.import_files": (params) => {
        imports.push(params);
        return { imported: [], failed: [] };
      },
    },
  );
  await run("assets.import", { paths: ["/u/a.png"] });
  expect(imports).toEqual([{ paths: ["/u/a.png"], folder: "assets" }]);
  await run("assets.new-material");
  expect(await files()).toContain("assets/new-material.material");
  await item("new-material, Material");
  await run("assets.open", { path: "" });
  expect(await run("assets.new-folder", { name: "deep" })).toMatchObject({
    result: { path: "assets/deep" },
  });

  await run("assets.select", { paths: ["assets/chrome.material"] });
  await agent.call("editor.run_command", { id: "assets.move", interactive: true });
  await settle();
  expect((await state()).focus.popup).toBe("quick-pick");
  const picks = (await nodes()).filter((n) => n.layer === "overlay" && n.role === "listitem");
  expect(picks.map((n) => n.name)).toEqual(["assets/deep"]);
  await find("listitem", "assets/deep");
});

test("a double click on a Script or a Shader opens it in the system's code editor; a Host without one tells so", async () => {
  const opened: unknown[] = [];
  const host = await assetsEditor(await projectMain(CODED), {
    ...codedProject,
    ...discover("host.open_code"),
    "host.open_code": (params) => {
      opened.push(params);
      return null;
    },
  });
  await host.run("assets.open", { path: "src" });
  await host.click(await host.item("glow, Shader"), 0, 2);
  await host.run("assets.open", { path: "src/game.ts" });
  await host.click(await host.item("parts"), 0, 2);
  expect(opened).toEqual([{ path: "src/glow.wesl" }, { path: "src/game.ts" }]);

  const none = await assetsEditor(await projectMain(CODED), codedProject);
  await none.run("assets.open", { path: "src" });
  await expect(
    none.agent.call("editor.run_command", { id: "assets.open", args: { path: "src/game.ts" } }),
  ).rejects.toMatchObject({
    message: expect.stringContaining("Requires a host that can open a code editor"),
  });
  expect((await none.state()).toasts).toMatchObject([
    { kind: "info", text: "Requires a host that can open a code editor" },
  ]);
});

test("New Script asks for a name and writes a Component and a System of that name among the Project's code, selected", async () => {
  const { run, agent, settle, input, files, item, state, of } = await assetsEditor(
    await projectMain(CODED),
    codedProject,
  );
  await agent.call("editor.run_command", { id: "assets.new-script", interactive: true });
  await settle();
  await input(
    { kind: "key", key: "a", code: "KeyA", modifiers: CTRL },
    { kind: "text", text: "slow-door" },
    { kind: "key", key: "Enter" },
  );
  await expect.poll(files).toContain("src/slow-door.ts");
  await item("slow-door, Script");
  expect((await state()).assetSelection).toEqual(["src/slow-door.ts"]);
  const [written] = of("asset.write") as { path: string; text: string; create: boolean }[];
  expect(written).toMatchObject({ path: "src/slow-door.ts", create: true });
  expect(written?.text).toContain('export const SlowDoor = defineComponent("game.SlowDoor", {');
  expect(written?.text).toContain("export const slowDoorSystem = defineSystem({");

  // A taken name gets a free one, in the folder of the code shown.
  await run("assets.open", { path: "src/parts" });
  await run("assets.new-script", { name: "slow-door" });
  await run("assets.new-script", { name: "slow-door" });
  expect(await files()).toContain("src/parts/slow-door-2.ts");
  expect((of("asset.write") as { text: string }[]).at(-1)?.text).toContain("SlowDoor2");
  // One named as what it imports declares another name.
  for (const name of ["time", "Transform", "update"]) {
    await run("assets.new-script", { name });
    const { text } = (of("asset.write") as { text: string }[]).at(-1) as { text: string };
    const [, imports = ""] = /import \{([^}]*)\}/.exec(text) ?? [];
    const declared = /export const (\w+) = defineComponent\("game\.\1"/.exec(text)?.[1];
    expect(imports.split(/\W+/)).not.toContain(declared);
    expect(text).toContain(`read(${declared})`);
  }
  for (const name of ["", "../x", "2x", "a b"]) {
    await expect(
      agent.call("editor.run_command", { id: "assets.new-script", args: { name } }),
    ).rejects.toThrow();
  }
});

test("Shift+F10 in the Assets Panel opens its menu with the first item highlighted", async () => {
  const { item, click, key, nodes } = await assetsEditor(await projectMain());
  await click(await item("notes, File"));
  await key("F10", SHIFT);
  const items = (await nodes()).filter((n) => n.role === "menuitem");
  expect(items[0]?.name).toBe("Open");
  expect(items[0]?.states).toContain("focused");
});

test("the empty folder offers Import… and Reveal in File Manager", async () => {
  const { run, find } = await assetsEditor(await projectMain(), {
    ...discover("host.import_files", "host.pick_files", "host.reveal"),
  });
  await run("assets.new-folder", { name: "empty" });
  await run("assets.open", { path: "empty" });
  await find("button", "Import…");
  await find("button", "Reveal in File Manager");
});

/** Drags the tile `from` and drops it on the tile `to`. */
async function dragTile(
  input: (...events: readonly object[]) => Promise<void>,
  from: EditorUiNode,
  to: EditorUiNode,
) {
  const x = from.rect.x + from.rect.width / 2;
  const y = from.rect.y + from.rect.height / 2;
  const tx = to.rect.x + to.rect.width / 2;
  const ty = to.rect.y + to.rect.height / 2;
  await input(
    { kind: "pointer", phase: "down", x, y },
    { kind: "pointer", phase: "move", x: x + 10, y, buttons: 1 },
    { kind: "pointer", phase: "move", x: tx, y: ty, buttons: 1 },
  );
  await input({ kind: "pointer", phase: "up", x: tx, y: ty, buttons: 0 });
}

test("assets dragged onto a folder tile move into it through asset.move, as one undoable step", async () => {
  const { names, item, input, files, run, state } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("notes, File");
  await dragTile(input, await item("notes, File"), await item("materials"));
  await expect.poll(files).toContain("materials/notes.txt");
  expect(await names()).not.toContain("notes, File");
  expect((await state()).undo.undoLabel).toBe("Move to Folder");
  await run("edit.undo");
  await expect.poll(files).toContain("notes.txt");
  expect(await files()).not.toContain("materials/notes.txt");
  await run("assets.move", { paths: ["models/hero.glb"], folder: "" });
  await expect.poll(files).toContain("hero.glb");
  expect(await files()).toContain("hero.glb.import");
});

test("a folder tile drags into another folder with what it holds, undoably, and never into itself", async () => {
  const { names, item, input, files, run, editor } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("materials");
  const from = await item("materials");
  await input(
    { kind: "pointer", phase: "down", x: from.rect.x + 10, y: from.rect.y + 10 },
    { kind: "pointer", phase: "move", x: from.rect.x + 20, y: from.rect.y + 10, buttons: 1 },
    { kind: "pointer", phase: "move", x: from.rect.x + 30, y: from.rect.y + 10, buttons: 1 },
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  expect(runtime.windowSurface("main")?.state.drag?.targetId).toBeNull();
  await input({ kind: "pointer", phase: "cancel", x: from.rect.x + 30, y: from.rect.y + 10 });

  await dragTile(input, await item("materials"), await item("models"));
  await expect.poll(files).toContain("models/materials/chrome.material");
  expect(await files()).not.toContain("materials/chrome.material");
  await run("edit.undo");
  await expect.poll(files).toContain("materials/chrome.material");
  expect(await files()).not.toContain("models/materials/chrome.material");
});

test("an empty folder made in the Panel moves into another folder, undoably, and a file then goes into it", async () => {
  const { names, files, run } = await assetsEditor(await projectMain());
  await run("assets.new-folder", { name: "empty" });
  await run("assets.move", { paths: ["empty"], folder: "materials" });
  expect(await names()).not.toContain("empty");
  await run("assets.open", { path: "materials" });
  expect(await names()).toContain("empty");
  await run("edit.undo");
  await run("assets.open", { path: "" });
  await expect.poll(names).toContain("empty");
  await run("edit.redo");
  await run("assets.move", { paths: ["notes.txt"], folder: "materials/empty" });
  await expect.poll(files).toContain("materials/empty/notes.txt");
});

test("files of one name moved into a folder each get a free name there, and undo moves both back", async () => {
  const { run, files } = await assetsEditor(
    await projectMain({ "a/x.txt": "1", "b/x.txt": "2", "c/y.txt": "3" }),
  );
  await run("assets.move", { paths: ["a/x.txt", "b/x.txt"], folder: "c" });
  expect(await files()).toEqual(["c/x-2.txt", "c/x.txt", "c/y.txt"]);
  await run("edit.undo");
  expect(await files()).toEqual(["a/x.txt", "b/x.txt", "c/y.txt"]);
});

test("Move to Folder picks the folder for the Asset Selection from a Quick Pick and moves it through assets.move", async () => {
  const { agent, files, run, settle, input, state } = await assetsEditor(await projectMain());
  await run("assets.select", { paths: ["notes.txt", "materials/chrome.material"] });
  await agent.call("editor.run_command", { id: "assets.move", interactive: true });
  await settle();
  expect((await state()).focus.popup).toBe("quick-pick");
  await input({ kind: "text", text: "models" }, { kind: "key", key: "Enter" });
  await expect.poll(files).toContain("models/notes.txt");
  expect(await files()).toContain("models/chrome.material");
  expect((await state()).undo.undoLabel).toBe("Move to Folder");
});

test("system files dropped on a folder tile import into that folder", async () => {
  const imports: unknown[] = [];
  const { item, input, names } = await assetsEditor(await projectMain(), {
    "host.import_files": (params) => {
      imports.push(params);
      return { imported: [], failed: [] };
    },
  });
  await expect.poll(names).toContain("models");
  const { rect } = await item("models");
  await input({ kind: "drop", x: rect.x + 20, y: rect.y + 20, paths: ["/u/a.glb"] });
  await expect.poll(() => imports).toEqual([{ paths: ["/u/a.glb"], folder: "models" }]);
});

test("the folder shown, the view and the Thumbnail size are kept for the Project in its assets store", async () => {
  let stored: Optional<string>;
  const store = {
    read: async () => stored,
    write: async (text: string) => {
      stored = text;
    },
  };
  const first = await assetsEditor(await projectMain(), {}, { assets: store });
  await first.run("assets.open", { path: "materials" });
  await first.run("assets.toggle-view");
  await expect.poll(() => stored).toContain('folder = "materials"');
  expect(stored).toContain('view = "list"');

  stored = 'folder = "models"\nview = "grid"\nthumbnail = 96\n';
  const second = await assetsEditor(await projectMain(), {}, { assets: store });
  await expect.poll(second.names).toEqual(["hero, Model"]);
  expect((await second.item("hero, Model")).rect.width).toBe(96 + 24);
});

test("a system file dropped on a Host that cannot import files tells so", async () => {
  const { item, input, names, state } = await assetsEditor(await projectMain());
  await expect.poll(names).toContain("notes, File");
  const { rect } = await item("notes, File");
  await input({ kind: "drop", x: rect.x + 300, y: rect.y, paths: ["/u/a.png"] });
  await expect
    .poll(async () => (await state()).toasts.map((t) => t.text))
    .toContain("This host can't import files.");
});

test("resting on a tile shows its whole name, its type and its path", async () => {
  const { editor, item, input, nodes, run } = await assetsEditor(await projectMain());
  await run("assets.open", { path: "materials" });
  const { rect } = await item("chrome, Material");
  await input({
    kind: "pointer",
    phase: "move",
    x: rect.x + rect.width / 2,
    y: rect.y + rect.height / 2,
  });
  editor.step(0.6);
  const shown = (await nodes()).filter((n) => n.layer === "tooltip").map((n) => n.name);
  expect(shown).toEqual(
    expect.arrayContaining(["chrome", "Material", "materials/chrome.material"]),
  );
});

/** Files that have Asset Ids, one of which refers to another. */
const WITH_IDS: Readonly<Record<string, string>> = {
  "materials/chrome.material": 'id = "chrame1aaa"\n',
  "models/hero.glb": "glb",
  "models/hero.glb.import": 'id = "hera1aaaaa"\n',
  "scenes/lamp.scene":
    'id = "ramp1aaaaa"\nformat = "icicle.scene@1"\nentities = []\nuses = "icicle.material:chrame1aaa"\n',
  "notes.txt": "hi",
};

test("Copy Asset ID, Copy Reference and Copy Path copy of the Asset Selection, or of the reference given", async () => {
  const { run, state } = await assetsEditor(await projectMain(WITH_IDS));
  const copied = async (id: string, args?: JsonValue) =>
    ((await run(id, args)).result as { text: string }).text;
  await run("assets.select", {
    paths: ["materials/chrome.material", "models/hero.glb"],
  });
  expect(await copied("assets.copy-id")).toBe("chrame1aaa\nhera1aaaaa");
  expect((await state()).status).toBe("Copied asset ID");
  // A model's reference is that of its Scene, as a drag of it carries.
  expect(await copied("assets.copy-reference")).toBe(
    "icicle.material:chrame1aaa\nicicle.scene:hera1aaaaa#scene",
  );
  expect(await copied("assets.copy-path")).toBe("materials/chrome.material\nmodels/hero.glb");

  const ref = "icicle.mesh:hera1aaaaa#mesh/Body";
  expect(await copied("assets.copy-id", { ref })).toBe("hera1aaaaa");
  expect(await copied("assets.copy-path", { ref })).toBe("models/hero.glb#mesh/Body");
  expect(
    await copied("assets.copy-reference", { ref: "icicle.mesh:models/hero.glb#mesh/Body" }),
  ).toBe(ref);
});

test("an Asset's menu offers to place it only when a Drop Recipe does", async () => {
  const code = { "code/game.ts": "export {};\n", "code/a.wgsl": "fn a() {}\n" };
  const { run, item, input, nodes } = await assetsEditor(await projectMain({ ...FILES, ...code }));
  const places = async (folder: string, name: string) => {
    await run("assets.open", { path: folder });
    const { rect } = await item(name);
    const at = { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, button: 2 };
    await input({ kind: "pointer", phase: "down", ...at }, { kind: "pointer", phase: "up", ...at });
    const items = (await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
    await input({ kind: "key", key: "Escape" });
    expect(items).toContain("Copy Path");
    return items.includes("Place Asset");
  };
  expect(await places("scenes", "main, Scene")).toBe(true);
  expect(await places("models", "hero, Model")).toBe(true);
  expect(await places("materials", "chrome, Material")).toBe(false);
  expect(await places("code", "game, Script")).toBe(false);
  expect(await places("code", "a, Shader")).toBe(false);
});

test("an Asset's menu copies its id, reference and path; of a folder only its path, with why not the others", async () => {
  const { run, item, input, nodes } = await assetsEditor(await projectMain(WITH_IDS));
  const menu = async (name: string) => {
    const { rect } = await item(name);
    const at = { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, button: 2 };
    await input({ kind: "pointer", phase: "down", ...at }, { kind: "pointer", phase: "up", ...at });
    const copies = (await nodes()).filter(
      (n) => n.role === "menuitem" && n.name?.startsWith("Copy"),
    );
    await input({ kind: "key", key: "Escape" });
    return copies.map((n) => [n.name, n.states.includes("disabled")]);
  };
  expect(await menu("materials")).toEqual([
    ["Copy Asset ID", true],
    ["Copy Reference", true],
    ["Copy Path", false],
  ]);
  await run("assets.open", { path: "materials" });
  expect(await menu("chrome, Material")).toEqual([
    ["Copy Asset ID", false],
    ["Copy Reference", false],
    ["Copy Path", false],
  ]);
});

test("a tile's Tooltip ends with its path and Asset Id, and Delete names the files whose references it breaks", async () => {
  const { run, tree, agent, settle, nodes } = await assetsEditor(await projectMain(WITH_IDS));
  await run("assets.open", { path: "materials" });
  expect(tree.findKey("asset:materials/chrome.material")?.node.tooltip?.data).toEqual([
    "materials/chrome.material",
    "chrame1aaa",
  ]);
  await run("assets.select", { paths: ["materials/chrome.material"] });
  await agent.call("editor.run_command", { id: "assets.delete", interactive: true });
  await settle();
  const names = (await nodes()).map((n) => n.name);
  expect(names).toContain("Delete “chrome (Material)”?");
  expect(names).toContain("Breaks references in “lamp (Scene)”");
  await agent.call("editor.run_command", {
    id: "assets.select",
    args: {
      paths: ["materials/chrome.material", "scenes/lamp.scene", "models", "notes.txt"],
    },
  });
  await agent.call("editor.run_command", { id: "assets.delete", interactive: true });
  await settle();
  const all = (await nodes()).map((n) => n.name);
  expect(all).toContain("Delete “chrome (Material)”, “lamp (Scene)”, “models” and 1 more?");
  // The Scene that refers to it goes too.
  expect(all.filter((n) => n?.startsWith("Breaks"))).toEqual([]);
});

test("a rename to no name is refused", async () => {
  const { agent, files } = await assetsEditor(await projectMain(CODED), codedProject);
  const before = await files();
  for (const name of ["", " ", ".material"]) {
    const args = { path: "assets/chrome.material", name };
    await expect(agent.call("editor.run_command", { id: "assets.rename", args })).rejects.toThrow(
      "is no file name",
    );
  }
  expect(await files()).toEqual(before);
});

test("Delete names the Scripts that import a Script", async () => {
  const { run, agent, settle, nodes } = await assetsEditor(
    await projectMain({ ...CODED, "src/parts/door.ts": 'import "../game.ts";\n' }),
    codedProject,
  );
  await run("assets.select", { paths: ["src/game.ts"] });
  await agent.call("editor.run_command", { id: "assets.delete", interactive: true });
  await settle();
  const names = (await nodes()).map((n) => n.name);
  expect(names).toContain("Breaks references in “door (Script)”");
});

test("assets.import works non-interactively without host.pick_files, and new-material, duplicate, delete accept explicit args", async () => {
  const imports: unknown[] = [];
  const { run, agent, files } = await assetsEditor(await projectMain(CODED), {
    ...codedProject,
    // Headless --serve: has host.import_files, NO host.pick_files!
    ...discover("host.import_files"),
    "host.import_files": (params) => {
      imports.push(params);
      const { paths, folder } = params as { paths: string[]; folder: string };
      return {
        imported: paths.map((source) => ({
          source,
          path: `${folder}/${source.split("/").at(-1)}`,
        })),
        failed: [],
      };
    },
  });

  // Enabled for non-interactive agent calls even without host.pick_files.
  const importCmd = (await agent.call("editor.commands")).find((c) => c.id === "assets.import");
  expect(importCmd?.enabled).toBe(true);
  await run("assets.import", { paths: ["/tmp/hero.glb"], folder: "assets" });
  expect(imports).toEqual([{ paths: ["/tmp/hero.glb"], folder: "assets" }]);

  // Explicit name/folder on assets.new-material, explicit paths on duplicate and delete.
  const created = (await run("assets.new-material", {
    name: "copper",
    folder: "assets",
  })) as { result: { path: string } };
  expect(created.result.path).toBe("assets/copper.material");
  expect(await files()).toContain("assets/copper.material");

  const dup = (await run("assets.duplicate", {
    paths: ["assets/copper.material"],
  })) as { result: { paths: string[] } };
  expect(dup.result.paths).toEqual(["assets/copper-2.material"]);

  await run("assets.delete", { paths: ["assets/copper.material", "assets/copper-2.material"] });
  const after = await files();
  expect(after).not.toContain("assets/copper.material");
  expect(after).not.toContain("assets/copper-2.material");
});
