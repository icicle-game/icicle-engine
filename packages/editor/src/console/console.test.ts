import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonValue,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  builtinTheme,
  DEFAULT_THEME_ID,
  type LaidOutUiNode,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "../editor-plugin.ts";
import { clipped, untranslated } from "../i18n/pseudo.ts";
import { projectEditor } from "../project-editor.fixture.ts";
import type { EditorUiNode } from "../protocol.ts";

const glacier = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;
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

/** An Editor App in a 1600 x 900 window editing a fresh `main`, with its Console Panel shown. */
async function consoleEditor(options: Omit<EditorPluginOptions, "connect"> = {}) {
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
  /** Frames until the answers to the Editor's protocol calls are in and laid out. */
  const settle = async () => {
    for (let i = 0; i < 3; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  const run = (id: string, args?: JsonValue) =>
    agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
  await settle();
  await run("panel.focus.console");
  await settle();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const rows = async () => (await nodes()).filter((n) => n.role === "listitem");
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    await settle();
  };
  /** A click in the middle of `node`, with `modifiers` held. */
  const click = ({ rect }: EditorUiNode, modifiers = 0) => {
    const at = { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, modifiers };
    return input(
      { kind: "pointer", phase: "down", ...at },
      { kind: "pointer", phase: "up", ...at, buttons: 0 },
    );
  };
  return { main, editor, agent, tree, settle, run, nodes, rows, find, input, click };
}

test("the Console says “No messages.” until the edited App logs, then shows a 24 px row per record, oldest first", async () => {
  const { main, settle, nodes, rows } = await consoleEditor();
  expect((await nodes()).some((n) => n.name === "No messages.")).toBe(true);

  main.log.write("info", "game", "Level loaded");
  main.log.write("warn", "icicle.assets", "Texture missing: wall.png");
  await settle();
  const shown = await rows();
  expect(shown.map((n) => n.name)).toEqual(["Level loaded", "Texture missing: wall.png"]);
  expect(shown.map((n) => n.rect.height)).toEqual([24, 24]);
  expect((shown[1]?.rect.y ?? 0) - (shown[0]?.rect.y ?? 0)).toBe(24);
  expect((await nodes()).some((n) => n.name === "No messages.")).toBe(false);
});

/** The names of what `node` holds, such as a row's message, count and source. */
const inside = (node: EditorUiNode) =>
  flat(node.children ?? []).flatMap((n) => (n.name === undefined ? [] : [n.name]));

test("a run of alike records is one row with its count, and each level toggle counts every record of its level", async () => {
  const { main, settle, rows, nodes } = await consoleEditor();
  for (let i = 0; i < 3; i++) main.log.write("warn", "game", "Low health");
  main.log.write("error", "game", "Save failed");
  main.log.write("warn", "game", "Low health");
  await settle();
  const shown = await rows();
  expect(shown.map((n) => n.name)).toEqual(["Low health", "Save failed", "Low health"]);
  expect(inside(shown[0] as EditorUiNode)).toEqual(["Low health", "×3", "game"]);
  expect(inside(shown[1] as EditorUiNode)).toEqual(["Save failed", "game"]);
  const toggle = async (name: string) => {
    const found = (await nodes()).find((n) => n.role === "button" && n.name === name);
    return found && { states: found.states, count: inside(found).at(-1) };
  };
  expect(await toggle("Errors")).toEqual({ states: ["checked"], count: "1" });
  expect(await toggle("Warnings")).toEqual({ states: ["checked"], count: "4" });
  expect(await toggle("Info")).toEqual({ states: ["checked"], count: "0" });
});

test("a level toggle hides and shows its level's rows, and the filter keeps the rows whose message or source has its text", async () => {
  const { main, rows, find, click, input, nodes } = await consoleEditor();
  main.log.write("info", "game", "Level loaded");
  main.log.write("warn", "icicle.assets", "Texture missing: wall.png");
  main.log.write("error", "game", "Save failed");
  const names = async () => (await rows()).map((n) => n.name);

  await click(await find("button", "Warnings"));
  expect(await names()).toEqual(["Level loaded", "Save failed"]);
  expect((await find("button", "Warnings")).states).not.toContain("checked");
  await click(await find("button", "Warnings"));
  expect(await names()).toEqual(["Level loaded", "Texture missing: wall.png", "Save failed"]);

  await click(await find("textbox", "Filter messages"));
  await input({ kind: "text", text: "ASSETS" });
  expect(await names()).toEqual(["Texture missing: wall.png"]);
  await input({ kind: "text", text: "!" });
  expect(await names()).toEqual([]);
  expect((await nodes()).some((n) => n.name === "No messages match the filter.")).toBe(true);
});

test("a click selects a row, Ctrl adds one, Shift takes the run from the last, and Ctrl+C copies them as text", async () => {
  const { main, agent, rows, click, input, run } = await consoleEditor();
  main.log.write("info", "game", "one");
  main.log.write("warn", "game", "two");
  main.log.write("info", "game", "three");
  main.log.write("error", "net", "four");
  const selected = async () =>
    (await rows()).filter((n) => n.states.includes("selected")).map((n) => n.name);
  const row = async (name: string) => (await rows()).find((n) => n.name === name) as EditorUiNode;
  await input();

  await click(await row("two"));
  expect(await selected()).toEqual(["two"]);
  await click(await row("four"), 2);
  expect(await selected()).toEqual(["two", "four"]);
  await click(await row("one"), 1);
  expect(await selected()).toEqual(["one", "two", "three", "four"]);
  await click(await row("three"));
  await click(await row("one"), 1);
  expect(await selected()).toEqual(["one", "two", "three"]);

  await input({ kind: "key", key: "c", code: "KeyC", modifiers: 2 });
  expect((await agent.call("editor.state")).status).toBe("Copied 3 messages");
  expect(await run("console.copy")).toEqual({
    result: { text: "[info] game: one\n[warn] game: two\n[info] game: three", count: 3 },
  });
  expect(((await run("console.copy-all")).result as { count: number }).count).toBe(4);
  await input({ kind: "key", key: "a", code: "KeyA", modifiers: 2 });
  expect(await selected()).toEqual(["one", "two", "three", "four"]);
});

test("a right-click on a row selects it and opens its menu, whose commands copy it, copy all and clear", async () => {
  const { main, agent, rows, input, nodes, find, click } = await consoleEditor();
  for (const text of ["one", "two"]) main.log.write("info", "game", text);
  await input();
  const { rect } = (await rows())[1] as EditorUiNode;
  const at = { x: rect.x + 60, y: rect.y + 12 };
  await input(
    { kind: "pointer", phase: "down", ...at, button: 2 },
    { kind: "pointer", phase: "up", ...at, button: 2, buttons: 0 },
  );
  expect((await rows())[1]?.states).toContain("selected");
  expect((await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name)).toEqual([
    "Copy",
    "Copy All",
    "Clear Console",
  ]);
  await click(await find("menuitem", "Copy"));
  expect((await agent.call("editor.state")).status).toBe("Copied 1 message");
});

test("a selected row is a rounded block set in from both sides of it, over the row's level tint", async () => {
  const { main, rows, click, settle, tree } = await consoleEditor();
  main.log.write("error", "game", "Save failed");
  await settle();
  const t = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
  const parts = async () => {
    const row = tree.findLayout(((await rows())[0] as EditorUiNode).id) as LaidOutUiNode;
    const block = tree.findLayout(`${row.id}/body`) as LaidOutUiNode;
    return { row, block };
  };
  const { row, block } = await parts();
  expect(row.node.style?.background).toEqual(t.color.status.dangerMuted);
  expect(block.node.style?.background).toBeUndefined();
  await click((await rows())[0] as EditorUiNode);
  const picked = await parts();
  expect(picked.row.node.style?.background).toEqual(t.color.status.dangerMuted);
  expect(picked.block.node.style).toMatchObject({
    background: t.color.selection.focused,
    radius: t.radius.sm,
  });
  expect([picked.block.x - picked.row.x, picked.row.width - picked.block.width]).toEqual([4, 8]);
});

test("the Clear Console button on the tab strip empties the list, and later records show after it", async () => {
  const { main, find, click, rows, settle, nodes } = await consoleEditor();
  main.log.write("info", "game", "before");
  await settle();
  await click(await find("button", "Clear Console"));
  expect(await rows()).toEqual([]);
  expect((await nodes()).some((n) => n.name === "No messages.")).toBe(true);
  main.log.write("info", "game", "after");
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["after"]);
});

test("a cleared log stays cleared after the Console shows another source and comes back", async () => {
  const { main, find, click, rows, settle, run } = await consoleEditor();
  main.log.write("info", "game", "before");
  await settle();
  await click(await find("button", "Clear Console"));
  await run("console.source", { source: "editor" });
  await settle();
  await run("console.source", { source: "game" });
  await settle();
  expect(await rows()).toEqual([]);
  main.log.write("info", "game", "after");
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["after"]);
});

test("10,000 records build only the rows in view, the list keeps to the newest, and stays where the user scrolled up to", async () => {
  const { main, rows, settle, input, tree } = await consoleEditor();
  for (let i = 0; i < 10_000; i++) main.log.write("info", "game", `record ${i}`);
  await settle();
  const shown = await rows();
  expect(shown.length).toBeLessThan(40);
  const list = tree.findKey("console-list");
  const last = shown.find((n) => n.name === "record 9999") as EditorUiNode;
  expect(last.rect.y + last.rect.height).toBe((list?.y ?? 0) + (list?.height ?? 0));

  main.log.write("info", "game", "record 10000");
  await settle();
  expect((await rows()).some((n) => n.name === "record 10000")).toBe(true);

  const at = { x: (list?.x ?? 0) + 40, y: (list?.y ?? 0) + 20 };
  await input({ kind: "wheel", ...at, dy: 2.5 });
  const before = (await rows()).map((n) => n.name);
  main.log.write("info", "game", "record 10001");
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(before);
});

test("console.filter opens the Console at the levels it names and puts the focus in the filter box", async () => {
  const { main, agent, run, rows, settle, find } = await consoleEditor();
  main.log.write("info", "game", "fine");
  main.log.write("error", "game", "broken");
  await run("panel.focus.assets");
  await settle();
  await run("console.filter", { levels: ["error"] });
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["broken"]);
  expect((await find("textbox", "Filter messages")).states).toContain("focused");
  expect((await agent.call("editor.state")).focus.panel).toBe("console");
  // Shown again, the Panel's list has the focus.
  await run("panel.focus.assets");
  await settle();
  await run("panel.focus.console");
  await settle();
  expect((await find("textbox", "Filter messages")).states).not.toContain("focused");
});

test("Up and Down move the Selection with the focus, and Shift extends it", async () => {
  const { main, rows, click, input } = await consoleEditor();
  for (const text of ["one", "two", "three", "four"]) main.log.write("info", "game", text);
  await input();
  const selected = async () =>
    (await rows()).filter((n) => n.states.includes("selected")).map((n) => n.name);
  await click((await rows())[1] as EditorUiNode);
  await input({ kind: "key", key: "ArrowDown" });
  expect(await selected()).toEqual(["three"]);
  await input({ kind: "key", key: "ArrowDown", modifiers: 1 });
  expect(await selected()).toEqual(["three", "four"]);
  await input({ kind: "key", key: "ArrowUp" }, { kind: "key", key: "ArrowUp" });
  expect(await selected()).toEqual(["two"]);
});

test("the Console selects as any list: Ctrl+Shift adds a run, Ctrl+Down moves only the focus, Space selects, Ctrl+Space toggles, a selected row waits for its release and a press on nothing clears", async () => {
  const { main, rows, click, input, tree } = await consoleEditor();
  for (const text of ["one", "two", "three", "four", "five"]) main.log.write("info", "game", text);
  await input();
  const selected = async () =>
    (await rows()).filter((n) => n.states.includes("selected")).map((n) => n.name);
  const row = async (name: string) => (await rows()).find((n) => n.name === name) as EditorUiNode;
  const [SHIFT, CTRL] = [1, 2];

  await click(await row("one"));
  await click(await row("three"), CTRL);
  await click(await row("five"), CTRL | SHIFT);
  expect(await selected()).toEqual(["one", "three", "four", "five"]);

  const { x, y, height } = (await row("three")).rect;
  await input({ kind: "pointer", phase: "down", x: x + 60, y: y + height / 2 });
  expect(await selected()).toEqual(["one", "three", "four", "five"]);
  await input({ kind: "pointer", phase: "up", x: x + 60, y: y + height / 2, buttons: 0 });
  expect(await selected()).toEqual(["three"]);

  await input({ kind: "key", key: "ArrowDown", modifiers: CTRL });
  expect(await selected()).toEqual(["three"]);
  await input({ kind: "key", key: " ", code: "Space", modifiers: CTRL });
  expect(await selected()).toEqual(["three", "four"]);
  await input({ kind: "key", key: " ", code: "Space" });
  expect(await selected()).toEqual(["four"]);

  const list = tree.findKey("console-list");
  const blank = { x: (list?.x ?? 0) + 60, y: (list?.y ?? 0) + (list?.height ?? 0) - 4 };
  await input({ kind: "pointer", phase: "down", ...blank });
  expect(await selected()).toEqual([]);
});

test("Esc in the filter box of an empty Console focuses the Console, which keeps the focus as messages come and takes none once it left", async () => {
  const { main, rows, input, find, run, settle, nodes } = await consoleEditor();
  const focused = async () => (await nodes()).find((n) => n.states.includes("focused"))?.name;
  await run("console.filter");
  await settle();
  await input({ kind: "key", key: "Escape" });
  expect(await focused()).toBe("Console");
  await run("hierarchy.filter");
  await settle();
  await input({ kind: "text", text: "cu" });
  main.log.write("error", "game", "broken");
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["broken"]);
  expect((await find("textbox", "Filter entities")).states).toContain("focused");

  await run("console.clear");
  await run("console.filter");
  await settle();
  await input({ kind: "key", key: "Escape" });
  main.log.write("error", "game", "again");
  main.log.write("error", "game", "and again");
  await settle();
  expect(await focused()).toBe("Console");
  await input({ kind: "key", key: "ArrowDown" });
  expect(await focused()).toBe("and again");
});

test("Esc in the filter box clears it and puts the focus back on the list, even when nothing matched", async () => {
  const { main, rows, input, find, run, settle, tree, agent } = await consoleEditor();
  main.log.write("info", "game", "Level loaded");
  await run("console.filter");
  await settle();
  await input({ kind: "text", text: "nothing like it" });
  expect(await rows()).toEqual([]);
  await input({ kind: "key", key: "Escape" });
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["Level loaded"]);
  expect((await find("textbox", "Filter messages")).states).not.toContain("focused");
  expect(tree.findKey("console-list")?.id).toBeDefined();
  expect((await agent.call("editor.state")).focus.panel).toBe("console");
  // The filter shortcut works again, also from inside the box.
  for (let i = 0; i < 2; i++) {
    await input({ kind: "key", key: "f", code: "KeyF", modifiers: 2 });
    await settle();
    expect((await find("textbox", "Filter messages")).states).toContain("focused");
  }
  await run("console.filter");
  await settle();
  expect((await find("textbox", "Filter messages")).states).toContain("focused");
});

test("the Clear Console button's Tooltip shows the Shortcut in effect", async () => {
  const { run, settle, find } = await consoleEditor();
  expect((await find("button", "Clear Console")).tooltip?.shortcut).toBe("Ctrl+L");
  await run("keymap.set", { command: "console.clear", keys: ["Ctrl+Shift+L"] });
  await settle();
  expect((await find("button", "Clear Console")).tooltip?.shortcut).toBe("Ctrl+Shift+L");
});

test("in the pseudo-locale the Console's own texts come from its catalog and none is cut off, while log lines stay as they are", async () => {
  const { main, settle, tree, editor, rows } = await consoleEditor({ locale: "en-XA" });
  for (let i = 0; i < 2; i++) main.log.write("warn", "game", "Low health");
  main.log.write("error", "game", "Save failed");
  await settle();
  expect((await rows()).map((n) => n.name)).toEqual(["Low health", "Save failed"]);
  const panel = tree.findKey("console")?.id ?? "?";
  // The laid-out nodes, so the rows a virtual list built count too.
  const laid = tree.paintList.filter((e) => e.id.startsWith(panel));
  expect(laid.flatMap((e) => untranslated({ ...e.node, children: [] }))).toEqual([]);
  const engine = (editor.world.resource(UiRuntime) as UiRuntime).atlas.engine;
  expect(clipped(laid, engine, "en-XA")).toEqual([]);
});

test("the source buttons on the Console's tab strip show the Game's log, the Play App's while playing, or the Editor's own, where every Toast is written too", async () => {
  const h = await projectEditor(
    {},
    {
      "host.create_app": () => {
        throw new Error("The Game threw in its start.");
      },
    },
  );
  await h.run("panel.focus.console");
  await h.frames(3);
  const states = (source: string) => h.tree.findKey(`console-source-${source}`)?.node.states;
  const names = async () =>
    (await h.nodes()).filter((n) => n.role === "listitem").map((n) => n.name);
  expect(states("game")).toMatchObject({ checked: true });
  expect(states("play")).toMatchObject({ checked: false, disabled: true });
  expect(states("editor")).toMatchObject({ checked: false });

  await expect(h.run("play.toggle")).rejects.toMatchObject({ kind: "editor.command_failed" });
  await h.frames(3);
  expect(await names()).not.toContain("Couldn't run Play.");
  await h.click(await h.find("button", "Editor"));
  await h.frames(3);
  expect(states("editor")).toMatchObject({ checked: true });
  expect(await names()).toContain("Couldn't run Play.");

  await h.run("console.source", { source: "game" });
  await h.frames(3);
  expect(await names()).not.toContain("Couldn't run Play.");
});
